using Dante.Application.Agentes;
using Dante.Application.Execucoes;


namespace Dante.Worker.Sessions;

public sealed record AgentSessionStartOptions(
    string WorkingDirectory,
    bool IsGeneral = false,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    AgentPermissionProfile Profile = AgentPermissionProfile.Manual,
    AgentModelSelection? ModelSelection = null,
    IReadOnlyList<AgentToolServer>? ToolServers = null,
    // Linked repositories of the context (AD-58): checkouts the agent may read and write besides the working directory,
    // and the instructions that tell it which they are and how to deliver per repository.
    IReadOnlyList<string>? AdditionalDirectories = null,
    string? ContextInstructions = null,
    // Write step of a new execution (#307, AD-71): the working directory and AdditionalDirectories are the execution's
    // worktrees, the only writable roots. The driver must enforce it with an OS sandbox it confirms at start, with no
    // interactive approval, network, temp dirs or tool servers; a driver that cannot refuses before starting a process.
    bool EscritaConfinada = false,
    // Main checkouts of a confined write step, declared untrusted to the CLI so it neither persists trust for them nor
    // loads their project config. Never a working directory or a writable root.
    IReadOnlyList<string>? ProjetosNaoConfiaveis = null,
    // Review step of a Roteiro (#308): plan profile, the execution worktree as working directory, an OS read-only sandbox
    // without network or interactive approval that the driver confirms at start, and only the dante_coordenacao tool
    // server. A driver that cannot enforce it refuses before starting a process.
    bool LeituraConfinada = false,
    // Isolated read session without repository (#401, AD-105): the whole CLI runs in the OS sandbox seeing only the minimal
    // runtime and an empty directory of its own; the granted tool servers reach it only through the per-session bridge,
    // each one interpreted by its own confined process (AgentToolServer.Confinado). A driver that cannot enforce it refuses
    // before starting a process, never opening the session unconfined.
    bool LeituraIsolada = false,
    // Alias of the main repository of a confined write step (#463, AD-146): the OS sandbox mounts only the build tools the
    // host declared for this project, read-only under /base, and the driver tells the agent how to validate with them.
    string? Projeto = null,
    // Receives each refusal of the provider (a refused request, an error notification, a failed result) once, the moment it
    // arrives, before the driver queues the event or cleans anything up (#403, AD-133). Must not block nor throw.
    Action<string>? ProviderError = null);

// Upstream session id (Claude session_id, Codex thread.id) and the OS id of the process that serves it. Model is the
// model the CLI reports for the session when it says so at start (Codex thread/start), even without a selection.
// UnidadeDeContencao: the native containment unit (AD-63 scope) of the process, recorded in the ledger (AD-67).
public sealed record AgentSessionStarted(string UpstreamSessionId, int ProcessId, string? Model = null,
    string? UnidadeDeContencao = null);

// An explicit refusal before application is different from an uncertain upstream mode.
public sealed class AgentModeRejectedException(string message) : Exception(message);

public sealed class AgentModeUnconfirmedException(string message) : Exception(message);

// A steer refused locally before changing the active turn.
public sealed class AgentSteerRejectedException(string message) : Exception(message);

// A request the provider refused (JSON-RPC error) stays an InvalidOperationException, as every caller expects, carrying the
// provider's own text; the registry keeps that text only when it is a provider limit (#403, AD-133).
public static class AgentProviderRefusal
{
    private const string Key = "Dante.ProviderMessage";

    public static InvalidOperationException Create(string message, string providerMessage)
    {
        var exception = new InvalidOperationException(message);
        exception.Data[Key] = providerMessage;
        return exception;
    }

    public static string? ProviderMessage(Exception exception) => exception.Data[Key] as string;

    // Text of a refusal the provider marked as a limit by an explicit structured indicator (Codex codexErrorInfo
    // usageLimitExceeded or HTTP 429, JSON-RPC code 429, Claude rate_limit_event rejected or assistant error rate_limit), even
    // when its message is generic. The indicator joins the text that the sink, the registry and the queue classify, so the
    // account closes on the refusal itself and the outcome of the turn is a limit (#403, AD-133). A message that already reads
    // as a limit stays as the provider wrote it.
    public static string Limit(string? message, string indicator)
    {
        var text = string.IsNullOrWhiteSpace(message) ? "recusa do provider" : message;
        return ErroDeLimiteDoProvedor.Parece(text) ? text : $"{text} (limite de uso do provider: {indicator})";
    }

    // Text of a refusal of the account's credential (#511, AD-168): HTTP 401, authentication_failed or "OAuth token revoked", from
    // the assistant error envelope or the result. A message that already reads as a credential refusal stays as the provider wrote
    // it; otherwise the indicator joins it, so the sink classifies it by the same rule. Never a limit, even when the envelope said
    // rate_limit.
    public static string Credential(string? message, string indicator)
    {
        var text = string.IsNullOrWhiteSpace(message) ? "recusa do provider" : message;
        return ErroDeCredencialDoProvedor.Parece(text) ? text : $"{text} ({ErroDeCredencialDoProvedor.Indicador}: {indicator})";
    }

    // Every driver hands the refusal to the session's sink BEFORE queueing the event or failing the request: the event
    // channel is bounded and its consumer may be late, and the account must stop admitting the moment the limit arrives
    // (#403, AD-133). Once per refusal received from the provider: the sink treats each call as a new refusal, so the events
    // that repeat it (the failed turn after the error notification) are not reported again. The sink decides whether it is a
    // limit; it must not break the driver's reading loop.
    public static void Report(Action<string>? sink, string? providerMessage)
    {
        if (sink is null || string.IsNullOrEmpty(providerMessage)) return;
        try
        {
            sink(providerMessage);
        }
        catch (Exception)
        {
            // The observer must not break the reading loop.
        }
    }
}

