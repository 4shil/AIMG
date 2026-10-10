import { getSessionInfo, query, type CanUseTool, type McpServerConfig, type Options, type Query, type SDKMessage, type SDKRateLimitInfo } from "@anthropic-ai/claude-agent-sdk/core";
import { isAbsolute, normalize } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { ClaudeConnection, type ClaudeConnectionOwner } from "./claudeConnection.js";
import { fallbackContextWindow } from "./claudeEvents.js";
import { ClaudeTodos, todoTools } from "./claudeTodos.js";
import { ProviderProcess } from "./process.js";
import { type Adapter, type AdapterHost, type BackgroundStopResult, type CompactionResult, type ComposerSuggestion, type ModelDescriptor, type PermissionMode, type Question, type SessionPoint, type Turn, type TurnRequest, type TurnResult, type UsageLimit, errorMessage, findMcpServerName, formatPrompt, isAllowed, isoTime, record, withTimeout } from "./protocol.js";

const readTools = new Set(["Read", "Glob", "Grep", "LS"]);

// How long a tool that the CLI uses by itself waits for a turn, in seconds. It is refused then, before the hook that waits
// is given up, which would let the tool run.
const turnDeadline = 60;
const hookTimeout = turnDeadline + 30;

// How long to wait before each look for the title of a session, in milliseconds.
const titleDelays = [0, 3000, 5000, 12_000];

const week = 7 * 24 * 60;

// The windows of a plan by their names in rate_limit_event.
const planWindows: Partial<Record<string, Pick<UsageLimit, "windowMinutes" | "model">>> = {
    five_hour: { windowMinutes: 5 * 60 },
    seven_day: { windowMinutes: week },
    seven_day_opus: { windowMinutes: week, model: "Opus" },
    seven_day_sonnet: { windowMinutes: week, model: "Sonnet" },
    seven_day_overage_included: { windowMinutes: week, model: "Fable" },
};

function sameExecutable(a: string, b: string): boolean {
    const left = normalize(a);
    const right = normalize(b);
    return process.platform === "win32" ? left.toLowerCase() === right.toLowerCase() : left === right;
}

export class ClaudeAdapter implements Adapter, ClaudeConnectionOwner {
    private sessionId?: string;
    private lastEntryId?: string;
    private connection?: ClaudeConnection;
    // The connection that was given up last. The next one resumes the same session, so it waits for this one to end.
    private closing: Promise<void> = Promise.resolve();
    private stopDiscovery?: () => Promise<void>;
    private mode: PermissionMode;
    private model?: string;
    private effort?: string;
    private skillNames = new Map<string, string>();
    private limits: UsageLimit[] = [];
    // Whether the session has a title, or it is being looked for.
    private hasTitle = false;
    private readonly closed = new AbortController();
    readonly contextWindows = new Map<string, number>();
    readonly todos = new ClaudeTodos();

    constructor(readonly host: AdapterHost) {
        this.sessionId = host.options.externalSessionId;
        this.mode = host.options.permissionMode;
        this.model = host.options.model;
        this.effort = host.options.reasoningEffort;
    }

    get waitsForTurn(): boolean {
        return this.connection?.waitsForTurn === true;
    }

    get lastPoint(): SessionPoint | undefined {
        return this.sessionId && this.lastEntryId ? { sessionId: this.sessionId, entryId: this.lastEntryId } : undefined;
    }

    async open(): Promise<void> {
        const { executablePath } = this.host.options;
        if (!isAbsolute(executablePath) || sameExecutable(executablePath, process.execPath))
            throw new Error("Claude Code requires its own absolute CLI executable path.");
    }

