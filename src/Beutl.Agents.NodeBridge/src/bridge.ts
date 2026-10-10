import { randomUUID } from "node:crypto";
import { isAbsolute } from "node:path";
import { AcpAdapter } from "./acp.js";
import { ClaudeAdapter } from "./claude.js";
import { CodexAdapter } from "./codex.js";
import { type Adapter, type AdapterHost, type BackgroundCall, type BackgroundStopResult, type CompactionResult, type ComposerSuggestion, type ModelDescriptor, type ModelListOptions, type PermissionMode, type RequestHost, type SessionOptions, type SuggestionListOptions, type TextRequest, type TimelineEvent, type TurnRequest, type TurnResult, type UsageLimit, Turn, errorMessage, withTimeout } from "./protocol.js";

type Command =
    | { method: "ping" | "shutdown" }
    | { method: "models/list"; params: ModelListOptions }
    | { method: "suggestions/list" | "limits/read"; params: SuggestionListOptions }
    | { method: "text/generate"; params: TextRequest }
    | { method: "session/open"; params: SessionOptions }
    | { method: "session/setMode"; params: { threadId: string; mode: PermissionMode } }
    | { method: "session/setModel"; params: { threadId: string; model?: string; reasoningEffort?: string } }
    | { method: "session/close"; params: { threadId: string } }
    | { method: "turn/run"; params: TurnRequest }
    | { method: "turn/compact"; params: Pick<TurnRequest, "threadId" | "turnId"> }
    | { method: "turn/steer"; params: TurnRequest }
    | { method: "turn/stopTask"; params: { threadId: string; turnId: string; toolCallId: string } }
    | { method: "turn/cancel"; params: { threadId: string; turnId: string } };

let emitEvent: (event: string) => void;
let requestHost: RequestHost;
let shuttingDown = false;
const sessions = new Map<string, Session>();

export function initialize(emitEventJson: (event: string) => void, requestHostJson: (request: string) => Promise<string>): void {
    emitEvent = emitEventJson;
    requestHost = async (method, params, signal) => {
        signal?.throwIfAborted();
        const id = randomUUID();
        const onAbort = () => {
            void requestHostJson(JSON.stringify({ method: "request/cancel", id })).catch(() => {});
        };
        signal?.addEventListener("abort", onAbort, { once: true });
        try {
            return JSON.parse(await requestHostJson(JSON.stringify({ id, method, params }))) as unknown;
        } finally {
            signal?.removeEventListener("abort", onAbort);
        }
    };
}

export async function handleCommand(commandJson: string): Promise<string> {
    const command = JSON.parse(commandJson) as Command;
    if (shuttingDown && command.method !== "shutdown") throw new Error("The agent bridge is shutting down.");
    switch (command.method) {
        case "ping":
            return JSON.stringify({ processId: process.pid, nodeVersion: process.versions.node, nodeExecutablePath: process.execPath });
        case "models/list":
            return JSON.stringify(await listModels(command.params));
        case "suggestions/list":
            return JSON.stringify(await listSuggestions(command.params));
        case "limits/read":
            return JSON.stringify(await readLimits(command.params));
        case "text/generate":
            return JSON.stringify(await generateText(command.params));
        case "session/open": {
            const { session, reused } = await openSession(command.params);
            return JSON.stringify({ externalSessionId: session.externalId, isNewSession: !reused });
        }
        case "session/close":
            await sessions.get(command.params.threadId)?.close();
            break;
        case "session/setMode": {
            const session = sessions.get(command.params.threadId);
            if (session) await session.setMode(command.params.mode);
            break;
        }
        case "session/setModel":
            await sessions.get(command.params.threadId)?.adapter.setModel?.(command.params.model, command.params.reasoningEffort);
            break;
        case "turn/run": {
            const session = requireSession(command.params.threadId);
            return JSON.stringify({ turnId: command.params.turnId, ...await session.run(command.params) });
        }
        case "turn/compact": {
            const session = requireSession(command.params.threadId);
            return JSON.stringify(await session.run({ ...command.params, text: "/compact" }, true));
        }
        case "turn/steer":
            return JSON.stringify({ steered: await sessions.get(command.params.threadId)?.steer(command.params) ?? false });
        case "turn/stopTask":
            return JSON.stringify(await sessions.get(command.params.threadId)
                ?.stopBackgroundTask(command.params.turnId, command.params.toolCallId) ?? "unavailable");
        case "turn/cancel":
            await sessions.get(command.params.threadId)?.cancel(command.params.turnId);
            break;
        case "shutdown":
            shuttingDown = true;
            await Promise.allSettled([...sessions.values()].map(session => session.close()));
            break;
        default:
            throw new Error("Unknown agent bridge command.");
    }
    return "null";
}

