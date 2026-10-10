import { randomUUID } from "node:crypto";

export type PermissionMode = "supervised" | "autoAcceptEdits" | "auto" | "fullAccess";
export type Decision = "allowOnce" | "allowAlways" | "rejectOnce" | "rejectAlways";
export type ToolStatus = "pending" | "running" | "completed" | "failed" | "cancelled";
export type TurnPhase = "thinking" | "responding" | "runningTool" | "compacting" | "retrying";
// isUsageLimit tells that a limit of the provider's plan was reached.
export type TurnResult = { status: "completed" | "cancelled" } | { status: "failed"; error: string; isUsageLimit?: boolean };
export type CompactionResult = TurnResult | { status: "unsupported" };
export type BackgroundStopResult = "unavailable" | "requested" | "unsupported";

export interface TurnUsage {
    inputTokens?: number;
    outputTokens?: number;
    cachedInputTokens?: number;
    model?: string;
}

export interface ContextUsage extends Omit<TurnUsage, "model"> {
    usedTokens?: number;
    contextWindowTokens?: number;
}

// How much is used of a limit of the provider's plan.
export interface UsageLimit {
    usedPercent: number;
    // The length of the window it counts in.
    windowMinutes?: number;
    resetsAt?: string;
    // The model that it is for, unless it is for all of them.
    model?: string;
    // Whether the provider takes no more requests until it resets.
    isReached?: boolean;
}

interface UserMessage {
    text: string;
    attachments?: { path: string; label: string; mediaType?: string; detail?: string; isImage: boolean }[];
    includeSceneContext?: boolean;
    mentions?: unknown[];
    notes?: ReviewNote[];
}

// What the user marked on a frame or on the timeline, and has to say about it. Times are in seconds from the scene's start, and
// the region is in the scene's pixels. A path is the line drawn by hand, for the app to draw again.
export interface ReviewNote {
    id: string;
    startSeconds: number;
    endSeconds?: number;
    text?: string;
    sceneId?: string;
    sceneName?: string;
    region?: { x: number; y: number; width: number; height: number; path?: number[] };
    elements?: { id: string; name: string; isBehind?: boolean }[];
    imagePath?: string;
}

// An entry of the provider's own record of a conversation. Another session can branch off after it.
export interface SessionPoint { sessionId: string; entryId: string }

export type McpSpec = { type: "stdio"; name: string; command: string; args?: string[]; env?: Record<string, string> };

export interface SessionOptions {
    threadId: string;
    provider: "acp" | "codex" | "claudeCode";
    executablePath: string;
    workingDirectory: string;
    permissionMode: PermissionMode;
    mcpServers: McpSpec[];
    arguments?: string[];
    environment?: Record<string, string>;
    permissionModes?: Partial<Record<PermissionMode, string>>;
    model?: string;
    externalSessionId?: string;
    reasoningEffort?: string;
    // Where a session without an ID of its own branches off.
    forkFrom?: SessionPoint;
    // Whether the agent is to tell what the user may write next, if it can.
    predictsNextMessage?: boolean;
}

export type ModelListOptions = Pick<SessionOptions, "provider" | "executablePath" | "workingDirectory" | "arguments" | "environment">
    & { providerId: string; threadId?: string };

export type SuggestionListOptions = Omit<ModelListOptions, "providerId">;

// A question to a model that belongs to no thread. The model is the one to ask where the provider has no smaller one.
export type TextRequest = Omit<SuggestionListOptions, "threadId"> & Pick<SessionOptions, "permissionModes" | "model">
    & { instructions: string; prompt: string };

export interface ComposerSuggestion {
    name: string;
    description?: string;
    kind: "command" | "skill";
    argumentHint?: string;
    source?: string;
}

export interface ModelDescriptor {
    id: string;
    displayName: string;
    shortName: string;
    providerId: string;
    reasoningEfforts: string[];
    defaultReasoningEffort?: string;
    isSecondary?: boolean;
    isProviderDefault?: boolean;
    resolvedModelId?: string;
    contextWindowTokens?: number;
}

export interface TurnRequest extends UserMessage {
    threadId: string;
    turnId: string;
    // Takes what the agent does by itself, as after a command in the background has ended. Nothing is sent to it.
    isContinuation?: boolean;
    context?: unknown;
    bundledSkills?: { name: string; instructions: string }[];
    providerSkills?: string[];
    previousMessages?: { role: "user" | "assistant"; text: string }[];
    // What turns edited that the conversation has gone back before, while the scene kept it.
    keptEdits?: string[];
}

export interface Permission {
    toolName: string;
    mcpServerName?: string;
    isReadOnly?: boolean;
    description?: string;
    options?: { decision: Decision; label: string }[];
}

export interface Question {
    id: string;
    text: string;
    options?: { label: string; description?: string }[];
    isSecret?: boolean;
    header?: string;
    multiSelect?: boolean;
    isOther?: boolean;
}