    async listModels(providerId: string): Promise<ModelDescriptor[]> {
        return await this.discover(async messages => {
            const models = await messages.supportedModels();
            let index = 0;
            return models.map(model => {
                const isProviderDefault = model.value === "default";
                const displayName = /^(Opus|Sonnet|Fable|Haiku)\b/i.test(model.displayName)
                    ? "Claude " + model.displayName : model.displayName;
                return {
                    id: model.value,
                    providerId,
                    displayName,
                    shortName: displayName.replace(/^Claude\s+/i, "").replace(/\s+\([^)]*\)$/, ""),
                    reasoningEfforts: model.supportedEffortLevels ?? [],
                    isSecondary: !isProviderDefault && index++ >= 4,
                    isProviderDefault,
                    resolvedModelId: model.resolvedModel,
                    contextWindowTokens: fallbackContextWindow(model.resolvedModel ?? model.value),
                };
            });
        }, "Claude Code did not report its models.");
    }

    async listSuggestions(): Promise<ComposerSuggestion[]> {
        return await this.discover(async messages => suggestions(await messages.supportedCommands()),
            "Claude Code did not report its capabilities.");
    }

    get isRunning(): boolean {
        return this.connection !== undefined;
    }

    async readLimits(): Promise<UsageLimit[]> {
        const limits = this.connection ? await planLimits(this.connection.messages)
            : await this.discover(planLimits, "Claude Code did not report its usage limits.");
        if (limits.length) this.limits = limits;
        return limits;
    }

    // What the plan said as it took or refused a request. A sign-in made for scripts has no other source.
    limitChanged({ status, rateLimitType, resetsAt, utilization }: SDKRateLimitInfo): void {
        const window = planWindows[rateLimitType ?? ""];
        if (!window) return;
        const isSame = (limit: UsageLimit) => limit.windowMinutes === window.windowMinutes && limit.model === window.model;
        const isReached = status === "rejected";
        if (!isReached && utilization === undefined && !this.limits.some(limit => isSame(limit) && limit.isReached)) return;
        const others = this.limits.filter(limit => !isSame(limit));
        this.limits = isReached || utilization !== undefined
            ? [...others, { ...window, usedPercent: isReached ? 100 : utilization! * 100, resetsAt: isoTime(resetsAt), isReached }] : others;
        this.host.publishLimits(this.limits);
    }

    private async discover<T>(read: (messages: Query) => Promise<T>, timeoutMessage: string): Promise<T> {
        await this.open();
        const abortController = new AbortController();
        // Start the SDK's control channel without yielding a user message.
        async function* idlePrompt() {
            if (!abortController.signal.aborted)
                await new Promise<void>(resolve => abortController.signal.addEventListener("abort", () => resolve(), { once: true }));
        }
        let child: ProviderProcess | undefined;
        const messages = query({ prompt: idlePrompt(), options: { ...this.baseOptions(started => { child = started; }), abortController } });
        this.stopDiscovery = async () => {
            messages.close();
            await child?.stop();
        };
        try {
            return await withTimeout(read(messages), 5000, timeoutMessage);
        } finally {
            abortController.abort();
            messages.close();
            this.stopDiscovery = undefined;
        }
    }

    async answer(prompt: string, instructions: string): Promise<string> {
        await this.open();
        let child: ProviderProcess | undefined;
        const options = this.baseOptions(started => { child = started; });
        const messages = query({ prompt, options: {
            ...options,
            // The user's settings can hold how to reach the model. Their hooks and instructions are for their work.
            env: { ...options.env, CLAUDE_CODE_DISABLE_CLAUDE_MDS: "1" },
            settingSources: ["user"], settings: { disableAllHooks: true }, settingsDelivery: "initialize",
            model: "haiku", effort: "low", systemPrompt: instructions, tools: [], maxTurns: 1, persistSession: false,
            // Or it would ask for one itself.
            title: "Beutl",
        } });
        this.stopDiscovery = async () => {
            messages.close();
            await child?.stop();
        };
        for await (const message of messages) {
            if (message.type !== "result") continue;
            if (message.subtype === "success" && !message.is_error) return message.result;
            throw new Error((message.subtype === "success" ? message.result : message.errors.join("\n")) || message.subtype);
        }
        throw new Error("Claude Code ended without a result.");
    }

    async run(turn: Turn): Promise<TurnResult> {
        return await this.runCore(turn, turn.request.isContinuation ? undefined : this.formatPrompt(turn.request));
    }

    async compact(turn: Turn): Promise<CompactionResult> {
        if (!this.sessionId && !this.host.options.forkFrom) return { status: "unsupported" };
        let compacted = false;
        const result = await this.runCore(turn, "/compact", () => { compacted = true; });
        return result.status === "completed" && !compacted ? { status: "unsupported" } : result;
    }

    private async runCore(turn: Turn, content?: string, onManualCompact?: () => void): Promise<TurnResult> {
        if (this.connection?.ignoresGrants && !this.connection.hasRunningWork) this.disconnect();
        let connection = this.connection;
        if (!connection) {
            await this.closing;
            if (turn.signal.aborted) return { status: "cancelled" };
            connection = this.connection = new ClaudeConnection(this,
                connection => query({ prompt: connection.input, options: this.options(connection) }));
        }
        const result = await connection.run(turn, content, onManualCompact);
        // The next turn starts the CLI anew after a failure, which a new sign-in or a repaired setting may have ended.
        if (result.status === "failed" && !connection.hasRunningWork) this.disconnect();
        else void this.publishLimits(connection);
        return result;
    }

    private async publishLimits({ messages }: ClaudeConnection): Promise<void> {
        const limits = await withTimeout(planLimits(messages), 5000, "").catch(() => []);
        if (!limits.length) return;
        this.limits = limits;
        this.host.publishLimits(limits);
    }

    private disconnect(gracePeriod = 1500): void {
        const connection = this.connection;
        if (!connection) return;
        this.connection = undefined;
        this.closing = connection.close(gracePeriod).catch(error => console.error(errorMessage(error)));
    }

    connectionEnded(connection: ClaudeConnection): void {
        if (this.connection === connection) this.disconnect();
    }

    async sessionStarted(messages: Query, message: Extract<SDKMessage, { type: "system"; subtype: "init" }>): Promise<void> {
        void this.watchTitle(message.session_id);
        const commands = await withTimeout(messages.supportedCommands(), 2000,
            "Claude Code did not report its commands.").catch(() => []);
        this.publishSuggestions(suggestions(commands, message.slash_commands, message.skills));
    }

    // Claude Code names a session in the first seconds of its first turn, and only writes the name down.
    private async watchTitle(sessionId: string): Promise<void> {
        if (this.hasTitle) return;
        this.hasTitle = true;
        try {
            for (const ms of titleDelays) {
                await delay(ms, undefined, { ref: false, signal: this.closed.signal });
                // Despite its name, it is also the title that Claude Code came up with. The summary can be a message instead.
                const title = (await getSessionInfo(sessionId, { dir: this.host.options.workingDirectory }))?.customTitle;
                if (!title) continue;
                this.host.publishTitle(title);
                return;
            }
        } catch { /* The next turn looks again, unless the session is closed. */ }
        this.hasTitle = false;
    }

    commandsChanged(message: Extract<SDKMessage, { type: "system"; subtype: "commands_changed" }>): void {
        this.publishSuggestions(suggestions(message.commands));
    }

    async steer(turn: Turn, request: TurnRequest): Promise<boolean> {
        return this.connection?.steer(turn, this.formatPrompt(request)) === true;
    }