// A turn input the driver refuses before writing anything to the process (#128).
public sealed class AgentInputRejectedException(string message) : Exception(message);

// The upstream conversation after a confirmed clear (#120, AD-32): a new Claude session_id or a new Codex thread id.
public sealed record AgentContextCleared(string UpstreamSessionId);

// A confirmed compaction (#121, AD-32). The token counts are the CLI's own (Claude compact_metadata), null when it does
// not report them (Codex): a reduction is never estimated.
public sealed record AgentContextCompacted(int? PreTokens = null, int? PostTokens = null);

// The context operation did not happen and the previous context is known to be intact: the session stays usable.
// Any other failure of a context operation leaves the context uncertain.
public sealed class AgentContextUnchangedException(string message) : Exception(message);

public enum AgentModeSwitch { Unsupported, Idle, NextTurn }

// Validated protocol capabilities (#61 and #108; docs/spikes/).
public sealed record AgentDriverCapabilities(bool NativeSteer, bool Approvals, bool UserInput)
{
    // Modes (permission profiles) the driver maps to its CLI; a session in any other mode is refused before it starts.
    public IReadOnlyList<AgentPermissionProfile> Modes { get; init; } = AgentSessionModes.All;

    public AgentModeSwitch ModeSwitch { get; init; } = AgentModeSwitch.Unsupported;

    // Images reach the model in the turn and in a native steer: Claude as base64 image blocks, Codex as localImage
    // items (#93 spike, AD-29). Attachments are refused before reaching a driver without it.
    public bool ImageInput { get; init; } = true;

    // Audio and video are prepared by the D.A.N.T.E. before the turn reaches the agent (#96): transcript and frames
    // (MediaPreparingSessionDriver). No CLI receives them natively, so only that wrapper declares it.
    public bool MediaInput { get; init; }

    // The CLI runs user text that starts with "/" as its own command (Claude, #119): such text never becomes a turn.
    // Codex app-server treats it as plain text.
    public bool CommandsInText { get; init; }

    // Native clear validated in #119 (AD-32): Claude /clear on stream-json, Codex a new thread in the same process.
    public bool ClearContext { get; init; }

    // Native compaction validated in #119 (AD-32): Claude /compact on stream-json, Codex thread/compact/start.
    public bool CompactContext { get; init; }

    // Claude stream-json: no mid-turn steer; approvals and AskUserQuestion via --permission-prompt-tool stdio.
    // Modes map to --permission-mode manual|auto|plan (AD-18).
    public static AgentDriverCapabilities Claude { get; } = new(NativeSteer: false, Approvals: true, UserInput: true)
    {
        ModeSwitch = AgentModeSwitch.Idle, CommandsInText = true, ClearContext = true, CompactContext = true
    };

    // Codex app-server: turn/steer; approvals and item/tool/requestUserInput as server requests. User input is
    // EXPERIMENTAL: it needs capabilities.experimentalApi and the plan collaboration mode on 0.157.1.
    // Modes map to approvalPolicy/sandbox and the plan collaboration mode (AD-19).
    public static AgentDriverCapabilities Codex { get; } = new(NativeSteer: true, Approvals: true, UserInput: true)
    {
        ModeSwitch = AgentModeSwitch.NextTurn, ClearContext = true, CompactContext = true
    };

    public static AgentDriverCapabilities For(AgentKind agent) => agent == AgentKind.Codex ? Codex : Claude;
}

// One driver instance owns one long-lived agent process for one session. Upstream ids (Claude session_id,
// Codex threadId/turnId, JSON-RPC ids) stay inside the driver, except the request id echoed back to it.
public interface IAgentSessionDriver : IAsyncDisposable
{
    AgentDriverCapabilities Capabilities { get; }

    // Starts the process and the upstream session/thread; one call per driver instance.
    Task<AgentSessionStarted> StartAsync(AgentSessionStartOptions options, CancellationToken cancellationToken = default);

    // Idle only. NextTurn drivers schedule an override; ModeAppliedEvent confirms the effective policy later.
    Task ChangeModeAsync(AgentPermissionProfile profile, CancellationToken cancellationToken = default) =>
        Task.FromException(new NotSupportedException("Este agente não suporta troca de modo nesta sessão."));

    Task StartTurnAsync(AgentInput input, CancellationToken cancellationToken = default);

    // Idle only (AD-32). Returns after the upstream confirms an empty conversation, keeping process, directory, model,
    // effort and mode. AgentContextUnchangedException: nothing changed; any other exception: the context is uncertain.
    Task<AgentContextCleared> ClearContextAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<AgentContextCleared>(new NotSupportedException("Este agente não limpa a conversa nesta sessão."));

    // Idle only (AD-32). Returns after the upstream confirms the compaction, keeping the same upstream session.
    // Cancelling interrupts it upstream: AgentContextUnchangedException when the history is known to be intact (also
    // when there was nothing to compact); any other exception leaves the context uncertain.
    Task<AgentContextCompacted> CompactContextAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<AgentContextCompacted>(new NotSupportedException("Este agente não compacta a conversa nesta sessão."));

    // Only when Capabilities.NativeSteer; applied at the next model boundary, not preemptively.
    Task SteerAsync(AgentInput input, CancellationToken cancellationToken = default);

    Task InterruptTurnAsync(CancellationToken cancellationToken = default);

    Task RespondAsync(string upstreamRequestId, AgentUserResponse response,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<AgentEvent> ReadEventsAsync(CancellationToken cancellationToken = default);

    // Closes stdin and waits for the process to exit; no input is accepted afterwards.
    Task CloseAsync(CancellationToken cancellationToken = default);
}
