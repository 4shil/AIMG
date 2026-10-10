import { CodexEvents, type ActiveCodexTurn } from "./codexEvents.js";
import { CodexRpc, CodexRpcError, type CodexInput, type CodexRateLimits, type CodexRequest, type CodexSkill, type CodexTurn } from "./codexProtocol.js";
import { ProviderProcess } from "./process.js";
import { type Adapter, type AdapterHost, type CompactionResult, type ComposerSuggestion, type Decision, type McpSpec, type ModelDescriptor, type Permission, type PermissionMode, type SessionPoint, type Turn, type TurnRequest, type TurnResult, type UsageLimit, CLIENT_INFO, formatPrompt, isAllowed, isoTime, runForAnswer, withTimeout } from "./protocol.js";

function tomlString(value: string): string {
    return JSON.stringify(value).replace(/\x7f/g, "\\u007f");
}

function tomlKey(value: string): string {
    return /^[A-Za-z0-9_-]+$/.test(value) ? value : tomlString(value);
}

function tomlTable(values: Record<string, string>): string {
    return "{ " + Object.entries(values).map(([key, value]) => tomlKey(key) + " = " + tomlString(value)).join(", ") + " }";
}

function buildMcpServerConfig(server: McpSpec, approvalMode: string): string {
    const fields = [
        "default_tools_approval_mode = " + tomlString(approvalMode),
        "command = " + tomlString(server.command),
        "args = [" + (server.args ?? []).map(tomlString).join(", ") + "]",
    ];
    if (server.env) fields.push("env = " + tomlTable(server.env));
    return "mcp_servers." + tomlKey(server.name) + "={ " + fields.join(", ") + " }";
}

function approval(decision: Decision, choices?: unknown[] | null): "accept" | "acceptForSession" | "decline" | "cancel" {
    let answer: ReturnType<typeof approval> = decision === "allowAlways" ? "acceptForSession" : decision === "allowOnce" ? "accept" : "decline";
    if (choices && !choices.includes(answer))
        answer = answer === "acceptForSession" && choices.includes("accept") ? "accept" : "cancel";
    return answer;
}

function approvalOptions(choices?: unknown[] | null): Permission["options"] {
    if (!choices) return undefined;
    const options: NonNullable<Permission["options"]> = [];
    if (choices.includes("accept")) options.push({ decision: "allowOnce", label: "Accept" });
    if (choices.includes("acceptForSession")) options.push({ decision: "allowAlways", label: "Accept for session" });
    options.push({ decision: "rejectOnce", label: "Decline" });
    return options;
}

function planLimits({ limitName, primary, secondary, credits }: CodexRateLimits): UsageLimit[] {
    // Credits go on where the plan ends.
    const ends = !credits?.hasCredits && !credits?.unlimited;
    return [primary, secondary].flatMap(window => window ? [{ usedPercent: window.usedPercent, model: limitName ?? undefined,
        windowMinutes: window.windowDurationMins ?? undefined, resetsAt: isoTime(window.resetsAt), isReached: ends && window.usedPercent >= 100 }] : []);
}

export class CodexAdapter implements Adapter {
    private process?: ProviderProcess;
    private rpc?: CodexRpc;
    private threadId?: string;
    private lastTurnId?: string;
    private forksAtTurn = true;
    private model?: string;
    private active?: ActiveCodexTurn;
    private skills?: Promise<CodexSkill[]>;
    private mode: PermissionMode;
    private readonly events = new CodexEvents();
    private summary?: Promise<string | undefined>;

    constructor(private readonly host: AdapterHost) {
        this.mode = host.options.permissionMode;
    }

    get lastPoint(): SessionPoint | undefined {
        return this.threadId && this.lastTurnId ? { sessionId: this.threadId, entryId: this.lastTurnId } : undefined;
    }

    async open(): Promise<void> {
        const options = this.host.options;
        const rpc = await this.startServer();
        this.summary = this.chooseSummary(rpc);
        const policy = this.policy();
        const params = { cwd: options.workingDirectory, model: options.model, sandbox: policy.sandbox, approvalPolicy: policy.approvalPolicy };
        // An older one ignores where to branch off, and would go on with the turns that were taken out. Beutl takes this for a
        // session that is gone.
        if (!options.externalSessionId && options.forkFrom && !this.forksAtTurn)
            throw new Error("Turn not found: Codex branches off at a turn from version 0.143 on.");
        const response = options.externalSessionId
            ? await rpc.request("thread/resume", { ...params, threadId: options.externalSessionId, excludeTurns: true })
            : options.forkFrom
                ? await rpc.request("thread/fork", { ...params, threadId: options.forkFrom.sessionId,
                    lastTurnId: options.forkFrom.entryId, excludeTurns: true })
                : await rpc.request("thread/start", params);
        this.threadId = response.thread.id;
        this.model = response.model ?? options.model;
        this.host.saveSessionId(this.threadId);
    }