function assertAbsolutePaths(executablePath: string, workingDirectory: string): void {
    if (!isAbsolute(executablePath) || !isAbsolute(workingDirectory))
        throw new Error("Agent executable and working directory must be absolute.");
}

function requireSession(threadId: string): Session {
    const session = sessions.get(threadId);
    if (!session) throw new Error("The agent session is closed.");
    return session;
}

async function terminateProcess(pid: number): Promise<void> {
    await requestHost("process/terminate", { pid });
}

async function withDiscoveryAdapter<T>(
    provider: DiscoveryOptions,
    timeoutMs: number,
    timeoutMessage: string,
    action: (adapter: Adapter) => T | Promise<T>,
): Promise<T> {
    const adapter = discoveryAdapter(provider);
    try {
        return await withTimeout((async () => {
            if (adapter instanceof AcpAdapter) await adapter.open();
            return await action(adapter);
        })(), timeoutMs, timeoutMessage);
    } finally {
        await adapter.close();
    }
}

async function generateText({ instructions, prompt, ...provider }: TextRequest): Promise<string> {
    assertAbsolutePaths(provider.executablePath, provider.workingDirectory);
    return await withDiscoveryAdapter(provider, 60_000, "The agent did not answer.", adapter => adapter.answer(prompt, instructions));
}

async function listModels({ providerId, ...options }: ModelListOptions): Promise<ModelDescriptor[]> {
    return await listFromProvider(options, "The agent did not report its models.",
        adapter => options.provider === "acp" && adapter instanceof AcpAdapter, adapter => adapter.listModels(providerId));
}

async function listSuggestions(options: SuggestionListOptions): Promise<ComposerSuggestion[]> {
    return await listFromProvider(options, "The agent did not report its commands and skills.",
        adapter => !(adapter instanceof ClaudeAdapter), adapter => adapter.listSuggestions());
}

// A session whose agent has ended would start it again in the project, whose settings can run commands. The folder given has none.
async function readLimits(options: SuggestionListOptions): Promise<UsageLimit[]> {
    return await listFromProvider(options, "The agent did not report its usage limits.",
        adapter => adapter.isRunning === true, async adapter => await adapter.readLimits?.() ?? []);
}

// Asks the thread's open session when it can answer, and otherwise a discovery adapter that sends no prompt.
async function listFromProvider<T>(
    { threadId, ...provider }: SuggestionListOptions,
    timeoutMessage: string,
    canReuse: (adapter: Adapter) => boolean,
    list: (adapter: Adapter) => T | Promise<T>,
): Promise<T> {
    assertAbsolutePaths(provider.executablePath, provider.workingDirectory);

    const session = threadId ? sessions.get(threadId) : undefined;
    if (session && !session.closing && canReuse(session.adapter))
        return await withTimeout(session.ready.then(() => list(session.adapter)), 6000, timeoutMessage);

    return await withDiscoveryAdapter(provider, 6000, timeoutMessage, list);
}

type DiscoveryOptions = Omit<SessionOptions, "threadId" | "permissionMode" | "mcpServers">;

function discoveryAdapter(provider: DiscoveryOptions) {
    const host: AdapterHost = {
        options: { ...provider, threadId: randomUUID(), permissionMode: "supervised", mcpServers: [] },
        saveSessionId: () => {},
        publishSuggestions: () => {},
        publishLimits: () => {},
        publishTitle: () => {},
        publishLate: () => {},
        publishBackgroundWork: () => {},
        disconnected: () => {},
        terminateProcess,
    };
    return new Adapters[provider.provider](host);
}

const Adapters = { acp: AcpAdapter, codex: CodexAdapter, claudeCode: ClaudeAdapter };

async function openSession(options: SessionOptions): Promise<{ session: Session; reused: boolean }> {
    assertAbsolutePaths(options.executablePath, options.workingDirectory);
    const names = new Set(options.mcpServers.map(server => server.name));
    if (names.size !== options.mcpServers.length) throw new Error("MCP server names must be unique.");

    let existing: Session | undefined;
    while ((existing = sessions.get(options.threadId)) !== undefined) {
        if (!existing.closing && existing.matches(options)) {
            await existing.ready;
            await existing.configure(options);
            if (existing.closing) throw new Error("The agent session is closing.");
            return { session: existing, reused: true };
        }
        if (existing.provider === options.provider && existing.executablePath === options.executablePath)
            options = { ...options, externalSessionId: existing.externalId ?? options.externalSessionId };
        await existing.close();
    }
    if (shuttingDown) throw new Error("The agent bridge is shutting down.");

    const session = new Session(options);
    sessions.set(options.threadId, session);
    try {
        await session.ready;
