using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Dante.Application.Anexos;
using Dante.Application.Execucoes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;

namespace Dante.Worker.Sessions;

// Claude Code over bidirectional stream-json (AD-15, AD-18): one `claude --print` process per session receives every
// turn on stdin. Approvals and AskUserQuestion arrive as can_use_tool control requests; interrupt is a control
// request too. The upstream session id is fixed with --session-id, so it is known before the first turn.
public sealed class ClaudeSessionDriver(
    IInteractiveAgentProcessLauncher launcher,
    TimeSpan? contextTimeout = null,
    TimeSpan? compactTimeout = null,
    Dante.Application.Agentes.ConfinamentoDeEscrita? confinamento = null) : IAgentSessionDriver
{
    // Autorização de escrita do host (AD-79); sem ela, a padrão, que não inclui o Claude.
    private readonly Dante.Application.Agentes.ConfinamentoDeEscrita confinamento =
        confinamento ?? Dante.Application.Agentes.ConfinamentoDeEscrita.Padrao;
    private const int EventCapacity = 256;
    private const string AskUserQuestionTool = "AskUserQuestion";
    private static readonly TimeSpan CloseGracePeriod = TimeSpan.FromSeconds(10);
    // /clear is local to the CLI (it answered in milliseconds in #119).
    private readonly TimeSpan clearTimeout = contextTimeout ?? TimeSpan.FromSeconds(30);
    // Compaction summarizes the conversation with the model: it grows with the context (6–12 s on short ones in #119).
    private readonly TimeSpan compactTimeout = compactTimeout ?? TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InterruptedOperationGrace = TimeSpan.FromSeconds(30);

    // Bounded like the process output (AD-17): a slow consumer pauses the reader and, through the pipe, the agent.
    private readonly Channel<AgentEvent> events = Channel.CreateBounded<AgentEvent>(
        new BoundedChannelOptions(EventCapacity) { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource lifetime = new();
    private readonly object gate = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonObject>> awaitingResponses = [];
    private readonly Dictionary<string, PendingControl> pendingControls = [];
    private readonly Dictionary<string, ToolUse> tools = [];
    private InteractiveAgentProcess? process;
    // A /clear or /compact in flight (#120, #121): its messages are the driver's, not a turn of the conversation.
    private ContextOperation? operation;
    private string? currentMessageId;
    private bool interruptRequested;
    private bool confined;
    private bool closing;
    private bool ended;
    private long nextControlId;
    private int started;
    // Provider refusals go here before the event channel and before any cleanup (#403, AD-133).
    private Action<string>? providerError;
    // Limit refusals already reported in the active turn by an explicit structured signal (#403, AD-133). Each rejected
    // rate_limit_event is keyed by its window and reset ("five_hour|1735689600"): the identical signal repeated is the same
    // refusal, while another window or another reset is a new refusal that reaches the account (it may carry a longer reset).
    // The assistant error rate_limit and the failed result carry no window: they repeat whatever was already reported and only
    // count when nothing was. The result ends the turn and clears the set; an allowed status closes the rejection of its window.
    private readonly HashSet<string> reportedRefusals = new(StringComparer.Ordinal);
    // A credential refusal already reported in the active turn (#511, AD-168): the API error envelope and the failed result that
    // follows are the same refusal. Separate from the limits: a credential refusal after a rejected window is still reported.
    private bool credentialReported;

    public AgentDriverCapabilities Capabilities => AgentDriverCapabilities.Claude;

    public async Task<AgentSessionStarted> StartAsync(
        AgentSessionStartOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Interlocked.Exchange(ref started, 1) == 1)
        {
            throw new InvalidOperationException("Este driver já iniciou uma sessão.");
        }
        providerError = options.ProviderError;

        // #307: permission modes are not an OS sandbox. A confined write session only starts when the host authorized
        // Claude writes through the OS sandbox (AD-79) AND the launcher runs the whole CLI process in the OS sandbox of
        // #341 (bubblewrap inside the AD-63 scope: the worktrees are the only writable roots, the Git common dir is
        // read-only, egress only to the provider). Otherwise it is refused before any process exists. A prompt
        // instruction is never a substitute, and neither condition alone is enough.
        if (options.EscritaConfinada)
        {
            if (confinamento.Origem(AgentKind.Claude) != Dante.Application.Agentes.OrigemDoConfinamento.SandboxDeSo ||
                !launcher.SuportaSandboxDeSo(AgentKind.Claude))
                throw new AgentProtocolException(Dante.Application.Agentes.ConfinamentoDeEscrita.RecusaDoClaude);
            if (options.Profile == AgentPermissionProfile.Plan || options.IsGeneral || options.ToolServers is { Count: > 0 })
                throw new AgentProtocolException(
                    "Escrita confinada via Claude exige perfil acima de plan, modo repositório e nenhum servidor de ferramentas.");
        }
        // #401 (AD-105): the isolated read session runs the whole CLI in the OS sandbox, without repository, and the granted
        // tool servers reach it only through the per-session bridge, each one interpreted by its own confined process outside
        // the Worker. Without the sandbox, or with a server that cannot run that way, it is refused before any process
        // exists: never opened unconfined.
        if (options.LeituraIsolada)
        {
            if (!launcher.SuportaSandboxDeSo(AgentKind.Claude))
                throw new AgentProtocolException(
                    "Leitura isolada via Claude exige o sandbox de SO disponível no host; nada foi iniciado.");
            if (options.EscritaConfinada || options.LeituraConfinada || options.AdditionalDirectories is { Count: > 0 })
                throw new AgentProtocolException("Leitura isolada não abre repositório nem combina com escrita ou revisão confinada.");
            if ((options.ToolServers ?? []).Any(server => server.Confinado is null))
                throw new AgentProtocolException(
                    "Um servidor de ferramentas concedido não tem processo confinado para a ponte do sandbox; nada foi iniciado.");
        }
        // #518 (AD-173): the confined review of a Roteiro runs the whole CLI in the OS sandbox with the worktree read-only, and
        // dante_coordenacao is the only server, through the per-session bridge. It needs its own host authorization (allowing
        // writes does not allow reviews) and the sandbox; without either, or without the bridge, no process exists.
        if (options.LeituraConfinada)
        {
            if (confinamento.OrigemDaRevisao(AgentKind.Claude) != Dante.Application.Agentes.OrigemDoConfinamento.SandboxDeSo ||
                !launcher.SuportaSandboxDeSo(AgentKind.Claude))
                throw new AgentProtocolException("Revisão confinada via Claude recusada: " +
                    Dante.Application.Agentes.ConfinamentoDeEscrita.RecusaDaRevisao);
            if (options.Profile != AgentPermissionProfile.Plan || options.IsGeneral || options.EscritaConfinada ||
                options.AdditionalDirectories is { Count: > 0 })
                throw new AgentProtocolException("Revisão confinada via Claude exige perfil plan e só a worktree revisada, sem escrita.");
            if (options.ToolServers is not [{ Confinado: not null } unico] ||
                unico.Name != Coordenacao.ServidorMcpDeCoordenacao.Nome)
                throw new AgentProtocolException("Revisão confinada via Claude exige o dante_coordenacao, e só ele, pela ponte do " +
                    "sandbox; nada foi iniciado.");
        }
        // Build tools of the write step's project (#463, AD-146): the sandbox mounts them, and the prompt says where they are
        // and which command validates the delivery. Without a section for the alias, nothing changes.
        var projeto = options.EscritaConfinada ? options.Projeto : null;
        if (projeto is not null && launcher.InstrucoesDoProjetoNoSandbox(AgentKind.Claude, projeto) is { } ferramentas)
            options = options with
            {
                ContextInstructions = options.ContextInstructions is { } instrucoes ? instrucoes + "\n" + ferramentas : ferramentas
            };
        var sessionId = Guid.NewGuid().ToString();
        var request = new AgentProcessRequest(
            AgentKind.Claude,
            options.WorkingDirectory,
            BuildArguments(sessionId, options),
            options.IsGeneral,
            options.EnvironmentVariables,
            options.EscritaConfinada
                ? new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita, options.AdditionalDirectories ?? []) { Projeto = projeto }
                : options.LeituraIsolada || options.LeituraConfinada
                    ? new PedidoDeSandboxDeSo(options.LeituraConfinada ? ModoDoSandbox.Leitura : ModoDoSandbox.LeituraIsolada)
                    {
                        // Mesma ordem dos servidores no --mcp-config: o índice liga cada um ao seu socket.
                        Ferramentas = (options.ToolServers ?? []).Select(server =>
                            new CanalDeFerramentaDoSandbox(server.Name, server.Confinado!)).ToArray()
                    }
                    : null);
        var agent = await launcher.StartAsync(request, cancellationToken: cancellationToken);
        lock (gate)
        {
            process = agent;
            confined = options.EscritaConfinada || options.LeituraConfinada;
        }

        _ = ReadOutputAsync(agent);
        try
        {
            await SendControlAsync(new JsonObject { ["subtype"] = "initialize" }, cancellationToken);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }

        return new AgentSessionStarted(sessionId, agent.ProcessId, UnidadeDeContencao: agent.UnidadeDeContencao);
    }

    public async Task ChangeModeAsync(AgentPermissionProfile profile, CancellationToken cancellationToken = default)
    {
        // The confined write (#341) and review (#518) sessions have a fixed mode for the whole session.
        lock (gate)
        {
            if (confined) throw new AgentModeRejectedException("A sessão confinada não troca de modo.");
        }
        var result = await SendControlAsync(new JsonObject
        {
            ["subtype"] = "set_permission_mode", ["mode"] = PermissionMode(profile)
        }, cancellationToken).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        // Claude normalizes manual to default (2.1.287). Never infer success from an empty response.
        var expected = profile == AgentPermissionProfile.Manual ? "default" : PermissionMode(profile);
        if (GetString(result, "mode") != expected)
            throw new AgentModeUnconfirmedException("O Claude não confirmou o modo solicitado.");
    }

    public async Task StartTurnAsync(AgentInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Text);
        // Defense in depth (#128): the registry refuses it first; nothing is written and no turn starts here.
        if (AgentInput.StartsWithCommand(input.Text))
            throw new AgentInputRejectedException(AgentInput.CommandRefusal(AgentKind.Claude));
        var agent = RequireOpen();
        var content = await ContentAsync(input, cancellationToken);
        lock (gate)
        {
            interruptRequested = false;
        }

        // Written before the message, so everything the turn produces comes after it.
        await events.Writer.WriteAsync(new TurnStartedEvent(), cancellationToken);
        await WriteAsync(agent, new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = content }
        }, cancellationToken);
    }

    // The only path that writes a slash command (AD-32): the CLI confirms /clear with conversation_reset and then a result
    // with the new session_id. Nothing of it reaches the conversation as a turn.
    public async Task<AgentContextCleared> ClearContextAsync(CancellationToken cancellationToken = default)
    {
        var agent = RequireOpen();
        var clear = new ContextOperation();
        lock (gate)
        {
            if (operation is not null || tools.Count != 0 || pendingControls.Count != 0)
                throw new AgentContextUnchangedException("A sessão do Claude não está ociosa; a conversa não foi limpa.");
            operation = clear;
        }

        try
        {
            await WriteAsync(agent, new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = "/clear" }
            }, cancellationToken);
            var result = await clear.Result.Task.WaitAsync(clearTimeout, cancellationToken);
            if (!clear.ResetSeen)
                throw new AgentContextUnchangedException("O Claude não confirmou a limpeza; a conversa anterior continua.");
            if (GetString(result, "subtype") != "success" || result["is_error"]?.GetValueKind() == JsonValueKind.True)
                throw new AgentProtocolException("O Claude reiniciou a conversa mas não concluiu o /clear.");
            return new AgentContextCleared(GetString(result, "session_id") ?? clear.SessionId
                ?? throw new AgentProtocolException("O Claude limpou a conversa sem informar o novo session_id."));
        }
        finally
        {
            lock (gate)
            {
                if (operation == clear) operation = null;
            }
        }
    }

    // /compact (#121, AD-32): confirmed only by compact_boundary, which carries the CLI's own token counts and keeps the
    // session_id. Without a boundary the result means there was nothing to compact, or the compaction failed with the
    // history intact. Cancelling or running out of time interrupts it upstream and waits for the CLI to say so.
    public async Task<AgentContextCompacted> CompactContextAsync(CancellationToken cancellationToken = default)
    {
        var agent = RequireOpen();
        var compact = new ContextOperation();
        lock (gate)
        {
            if (operation is not null || tools.Count != 0 || pendingControls.Count != 0)
                throw new AgentContextUnchangedException("A sessão do Claude não está ociosa; a conversa não foi compactada.");
            operation = compact;
        }

        try
        {
            await WriteAsync(agent, new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = "/compact" }
            }, cancellationToken);
            try
            {
                await compact.Result.Task.WaitAsync(compactTimeout, cancellationToken);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
                await WriteAsync(agent, new JsonObject
                {
                    ["type"] = "control_request",
                    ["request_id"] = NextControlId(),
                    ["request"] = new JsonObject { ["subtype"] = "interrupt" }
                }, CancellationToken.None);
                try
                {
                    await compact.Result.Task.WaitAsync(InterruptedOperationGrace, CancellationToken.None);
                }
                catch (TimeoutException)
                {
                    throw new TimeoutException("O Claude não encerrou a compactação interrompida.");
                }

                if (!compact.Compacted)
                    throw new AgentContextUnchangedException(exception is TimeoutException
                        ? "A compactação passou do limite e foi interrompida; a conversa anterior foi mantida."
                        : "A compactação foi cancelada; a conversa anterior foi mantida.");
            }

            if (compact.Compacted) return new AgentContextCompacted(compact.PreTokens, compact.PostTokens);
            throw new AgentContextUnchangedException(compact.CompactFailed
                ? $"O Claude não concluiu a compactação ({compact.CompactError ?? "erro desconhecido"}); a conversa " +
                  "anterior foi mantida."
                : "Não havia o que compactar: a conversa ainda não tem mensagens suficientes.");
        }
        finally
        {
            lock (gate)
            {
                if (operation == compact) operation = null;
            }
        }
    }

    // Text only stays a plain string. Images go as base64 image blocks, each after a label with its position and name,
    // and the user's text last (#93 spike, AD-29).
    private static async Task<JsonNode> ContentAsync(AgentInput input, CancellationToken cancellationToken)
    {
        if (input.Attachments.Count == 0) return input.Text;
        var content = new JsonArray();
        for (var index = 0; index < input.Attachments.Count; index++)
        {
            var image = input.Attachments[index];
            if (image.Kind != AttachmentKind.Image)
                throw new ArgumentException("O Claude só recebe imagens como anexo.", nameof(input));
            content.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = $"Imagem {index + 1}" + (image.Name is null ? ":" : $" ({image.Name}):")
            });
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject
                {
                    ["type"] = "base64",
                    ["media_type"] = image.MediaType,
                    ["data"] = Convert.ToBase64String(await File.ReadAllBytesAsync(image.Path, cancellationToken))
                }
            });
        }

        content.Add(new JsonObject { ["type"] = "text", ["text"] = input.Text });
        return content;
    }

    public Task SteerAsync(AgentInput input, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("O Claude não tem steer nativo: interrompa o turno e envie a mensagem.");

    // The turn ends with a result that the driver reports as Interrupted; the process keeps serving the session.
    public Task InterruptTurnAsync(CancellationToken cancellationToken = default)
    {
        var agent = RequireOpen();
        lock (gate)
        {
            interruptRequested = true;
            pendingControls.Clear();
        }

        return WriteAsync(agent, new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = NextControlId(),
            ["request"] = new JsonObject { ["subtype"] = "interrupt" }
        }, cancellationToken);
    }

    public Task RespondAsync(
        string upstreamRequestId,
        AgentUserResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamRequestId);
        ArgumentNullException.ThrowIfNull(response);
        var agent = RequireOpen();
        JsonObject result;
        lock (gate)
        {
            if (!pendingControls.TryGetValue(upstreamRequestId, out var pending))
            {
                throw new InvalidOperationException($"A solicitação {upstreamRequestId} não está pendente no Claude.");
            }

            result = (pending.Questions, response) switch
            {
                (null, AgentApprovalResponse approval) => ApprovalResult(pending, approval),
                ({ } questions, AgentInputResponse answers) => InputResult(pending, questions, answers),
                _ => throw new ArgumentException(
                    $"A solicitação {upstreamRequestId} não aceita esse tipo de resposta.", nameof(response))
            };
            pendingControls.Remove(upstreamRequestId);
        }

        return WriteAsync(agent, new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = upstreamRequestId,
                ["response"] = result
            }
        }, cancellationToken);
    }

    // Completes normally after CloseAsync; ends with AgentProtocolException when the protocol breaks or the process
    // dies on its own.
    public IAsyncEnumerable<AgentEvent> ReadEventsAsync(CancellationToken cancellationToken = default) =>
        events.Reader.ReadAllAsync(cancellationToken);

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        InteractiveAgentProcess? agent;
        lock (gate)
        {
            closing = true;
            agent = process;
        }

        if (agent is not null)
        {
            // Claude ends the session when stdin reaches EOF; StopAsync kills the tree after the grace period.
            await agent.StopAsync(CloseGracePeriod).WaitAsync(cancellationToken);
        }
        else
        {
            End(null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        InteractiveAgentProcess? agent;
        lock (gate)
        {
            closing = true;
            agent = process;
        }

        if (agent is not null)
        {
            await agent.DisposeAsync();
        }

        await lifetime.CancelAsync();
        End(null);
    }

    internal static List<string> BuildArguments(string sessionId, AgentSessionStartOptions options)
    {
        // The prompt never goes on the command line: every turn is a JSON message on stdin.
        List<string> arguments =
        [
            "--print", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--include-partial-messages", "--session-id", sessionId
        ];
        if (options.EscritaConfinada)
        {
            // Only reachable through the OS sandbox (the request carries it and the launcher refuses otherwise): the
            // sandbox is the guarantee, so there is no interactive approval, like Codex approvalPolicy never (AD-71), and
            // no MCP server at all (strict config without any).
            arguments.AddRange(["--permission-mode", "bypassPermissions", "--strict-mcp-config"]);
        }
        else
        {
            // The review is manual, not plan (#518): in plan the CLI asks for approval of entregar_resultado even when it is in
            // --allowedTools, and nobody approves it. Read-only comes from the sandbox and from --tools, not from the mode.
            arguments.AddRange(["--permission-mode",
                PermissionMode(options.LeituraConfinada ? AgentPermissionProfile.Manual : options.Profile),
                // Without it Claude denies escalations itself instead of asking the host.
                "--permission-prompt-tool", "stdio"]);
        }
        arguments.AddRange(["--append-system-prompt",
            ContratoDaConversaParaAgentes.ParaSessao(options.ToolServers, options.ContextInstructions)]);
        if (options.IsGeneral || options.LeituraIsolada)
        {
            // Same restrictions as the one-shot General Mode, plus AskUserQuestion so the agent can ask the user. The
            // isolated read session (#401) has no repository either: same tools, inside the OS sandbox.
            arguments.AddRange(["--restricted", "--strict-mcp-config", "--tools", "Read,Write,Edit,AskUserQuestion"]);
        }
        else if (options.LeituraConfinada)
        {
            // The reviewed worktree is untrusted (#518, AD-173): its hooks, settings, .mcp.json, skills, commands, agents and
            // CLAUDE.md are ignored, and the only built-in tools read files. Proven against 2.1.357 with a hostile repository.
            arguments.AddRange(["--restricted", "--strict-mcp-config", "--tools", "Read,Grep,Glob", "--disable-slash-commands"]);
        }

        // Linked repositories (AD-58) get the same tool access as the working directory; never in General Mode.
        foreach (var directory in DiretoriosVinculados.Validar(options.AdditionalDirectories, options.IsGeneral))
            arguments.AddRange(["--add-dir", directory]);

        // D.A.N.T.E. tool servers (#224): read-only tools run without asking, and so do the closed-world coordination
        // tools pre-authorized for the session (#309); the others follow the permission mode and reach the host as
        // can_use_tool. The config holds no secret (it is visible on the command line).
        if (options.ToolServers is { Count: > 0 } servers)
        {
            arguments.AddRange(["--mcp-config", McpConfig(options.LeituraIsolada || options.LeituraConfinada ? NoSandbox(servers) : servers)]);
            var readOnly = servers.SelectMany(server => server.ReadOnlyTools.Concat(server.PreAuthorizedTools ?? [])
                .Select(tool => $"mcp__{server.Name}__{tool}")).ToArray();
            if (readOnly.Length > 0) arguments.AddRange(["--allowedTools", string.Join(',', readOnly)]);
        }

        // Without a selection the CLI picks its own default model (#77).
        if (options.ModelSelection?.Model is { } model) arguments.AddRange(["--model", model]);
        if (options.ModelSelection?.Effort is { } effort) arguments.AddRange(["--effort", effort]);
        return arguments;
    }

    // Isolated read (#401) and confined review (#518): the CLI inside the sandbox starts the fixed relay to the session socket of each server, in list
    // order, with an empty environment. The host command, its arguments (pipe name) and its environment (session token)
    // never reach the sandbox.
    private static IReadOnlyList<AgentToolServer> NoSandbox(IReadOnlyList<AgentToolServer> servers) => servers
        .Select((server, indice) =>
        {
            var (comando, argumentos) = PonteDeFerramentas.Comando(indice);
            return server with { Command = comando, Arguments = argumentos, Environment = new Dictionary<string, string>() };
        }).ToArray();

    private static string McpConfig(IReadOnlyList<AgentToolServer> servers) => new JsonObject
    {
        ["mcpServers"] = new JsonObject(servers.Select(server => KeyValuePair.Create(server.Name, (JsonNode?)new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = server.Command,
            ["args"] = new JsonArray(server.Arguments.Select(argument => (JsonNode?)argument).ToArray()),
            ["env"] = new JsonObject(server.Environment.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)))
        })))
    }.ToJsonString();

    private static string PermissionMode(AgentPermissionProfile profile) => profile switch
    {
        AgentPermissionProfile.Manual => "manual",
        AgentPermissionProfile.Auto => "auto",
        AgentPermissionProfile.Plan => "plan",
        _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "Perfil de permissão desconhecido.")
    };

    private static JsonObject ApprovalResult(PendingControl pending, AgentApprovalResponse approval)
    {
        if (approval.Decision == AgentApprovalDecision.Deny)
        {
            return new JsonObject
            {
                ["behavior"] = "deny",
                ["message"] = string.IsNullOrWhiteSpace(approval.Reason) ? "Negado pelo usuário." : approval.Reason
            };
        }

        var result = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = pending.Input.DeepClone() };
        // "For the session" applies only the suggestions scoped to the session (e.g. setMode acceptEdits); the
        // persistent ones (userSettings, projectSettings, localSettings) were dropped when the request arrived.
        if (approval.Decision == AgentApprovalDecision.ApproveForSession && pending.Suggestions is { Count: > 0 })
        {
            result["updatedPermissions"] = pending.Suggestions.DeepClone();
        }

        return result;
    }

    // /approve-session must never write a permission that outlives the session.
    private static JsonArray SessionSuggestions(JsonArray? suggestions) =>
        new((suggestions ?? [])
            .OfType<JsonObject>()
            .Where(suggestion => GetString(suggestion, "destination") == "session")
            .Select(suggestion => (JsonNode?)suggestion.DeepClone())
            .ToArray());

    // AskUserQuestion takes the answers inside updatedInput, keyed by the question text.
    private static JsonObject InputResult(
        PendingControl pending,
        IReadOnlyList<AgentQuestion> questions,
        AgentInputResponse response)
    {
        var answers = new JsonObject();
        foreach (var (id, answer) in response.Answers)
        {
            var question = questions.FirstOrDefault(candidate => candidate.Id == id)
                           ?? throw new ArgumentException($"A pergunta {id} não existe nesta solicitação.",
                               nameof(response));
            answers[question.Text] = answer;
        }

        var input = (JsonObject)pending.Input.DeepClone();
        input["answers"] = answers;
        return new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input };
    }

    private async Task ReadOutputAsync(InteractiveAgentProcess agent)
    {
        try
        {
            await foreach (var line in agent.Output.ReadAllAsync(lifetime.Token))
            {
                // stderr carries diagnostics, not protocol messages.
                if (line.Stream == AgentOutputStream.StandardError || string.IsNullOrWhiteSpace(line.Text))
                {
                    continue;
                }

                await HandleAsync(Parse(line.Text));
            }

            var exit = await agent.Completion;
            bool expected;
            lock (gate)
            {
                expected = closing;
            }

            End(expected ? null : new AgentProtocolException(
                $"O processo do Claude encerrou inesperadamente (código {exit.ExitCode})."));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            End(null);
        }
        catch (Exception exception)
        {
            End(exception as AgentProtocolException
                ?? new AgentProtocolException("Falha ao ler a saída do Claude.", exception));
            agent.Kill();
        }
    }

    private static JsonObject Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject
                   ?? throw new AgentProtocolException("O Claude enviou uma mensagem stream-json que não é um objeto.");
        }
        catch (JsonException exception)
        {
            throw new AgentProtocolException("O Claude enviou uma linha fora do protocolo stream-json.", exception);
        }
    }

    private async Task HandleAsync(JsonObject message)
    {
        // Before the context operation takes the message and before any event is queued: an explicit limit stops the account
        // even while the result is still pending (#403, AD-133).
        ReportLimitSignal(message);
        ContextOperation? current;
        lock (gate) current = operation;
        if (current is not null && HandleOperation(current, message))
        {
            if (GetString(message, "type") == "result")
                lock (gate)
                {
                    reportedRefusals.Clear();
                    credentialReported = false;
                }
            return;
        }
        switch (GetString(message, "type"))
        {
            case "control_response":
                HandleControlResponse(message["response"] as JsonObject);
                break;
            case "control_request":
                await HandleControlRequestAsync(message);
                break;
            case "control_cancel_request":
                lock (gate)
                {
                    pendingControls.Remove(GetString(message, "request_id") ?? "");
                }

                break;
            case "stream_event":
                await HandleStreamEventAsync(message["event"] as JsonObject);
                break;
            case "assistant":
                await HandleAssistantAsync(message["message"] as JsonObject);
                break;
            case "user":
                await HandleToolResultsAsync(message["message"] as JsonObject);
                break;
            case "result":
                await HandleResultAsync(message);
                break;
            // system (init, status) and future types carry nothing the session needs; rate_limit_event only matters to the
            // account, in ReportLimitSignal.
        }
    }

    // The explicit limit signals of stream-json (#403, AD-133): rate_limit_event with rate_limit_info.status "rejected" (the
    // provider refused for the window; "allowed" and "allowed_warning" are not refusals and close a previous rejection of the
    // same window) and the assistant envelope with error "rate_limit". Reported before the result, once per distinct refusal:
    // a rejection of another window, or of the same window with another reset, is reported too, so the account rereads the
    // reset and keeps the longer deadline; the identical rejection repeated, the assistant error after a rejection and the
    // failed result that follows are the same refusal and are not reported again.
    private void ReportLimitSignal(JsonObject message)
    {
        var refused = new List<string>(2);
        lock (gate)
        {
            switch (GetString(message, "type"))
            {
                case "rate_limit_event":
                    var info = message["rate_limit_info"] as JsonObject;
                    var status = GetString(info, "status");
                    var window = GetString(info, "rateLimitType");
                    if (status == "rejected")
                    {
                        if (reportedRefusals.Add(RefusalKey(window, info?["resetsAt"]?.ToJsonString())))
                        {
                            refused.Add(AgentProviderRefusal.Limit(
                                "O Claude recusou o turno pelo limite de uso" + (window is not null ? $" ({window})" : "") + ".",
                                "rate_limit_event rejected"));
                        }
                    }
                    else if (status is not null)
                    {
                        // The window is allowed again: its next rejection is a new refusal. Without a window, every one is.
                        if (window is null) reportedRefusals.Clear();
                        else reportedRefusals.RemoveWhere(key => key.StartsWith(window + "|", StringComparison.Ordinal) ||
                                                                 key == AssistantRefusal);
                    }

                    break;
                // The API error envelope (#511, AD-168): the credential refusal (HTTP 401, authentication_failed or the revoked OAuth
                // token, whatever the error field says) and the limit are two signals, classified and deduplicated on their own. A
                // repeated credential envelope is the same credential refusal, and its error field rate_limit alone is not a limit
                // (the CLI labels it so after a rejected window); a limit already reported does not hide the credential. A limit that
                // the text itself names (429 in the same envelope as the 401) is still a limit, reported once per turn like the
                // other limit signals, so the credential never hides it either.
                case "assistant" when ApiError(message):
                    var text = AssistantText(message["message"] as JsonObject);
                    var error = GetString(message, "error");
                    var credential = error == "authentication_failed" || ErroDeCredencialDoProvedor.Parece(text);
                    if (credential && !credentialReported)
                    {
                        credentialReported = true;
                        // The indicator never repeats a limit's error field (rate_limit): the credential's refusal must not read as a limit.
                        refused.Add(CredentialOnly(text,
                            $"assistant error {(error == "authentication_failed" ? error : "api")}"));
                    }

                    if ((ErroDeLimiteDoProvedor.Parece(text) || (error == "rate_limit" && !credential)) &&
                        reportedRefusals.Count == 0)
                    {
                        reportedRefusals.Add(AssistantRefusal);
                        refused.Add(LimitOnly(text, $"assistant error {error ?? "api"}"));
                    }

                    break;
            }
        }

        foreach (var refusal in refused) AgentProviderRefusal.Report(providerError, refusal);
    }

    private const string AssistantRefusal = "assistant";

    // Each signal's own refusal (#511, AD-168): a text that carries both (a 401 and a 429 together) goes on as each one by its
    // indicator, without the other's text, so the credential's refusal is only a credential refusal and the limit's only a limit.
    private static string CredentialOnly(string? text, string indicator) =>
        ErroDeLimiteDoProvedor.Parece(text) ? AgentProviderRefusal.Credential(null, indicator) : AgentProviderRefusal.Credential(text, indicator);

    private static string LimitOnly(string? text, string indicator) =>
        ErroDeCredencialDoProvedor.Parece(text) ? AgentProviderRefusal.Limit(null, indicator) : AgentProviderRefusal.Limit(text, indicator);

    // An assistant message the CLI made from a provider error: the error field or the isApiErrorMessage flag. Never the model's text.
    private static bool ApiError(JsonObject message) =>
        GetString(message, "error") is not null || message["isApiErrorMessage"]?.GetValueKind() == JsonValueKind.True;

    private static string RefusalKey(string? window, string? resetsAt) => $"{window ?? "?"}|{resetsAt ?? "?"}";

    private static string? AssistantText(JsonObject? message) =>
        string.Join(" ", (message?["content"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(block => GetString(block, "type") == "text")
            .Select(block => GetString(block, "text"))
            .Where(text => !string.IsNullOrWhiteSpace(text))) is { Length: > 0 } text ? text : null;

    // While a context operation runs, its reset, init and result belong to it and nothing becomes a conversation event.
    // Control messages (responses, cancellations) keep their normal path.
    private static bool HandleOperation(ContextOperation current, JsonObject message)
    {
        switch (GetString(message, "type"))
        {
            case "conversation_reset" when GetString(message, "trigger") == "clear":
                current.ResetSeen = true;
                return true;
            case "system" when GetString(message, "subtype") == "init":
                current.SessionId = GetString(message, "session_id");
                return true;
            case "system" when GetString(message, "subtype") == "compact_boundary":
                current.Compacted = true;
                current.PreTokens = TokenCount(message["compact_metadata"]?["pre_tokens"]);
                current.PostTokens = TokenCount(message["compact_metadata"]?["post_tokens"]);
                return true;
            case "system" when GetString(message, "subtype") == "status" &&
                               GetString(message, "compact_result") == "failed":
                current.CompactFailed = true;
                current.CompactError = GetString(message, "compact_error");
                return true;
            case "result":
                current.Result.TrySetResult(message);
                return true;
            case "assistant" or "user" or "stream_event" or "system" or "conversation_reset":
                return true;
            default:
                return false;
        }
    }

    private void HandleControlResponse(JsonObject? response)
    {
        var requestId = GetString(response, "request_id");
        TaskCompletionSource<JsonObject>? waiter;
        lock (gate)
        {
            if (requestId is null || !awaitingResponses.Remove(requestId, out waiter))
            {
                return;
            }
        }

        if (GetString(response, "subtype") == "success")
        {
            waiter.TrySetResult(response!["response"] as JsonObject ?? []);
        }
        else
        {
            // The refusal (e.g. a 429 at initialize) reaches the sink before the caller sees the failure and, at start, before
            // the driver disposes itself (#403).
            var refused = GetString(response, "error") ?? "erro desconhecido";
            AgentProviderRefusal.Report(providerError, refused);
            waiter.TrySetException(new AgentProtocolException($"O Claude recusou a solicitação de controle: {refused}."));
        }
    }

    private async Task HandleControlRequestAsync(JsonObject message)
    {
        var requestId = GetString(message, "request_id")
                        ?? throw new AgentProtocolException("O Claude enviou uma solicitação de controle sem id.");
        var request = message["request"] as JsonObject;
        if (GetString(request, "subtype") != "can_use_tool")
        {
            // Nothing else is enabled by the driver's flags; answering keeps Claude from waiting forever.
            await WriteAsync(RequireOpen(), new JsonObject
            {
                ["type"] = "control_response",
                ["response"] = new JsonObject
                {
                    ["subtype"] = "error",
                    ["request_id"] = requestId,
                    ["error"] = "Solicitação não suportada pelo D.A.N.T.E."
                }
            }, lifetime.Token);
            return;
        }

        var toolName = GetString(request, "tool_name") ?? "";
        var input = request!["input"] as JsonObject ?? [];
        AgentEvent requested;
        PendingControl pending;
        if (toolName == AskUserQuestionTool)
        {
            var questions = (input["questions"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Select((question, index) => new AgentQuestion(
                    $"q{index + 1}",
                    GetString(question, "question") ?? "",
                    (question["options"] as JsonArray ?? [])
                    .OfType<JsonObject>()
                    .Select(option => GetString(option, "label") ?? "")
                    .ToArray()))
                .ToArray();
            pending = new PendingControl(input, null, questions);
            requested = new UserInputRequestedEvent(requestId, questions);
        }
        else
        {
            pending = new PendingControl(
                input, SessionSuggestions(request["permission_suggestions"] as JsonArray), null);
            requested = new ApprovalRequestedEvent(
                requestId, ToolKind(toolName), Describe(toolName, input), GetString(input, "description"))
            { CanApproveForSession = pending.Suggestions is { Count: > 0 } };
        }

        // Registered before the event leaves, so an immediate answer finds it.
        lock (gate)
        {
            pendingControls[requestId] = pending;
        }

        await EmitAsync(requested);
    }

    private async Task HandleStreamEventAsync(JsonObject? streamEvent)
    {
        switch (GetString(streamEvent, "type"))
        {
            case "message_start":
                currentMessageId = GetString(streamEvent!["message"] as JsonObject, "id");
                break;
            case "content_block_delta" when streamEvent!["delta"] is JsonObject delta &&
                                            GetString(delta, "type") == "text_delta" &&
                                            GetString(delta, "text") is { Length: > 0 } text:
                await EmitAsync(new MessageDeltaEvent(currentMessageId ?? "", text));
                break;
        }
    }

    private async Task HandleAssistantAsync(JsonObject? message)
    {
        var messageId = GetString(message, "id") ?? "";
        foreach (var block in (message?["content"] as JsonArray ?? []).OfType<JsonObject>())
        {
            switch (GetString(block, "type"))
            {
                case "text" when GetString(block, "text") is { Length: > 0 } text:
                    await EmitAsync(new MessageCompletedEvent(messageId, text));
                    break;
                case "tool_use" when GetString(block, "id") is { } toolId &&
                                     GetString(block, "name") is { } name && name != AskUserQuestionTool:
                    // AskUserQuestion is reported as a user input request instead of a tool.
                    var input = block["input"] as JsonObject ?? [];
                    var kind = ToolKind(name);
                    lock (gate)
                    {
                        tools[toolId] = new ToolUse(kind, kind == AgentToolKind.FileChange ? FilePath(input) : null);
                    }

                    await EmitAsync(ApresentacaoDeFerramentas.DoClaude(toolId, kind, name, Describe(name, input)));
                    break;
            }
        }
    }

    private async Task HandleToolResultsAsync(JsonObject? message)
    {
        foreach (var block in (message?["content"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (GetString(block, "type") != "tool_result" || GetString(block, "tool_use_id") is not { } toolId)
            {
                continue;
            }

            ToolUse? tool;
            lock (gate)
            {
                tools.Remove(toolId, out tool);
            }

            if (tool is null)
            {
                continue;
            }

            var succeeded = block["is_error"]?.GetValueKind() != JsonValueKind.True;
            await EmitAsync(new ToolCompletedEvent(toolId, tool.Kind, succeeded, ContentText(block["content"])));
            if (succeeded && tool.Path is { } path)
            {
                await EmitAsync(new FileChangeEvent([path]));
            }
        }
    }

    private async Task HandleResultAsync(JsonObject result)
    {
        bool interrupted;
        bool alreadyReported;
        bool credentialAlreadyReported;
        lock (gate)
        {
            interrupted = interruptRequested;
            interruptRequested = false;
            alreadyReported = reportedRefusals.Count > 0;
            credentialAlreadyReported = credentialReported;
            reportedRefusals.Clear();
            credentialReported = false;
            pendingControls.Clear();
            tools.Clear();
        }

        var succeeded = GetString(result, "subtype") == "success" &&
                        result["is_error"]?.GetValueKind() != JsonValueKind.True;
        var errors = (result["errors"] as JsonArray ?? []).Select(error => error?.ToString())
            .Where(error => !string.IsNullOrWhiteSpace(error)).ToArray();
        // #403 (AD-133): the failed result is one refusal, reported once with every error field it carries (result and errors),
        // before the outcome is chosen: a generic result with the 429 only in errors, or an interrupt already requested, still
        // closes the account, and before the bounded channel, whose consumer may be late. A limit already reported in this turn
        // by an explicit signal is the same refusal and is not reported again.
        // #511 (AD-168): the credential refusal and the limit are two signals, classified and deduplicated on their own, field by
        // field. A credential refusal in the result or in errors is reported once, even with a generic result and after a limit.
        // The limit's refusal carries every field except those that are only a credential refusal: a field with both (a 401 and
        // a 429 in the same text) goes on as the limit too, so neither hides the other. The credential already reported in the
        // turn does not suppress the limit, nor the limit the credential.
        var fields = new[] { GetString(result, "result") }.Concat(errors).Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!).ToArray();
        if (!succeeded && !credentialAlreadyReported && fields.FirstOrDefault(ErroDeCredencialDoProvedor.Parece) is { } credential)
            AgentProviderRefusal.Report(providerError, CredentialOnly(credential, "result"));
        if (!succeeded && !alreadyReported)
            AgentProviderRefusal.Report(providerError, string.Join("; ", fields
                .Where(text => ErroDeLimiteDoProvedor.Parece(text) || !ErroDeCredencialDoProvedor.Parece(text))
                .Select(text => ErroDeCredencialDoProvedor.Parece(text) ? LimitOnly(text, "result") : text)));
        if (succeeded)
        {
            await EmitAsync(new TurnCompletedEvent(AgentTurnOutcome.Completed, Usage: Usage(result["usage"] as JsonObject)));
        }
        else if (interrupted)
        {
            await EmitAsync(new TurnCompletedEvent(AgentTurnOutcome.Interrupted));
        }
        else
        {
            var error = GetString(result, "result") is { Length: > 0 } text
                ? text
                : string.Join("; ", errors) is { Length: > 0 } joined ? joined : GetString(result, "subtype");
            await EmitAsync(new TurnCompletedEvent(AgentTurnOutcome.Failed, error));
        }
    }

    private async Task<JsonObject> SendControlAsync(JsonObject request, CancellationToken cancellationToken)
    {
        var agent = RequireOpen();
        var requestId = NextControlId();
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (ended)
            {
                throw new AgentProtocolException("A sessão do Claude já foi encerrada.");
            }

            awaitingResponses[requestId] = waiter;
        }

        await WriteAsync(agent, new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = requestId,
            ["request"] = request
        }, cancellationToken);
        return await waiter.Task.WaitAsync(cancellationToken);
    }

    private static Task WriteAsync(InteractiveAgentProcess agent, JsonObject message,
        CancellationToken cancellationToken) =>
        agent.WriteLineAsync(message.ToJsonString(), cancellationToken);

    private ValueTask EmitAsync(AgentEvent agentEvent) => events.Writer.WriteAsync(agentEvent, lifetime.Token);

    private InteractiveAgentProcess RequireOpen()
    {
        lock (gate)
        {
            if (process is null)
            {
                throw new InvalidOperationException("A sessão do Claude ainda não foi iniciada.");
            }

            if (closing || ended)
            {
                throw new InvalidOperationException("A sessão do Claude está encerrada.");
            }

            return process;
        }
    }

    private string NextControlId() => $"dante-{Interlocked.Increment(ref nextControlId)}";

    // Ends the event stream once; requests still waiting for Claude fail with the same error.
    private void End(Exception? error)
    {
        TaskCompletionSource<JsonObject>[] waiters;
        lock (gate)
        {
            if (ended)
            {
                return;
            }

            ended = true;
            waiters = [.. awaitingResponses.Values];
            if (operation is not null) waiters = [.. waiters, operation.Result];
            awaitingResponses.Clear();
            pendingControls.Clear();
        }

        foreach (var waiter in waiters)
        {
            waiter.TrySetException(error ?? new AgentProtocolException("A sessão do Claude foi encerrada."));
        }

        events.Writer.TryComplete(error);
    }

    private static AgentToolKind ToolKind(string toolName) => toolName switch
    {
        "Bash" => AgentToolKind.Command,
        "Write" or "Edit" or "MultiEdit" or "NotebookEdit" => AgentToolKind.FileChange,
        _ => AgentToolKind.Tool
    };

    private static string Describe(string toolName, JsonObject input) => toolName switch
    {
        "Bash" => GetString(input, "command") ?? toolName,
        // An MCP tool is approved by what it will do: its arguments, shortened.
        _ when toolName.StartsWith("mcp__", StringComparison.Ordinal) => $"{toolName} {Shorten(input.ToJsonString())}",
        _ when FilePath(input) is { } path => $"{toolName} {path}",
        _ when GetString(input, "url") is { } url => $"{toolName} {url}",
        _ => toolName
    };

    private static string Shorten(string text) => text.Length <= 800 ? text : text[..800] + "…";

    private static string? FilePath(JsonObject input) =>
        GetString(input, "file_path") ?? GetString(input, "notebook_path");

    private static string? ContentText(JsonNode? content) => content switch
    {
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        JsonArray blocks => string.Join("\n", blocks.OfType<JsonObject>().Select(block => GetString(block, "text"))
            .Where(text => text is not null)),
        _ => null
    };

    private static string? GetString(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : null;

    // Questions is null for approvals; Suggestions are the permission updates Claude offered for the session.
    private sealed record PendingControl(JsonObject Input, JsonArray? Suggestions, IReadOnlyList<AgentQuestion>? Questions);

    private sealed record ToolUse(AgentToolKind Kind, string? Path);

    // result.usage of the stream-json (#148): input counts fresh, cache-written and cache-read input tokens.
    private static AgentTokenUsage? Usage(JsonObject? usage)
    {
        if (usage is null) return null;
        long? Count(string name) => usage[name] is JsonValue value && value.TryGetValue<long>(out var count) && count >= 0
            ? count : null;
        var input = Count("input_tokens");
        var cached = Count("cache_read_input_tokens");
        var written = Count("cache_creation_input_tokens");
        var output = Count("output_tokens");
        return input is null && output is null ? null :
            new AgentTokenUsage(input is null ? null : input + (cached ?? 0) + (written ?? 0), output, cached);
    }

    private static int? TokenCount(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var count) && count >= 0 ? count : null;

    private sealed class ContextOperation
    {
        public TaskCompletionSource<JsonObject> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ResetSeen { get; set; }
        public string? SessionId { get; set; }
        public bool Compacted { get; set; }
        public int? PreTokens { get; set; }
        public int? PostTokens { get; set; }
        public bool CompactFailed { get; set; }
        public string? CompactError { get; set; }
    }
}