    async listModels(providerId: string): Promise<ModelDescriptor[]> {
        const rpc = await this.startServer();
        const models: ModelDescriptor[] = [];
        const seen = new Set<string>();
        let cursor: string | undefined;
        for (let page = 0; page < 10; page++) {
            const response = await rpc.request("model/list", { cursor, includeHidden: false });
            for (const model of response.data) {
                const id = model.model || model.id;
                if (!id || seen.has(id)) continue;
                seen.add(id);
                const displayName = (model.displayName || id).replace(/^(GPT[- ][\d.]+)-([A-Z])/i, "$1 $2");
                models.push({
                    id, providerId, displayName,
                    shortName: displayName.replace(/^GPT[- ]/i, ""),
                    reasoningEfforts: (model.supportedReasoningEfforts ?? []).map(option => option.reasoningEffort),
                    defaultReasoningEffort: model.defaultReasoningEffort,
                    isSecondary: models.length >= 4,
                    isProviderDefault: model.isDefault,
                    contextWindowTokens: model.contextWindow ?? undefined,
                });
            }
            if (!response.nextCursor || response.nextCursor === cursor || models.length >= 100)
                break;
            cursor = response.nextCursor;
        }
        return models;
    }

    async listSuggestions(): Promise<ComposerSuggestion[]> {
        const rpc = this.rpc ?? await this.startServer();
        return (await this.listSkills(rpc)).map(skill => ({
            name: skill.name, description: skill.shortDescription || skill.description, kind: "skill", source: skill.scope || "codex",
        }));
    }

    get isRunning(): boolean {
        return this.rpc !== undefined;
    }

    async readLimits(): Promise<UsageLimit[]> {
        const rpc = this.rpc ?? await this.startServer();
        try {
            const { rateLimits, rateLimitsByLimitId } = await rpc.request("account/rateLimits/read", undefined);
            const plans = Object.values(rateLimitsByLimitId ?? {});
            return (plans.length ? plans : [rateLimits]).flatMap(planLimits);
        } catch (error) {
            // An invalid request without a sign-in that has a plan.
            if (error instanceof CodexRpcError && error.code === -32600) return [];
            throw error;
        }
    }

    async answer(prompt: string, instructions: string): Promise<string> {
        const { workingDirectory: cwd, model } = this.host.options;
        const rpc = await this.startServer();
        const smallModel = await this.findSmallModel(rpc);
        // An older one takes no notice of what it does not know, and still can only read.
        const { thread } = await rpc.request("thread/start", {
            cwd, model: smallModel ?? model, sandbox: "read-only", approvalPolicy: "never", ephemeral: true, isolatedDynamicTools: true,
            dynamicTools: [], environments: [], baseInstructions: "", developerInstructions: instructions,
        });
        this.threadId = thread.id;
        return await runForAnswer(prompt, turn => this.runCore(turn, () => rpc.request("turn/start", {
            threadId: thread.id, input: [{ type: "text", text: turn.prompt, text_elements: [] }],
            effort: smallModel && "low", summary: "none",
        })));
    }

    // The list says of no model how large it is, and names those that only a sign-in with ChatGPT is sure to reach.
    private async findSmallModel(rpc: CodexRpc): Promise<string | undefined> {
        const [{ config }, { account }, { data }] = await Promise.all([
            rpc.request("config/read", { cwd: this.host.options.workingDirectory }),
            rpc.request("account/read", { refreshToken: false }), rpc.request("model/list", { includeHidden: false }),
        ]);
        return account?.type === "chatgpt" && (config.model_provider ?? "openai") === "openai"
            ? data.find(({ model }) => /-(luna|mini|nano)\b/.test(model))?.model : undefined;
    }

    private listSkills(rpc: CodexRpc): Promise<CodexSkill[]> {
        return this.skills ??= withTimeout(rpc.request("skills/list", { cwds: [this.host.options.workingDirectory] }),
            3000, "Codex did not report its skills.").then(response =>
            response.data.flatMap(entry => entry.skills).filter(skill => skill.enabled !== false)).catch(() => []);
    }

    private async createInput(turn: Turn, rpc: CodexRpc): Promise<CodexInput[]> {
        const input: CodexInput[] = [{ type: "text", text: turn.prompt, text_elements: [] }];
        const names = new Set(Array.from(turn.request.text.matchAll(/(?:^|\s)[/$]([\p{L}\p{N}_.:-]+)(?=\s|$)/gu),
            match => match[1].toLowerCase()));
        for (const skill of turn.request.bundledSkills ?? []) names.delete(skill.name.toLowerCase());
        if (names.size) {
            for (const skill of await this.listSkills(rpc)) {
                if (skill.path && names.delete(skill.name.toLowerCase()))
                    input.push({ type: "skill", name: skill.name, path: skill.path });
            }
        }
        return input;
    }