export interface ToolOutput {
    type: "text" | "image" | "artifact";
    text?: string;
    mimeType?: string;
    data?: string;
    uri?: string;
}

export interface Subagent { role?: string; description?: string }

export interface PlanStep { text: string; status: "pending" | "inProgress" | "completed" }

// A call that goes on in the background after the turn that made it.
export interface BackgroundCall { turnId: string; toolCallId: string }

type ScopedEvent = { parentToolCallId?: string } & (
    | { type: "reasoningDelta"; text: string }
    | { type: "assistantTextDelta" | "assistantMessageCompleted"; text: string; messageId?: string }
    | { type: "toolCallStarted"; toolCallId: string; toolName: string; mcpServerName?: string; input?: unknown;
        subagent?: Subagent; isBackground?: boolean; backgroundTitle?: string }
    | { type: "toolCallUpdated"; toolCallId: string; status: ToolStatus; message?: string }
    | { type: "toolCallCompleted"; toolCallId: string; status: ToolStatus; outputs?: ToolOutput[] });

export type TimelineEvent = ScopedEvent
    | ({ type: "userMessage" } & UserMessage)
    | { type: "planUpdated"; steps: PlanStep[]; explanation?: string }
    | { type: "permissionRequested"; request: Permission & { requestId: string; threadId: string; turnId: string } }
    | { type: "permissionResolved"; requestId: string; decision: Decision }
    | { type: "userQuestionRequested"; request: { requestId: string; threadId: string; turnId: string; questions: Question[] } }
    | { type: "userQuestionResolved"; requestId: string; answered: boolean }
    | { type: "composerSuggestionsChanged"; suggestions: ComposerSuggestion[] }
    | { type: "backgroundWorkChanged"; running: BackgroundCall[]; waitsForTurn: boolean; mayGoOn: boolean }
    | { type: "turnStarted"; isContinuation?: boolean }
    | { type: "turnCancelled" }
    | { type: "turnPhaseChanged"; phase: TurnPhase; toolName?: string }
    | { type: "contextCompacted" }
    | { type: "contextUsageUpdated"; usage: ContextUsage }
    | ({ type: "turnUsageUpdated" } & TurnUsage)
    | ({ type: "turnCompleted"; durationMs?: number; contextUsage?: ContextUsage } & TurnUsage)
    | { type: "turnFailed"; error: string; diagnosticKind?: "rateLimited" }
    | { type: "sessionStateChanged"; state: "open" | "closed"; externalSessionId?: string; lastEntryId?: string }
    | { type: "sessionTitleChanged"; title: string }
    | { type: "nextMessagePredicted"; text: string }
    | { type: "usageLimitsChanged"; limits: UsageLimit[] }
    | { type: "errorNotice"; message: string };

export const CLIENT_INFO = { name: "beutl", title: "Beutl", version: "1" };

export interface AdapterHost {
    readonly options: SessionOptions;
    saveSessionId(id?: string): void;
    publishSuggestions(suggestions: ComposerSuggestion[]): void;
    publishLimits(limits: UsageLimit[]): void;
    // Tells the name that the agent gave the session by itself.
    publishTitle(title: string): void;
    // Tells what comes of a turn after it has ended, as from a call that goes on.
    publishLate(event: TimelineEvent, turnId: string): void;
    // Tells which calls go on after their turns, and whether the agent does something by itself that waits for a turn, or may
    // do so in a moment.
    publishBackgroundWork(running: BackgroundCall[], waitsForTurn: boolean, mayGoOn: boolean): void;
    terminateProcess(pid: number): Promise<void>;
    disconnected(message: string): void;
}

export interface Adapter {
    // Whether the agent does something by itself that a turn has to take (TurnRequest.isContinuation).
    readonly waitsForTurn?: boolean;
    // Where the conversation ends, once its last turn has.
    readonly lastPoint?: SessionPoint;
    open(): Promise<void>;
    listModels(providerId: string): ModelDescriptor[] | Promise<ModelDescriptor[]>;
    listSuggestions(): Promise<ComposerSuggestion[]>;
    // Whether the agent's process runs, so that asking it starts none.
    readonly isRunning?: boolean;
    // None without a plan, as with an API key.
    readLimits?(): Promise<UsageLimit[]>;
    // Asks a small model, if there is one, in a session of its own that has no tools and is not kept.
    answer(prompt: string, instructions: string): Promise<string>;
    run(turn: Turn): Promise<TurnResult>;
    compact?(turn: Turn): Promise<CompactionResult>;
    steer(turn: Turn, request: TurnRequest): Promise<boolean>;
    stopBackgroundTask?(toolCallId: string): Promise<BackgroundStopResult>;
    // Whether the session can go on after the turn was cancelled. Otherwise it is closed.
    cancel(): Promise<boolean>;
    close(): Promise<void>;
    setMode(mode: PermissionMode): Promise<void>;
    setModel?(model?: string, effort?: string): Promise<void>;
}

export type RequestHost = (method: string, params: unknown, signal?: AbortSignal) => Promise<unknown>;

