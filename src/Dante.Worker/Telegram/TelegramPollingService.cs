using Dante.Worker.Brain;
using Dante.Application.Agentes;
using Dante.Application.Anexos;
using Dante.Application.Uso;
using Dante.Application.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Contextos;
using Dante.Worker.Artifacts;
using Dante.Worker.Attachments;
using Dante.Worker.Jobs;
using Dante.Worker.Sessions;
using System.Text;
using System.Net;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Worker.Telegram;

public sealed partial class TelegramPollingService(
    ITelegramBotApi botApi,
    IOptions<TelegramOptions> options,
    TelegramUserAuthorizer authorizer,
    ICodexRunner codexRunner,
    IClaudeRunner claudeRunner,
    JobRegistry jobs,
    ILogger<TelegramPollingService> logger,
    RepositoryRegistry? repositories = null,
    GeneralWorkspace? generalWorkspace = null,
    AssistantSettingsStore? settings = null,
    SessionRegistry? sessions = null,
    TelegramDeliveryService? delivery = null,
    IAgentModelCatalog? models = null,
    AttachmentStore? attachments = null,
    PendingAttachments? pendingAttachments = null,
    ArtifactStore? artifacts = null,
    MediaPreparer? media = null,
    TelegramShowcase? showcase = null,
    IUsageQuotaReader? usage = null,
    TelegramBrain? brain = null,
    IContinuidadeDoBrain? continuidade = null,
    TelegramPlanilhas? planilhas = null,
    ILeitorDeCheckouts? checkouts = null,
    ExecutorDeJobsDaFila? filaDeJobs = null, TelegramAgentes? agentes = null,
    ExecutorDeTarefasDaFila? filaDeTarefas = null, TelegramExecucoes? execucoes = null,
    TelegramGrupos? grupos = null, ExecutorDeRoteirosDaFila? filaDeRoteiros = null,
    ExecutorDeCoordenacoesDaFila? filaDeCoordenacoes = null, TelegramAprovacoesDeAcao? acoes = null,
    TelegramCi? ci = null,
    Dante.Application.Agentes.ConfinamentoDeEscrita? confinamento = null,
    TelegramGitHub? github = null,
    TelegramArtefatos? artefatosVersionados = null) : BackgroundService
{
    // Capacidade de escrita do host (AD-79) para montar a tarefa de escrita; sem composição, a padrão.
    private readonly Dante.Application.Agentes.ConfinamentoDeEscrita confinamentoDeEscrita =
        confinamento ?? Dante.Application.Agentes.ConfinamentoDeEscrita.Padrao;
    private const int MaxMessageLength = 4000;
    private static readonly TimeSpan PollRetryDelay = TimeSpan.FromSeconds(3);
    private const string EffortOption = "effort=";
    private const string ModelOption = "model=";
    private readonly object runningGate = new();
    private readonly HashSet<Task> runningJobs = [];
    // Default modes when no settings store is composed; otherwise they persist in settings.json (#76).
    private readonly Dictionary<long, AgentPermissionProfile> selectedProfiles = [];
    private readonly AgentContextResolver resolver =
        new(generalWorkspace ?? new GeneralWorkspace(), repositories, settings);
    private readonly TelegramDeliveryService delivery = delivery ??
        new TelegramDeliveryService(botApi, NullLogger<TelegramDeliveryService>.Instance);
    // Media intake (#94) exists only when an attachment store is composed.
    private readonly PendingAttachments? pending = attachments is null ? null :
        pendingAttachments ?? new PendingAttachments(attachments);
    private TelegramMediaReceiver? mediaReceiver;
    // Updates are handled one at a time; an album that completes later joins the same line (#95).
    private readonly SemaphoreSlim updateGate = new(1, 1);
    // Brain context in the natural conversation (#145): the composed TelegramBrain unless a test supplies another.
    private readonly IContinuidadeDoBrain? continuidade = continuidade ?? brain;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Task[] pending;
        lock (runningGate)
        {
            pending = runningJobs.ToArray();
        }

        await Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.BotToken))
        {
            logger.LogWarning("Telegram__BotToken não configurado; polling desativado.");
            return;
        }

        SweepAttachments();
        long offset = 0;
        var consecutiveFailures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var updates = await botApi.GetUpdatesAsync(offset, stoppingToken);
                if (consecutiveFailures > 0)
                {
                    logger.LogInformation("Polling do Telegram restabelecido após {ConsecutiveFailures} falha(s) seguida(s).",
                        consecutiveFailures);
                    consecutiveFailures = 0;
                }
                foreach (var update in updates)
                {
                    // Advance before dispatch so a failed command is not executed again on the next poll.
                    offset = Math.Max(offset, update.UpdateId + 1);
                    if (update.CallbackQuery is { } callback)
                    {
                        await HandleCallbackAsync(callback, stoppingToken);
                    }
                    // Authorization comes before anything else, including any download of a sent file.
                    else if (update.Message is { } message && (message.Text is not null || message.HasMedia)
                        && authorizer.IsAuthorized(message.From))
                    {
                        await ExclusiveAsync(() => HandleMessageAsync(message, stoppingToken), stoppingToken);
                    }
                }
                await NotifyExpiredAttachmentsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Exception messages from HTTP clients can contain the token-bearing request URL: types and codes only.
                consecutiveFailures++;
                logger.LogWarning(
                    "Falha no polling do Telegram ({ErrorType}); tentando novamente em {RetryDelaySeconds}s. Interna: {InnerErrorType}; {Detail}; cancelamento: {CancellationOrigin}; falhas seguidas: {ConsecutiveFailures}.",
                    exception.GetType().Name, PollRetryDelay.TotalSeconds,
                    DiagnosticoHttpDoTelegram.TipoInterno(exception) ?? "-", DiagnosticoHttpDoTelegram.Detalhe(exception),
                    DiagnosticoHttpDoTelegram.OrigemDoCancelamento(exception, stoppingToken), consecutiveFailures);

                try
                {
                    await Task.Delay(PollRetryDelay, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleCallbackAsync(TelegramCallbackQuery callback, CancellationToken cancellationToken)
    {
        var reply = "Solicitação indisponível ou já respondida.";
        try
        {
            if (authorizer.IsAuthorized(callback.From) && sessions is not null &&
                callback.Message is { } message &&
                TelegramApprovalCallback.TryParse(callback.Data, out var action))
            {
                var pending = sessions.GetPendingRequest(callback.From.Id, action.RequestId);
                if (pending is { IsApproval: true } &&
                    delivery.OwnsApprovalMessage(action.RequestId, callback.From.Id, message.Chat.Id, message.MessageId))
                {
                    var result = await sessions.RespondAsync(callback.From.Id, action.SessionId, action.TurnId,
                        action.RequestId, new AgentApprovalResponse(action.Decision), cancellationToken);
                    if (result.Accepted) reply = TelegramApprovalCallback.DecisionText(action.Decision);
                }
            }
            else if (authorizer.IsAuthorized(callback.From) && sessions is not null && callback.Message is not null &&
                     TelegramInputCallback.TryParse(callback.Data, out var input))
                reply = await HandleInputCallbackAsync(callback, input, cancellationToken);
            // Ação protegida (AD-72, #311): o botão só encaminha; a Application decide se a decisão vale.
            else if (authorizer.IsAuthorized(callback.From) && acoes is not null && callback.Message is { } decidida &&
                     TelegramAcaoCallback.TryParse(callback.Data, out var acao))
            {
                reply = await acoes.DecidirAsync(callback.From.Id, acao, cancellationToken);
                try
                {
                    await botApi.EditApprovalAsync(decidida.Chat.Id, decidida.MessageId,
                        (decidida.Text is { Length: > 0 } texto ? texto + "\n\n" : "") + reply, cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogDebug("Falha ao atualizar a mensagem da ação ({ErrorType}).", exception.GetType().Name);
                }
            }
        }
        finally
        {
            try { await botApi.AnswerCallbackAsync(callback.Id, reply, cancellationToken); }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug("Falha ao confirmar callback ({ErrorType}).", exception.GetType().Name);
            }
        }
    }

    private async Task HandleMessageAsync(TelegramMessage message, CancellationToken cancellationToken)
    {
        // An album still open completes before anything its sender sent after it, so requests keep their order (#95).
        if (mediaReceiver is not null) await mediaReceiver.CompleteAlbumsAsync(message.From!.Id, message.MediaGroupId);
        if (message.ReplyToMessage is not null)
        {
            await HandleInputReplyAsync(message, cancellationToken);
            return;
        }
        if (message.Text is null)
        {
            if (pending is null)
            {
                await SendReplyAsync(message.Chat.Id, "Recebimento de mídias indisponível.", cancellationToken);
                return;
            }
            mediaReceiver ??= new TelegramMediaReceiver(botApi, attachments!, pending, logger, AttachmentContext,
                ExclusiveAsync, mediaUnavailable: media is null ? null : media.Unavailable);
            await mediaReceiver.ReceiveAsync(message, (reply, token) => SendReplyAsync(message.Chat.Id, reply, token),
                (caption, token) => HandleCaptionAsync(message, caption, token), cancellationToken);
            return;
        }

        await HandleTextAsync(message, message.Text.Trim(), cancellationToken);
    }

    private async Task ExclusiveAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await updateGate.WaitAsync(cancellationToken);
        try { await action(); }
        finally { updateGate.Release(); }
    }

    // A caption is the request of its images (AD-29): a conversation message, a /claude or /codex one-shot, or a
    // /vitrine (#98). Any other command is refused and the images stay pending for the next text.
    private async Task HandleCaptionAsync(TelegramMessage message, string caption, CancellationToken cancellationToken)
    {
        var separator = caption.IndexOfAny([' ', '\t', '\r', '\n']);
        var command = separator < 0 ? caption : caption[..separator];
        if (caption.StartsWith('/') && !command.Equals("/claude", StringComparison.OrdinalIgnoreCase) &&
            !command.Equals("/codex", StringComparison.OrdinalIgnoreCase) &&
            !command.Equals("/vitrine", StringComparison.OrdinalIgnoreCase))
        {
            var images = pending?.Get(message.From!.Id)?.Items.All(item => item.Kind == AttachmentKind.Image) != false;
            await SendReplyAsync(message.Chat.Id, $"Comando desconhecido na legenda: {command}. " +
                $"{(images ? "As imagens continuam" : "Os arquivos continuam")} pendentes; envie o pedido em texto. " +
                "Use /help para ver os comandos.", cancellationToken);
            return;
        }
        await HandleTextAsync(message, caption, cancellationToken);
    }

    private async Task HandleTextAsync(TelegramMessage message, string text, CancellationToken cancellationToken)
    {
        // CI of a PR (#238, AD-77): /ci and the closed natural question come before the Brain and the conversation, so a
        // pending Brain capture never swallows them; anything else falls through unchanged.
        if (ci is not null && TelegramCi.Interpretar(text) is { } pedidoDeCi)
        {
            await SendLongMessageAsync(message.Chat.Id, await ci.AtenderAsync(message.From!.Id,
                RepositorioDaSessaoAtiva(message.From.Id), pedidoDeCi, cancellationToken), cancellationToken);
            return;
        }
        if (ci is null && (text.Equals("/ci", StringComparison.OrdinalIgnoreCase) ||
                           text.StartsWith("/ci ", StringComparison.OrdinalIgnoreCase)))
        {
            await SendReplyAsync(message.Chat.Id, TelegramCi.Indisponivel, cancellationToken);
            return;
        }
        var brainScope = continuidade?.EscopoSelecionado(message);
        if (brain is not null && await brain.AtenderAsync(message, text, sessions?.GetActive(message.From!.Id)?.Id,
                cancellationToken) is { } respostaBrain)
        {
            await SendLongMessageAsync(message.Chat.Id, respostaBrain + BrainScopeNotice(message, brainScope),
                cancellationToken);
            return;
        }
        if (string.Equals(text, "/ping", StringComparison.OrdinalIgnoreCase))
        {
            await SendReplyAsync(message.Chat.Id, "pong", cancellationToken);
            return;
        }

        var separator = text.IndexOfAny([' ', '\t', '\r', '\n']);
        var command = separator < 0 ? text : text[..separator];
        var prompt = separator < 0 ? string.Empty : text[(separator + 1)..].Trim();
        if (string.Equals(command, "/help", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var part in TelegramCommandHelp.Messages(prompt))
                await SendLongMessageAsync(message.Chat.Id, part, cancellationToken);
            return;
        }

        if (string.Equals(command, "/uso", StringComparison.OrdinalIgnoreCase))
        {
            await SendReplyAsync(message.Chat.Id, await HandleUsageCommandAsync(prompt, cancellationToken), cancellationToken);
            return;
        }

        if (string.Equals(command, "/google", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "/planilhas", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "/planilha", StringComparison.OrdinalIgnoreCase))
        {
            await HandleSpreadsheetCommandAsync(message.Chat.Id, command.ToLowerInvariant(), prompt, cancellationToken);
            return;
        }

        if (string.Equals(command, "/repos", StringComparison.OrdinalIgnoreCase))
        {
            var registered = repositories?.List() ?? [];
            await SendLongMessageAsync(message.Chat.Id,
                registered.Count == 0 ? "Nenhum repositório cadastrado." :
                    string.Join('\n', registered.Select(FormatRepository)), cancellationToken);
            return;
        }

        if (string.Equals(command, "/repo", StringComparison.OrdinalIgnoreCase))
        {
            await HandleRepositoryCommandAsync(message.Chat.Id, message.From!.Id, prompt, cancellationToken);
            return;
        }

        if (string.Equals(command, "/agent", StringComparison.OrdinalIgnoreCase))
        {
            await SendReplyAsync(message.Chat.Id, HandleAgentCommand(message.From!.Id, prompt), cancellationToken);
            await DiscardStalePendingAsync(message, cancellationToken);
            return;
        }

        // Registered agents (AD-68): catalog commands and the read-only /tarefa.
        if (string.Equals(command, "/agentes", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "/agente", StringComparison.OrdinalIgnoreCase))
        {
            await SendLongMessageAsync(message.Chat.Id, await HandleAgentesCommandAsync(message.From!.Id,
                command.Equals("/agentes", StringComparison.OrdinalIgnoreCase), prompt, cancellationToken), cancellationToken);
            return;
        }

        // Groups of registered agents (AD-69, #308): versioned catalog and human activation.
        if (string.Equals(command, "/grupos", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "/grupo", StringComparison.OrdinalIgnoreCase))
        {
            // /grupo <nome> @alias <tarefa>: execução do roteiro do grupo (#308).
            if (command.Equals("/grupo", StringComparison.OrdinalIgnoreCase) &&
                TelegramGrupos.PedidoDeExecucao(prompt, out var nomeDoGrupo, out var pedidoDoGrupo))
            {
                await HandleRoteiroAsync(message, nomeDoGrupo, pedidoDoGrupo, cancellationToken);
                return;
            }
            await SendLongMessageAsync(message.Chat.Id, await HandleGruposCommandAsync(message.From!.Id,
                command.Equals("/grupos", StringComparison.OrdinalIgnoreCase), prompt, cancellationToken), cancellationToken);
            return;
        }

        if (string.Equals(command, "/tarefa", StringComparison.OrdinalIgnoreCase))
        {
            await HandleTarefaCommandAsync(message, prompt, cancellationToken);
            return;
        }

        // Execution tracking (#305): the adapter only parses, calls the application use cases and formats.
        if (string.Equals(command, "/execucoes", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "/execucao", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "/aguardando", StringComparison.OrdinalIgnoreCase))
        {
            var userId = message.From!.Id;
            var reply = execucoes is null ? TelegramExecucoes.Desabilitado : command.ToLowerInvariant() switch
            {
                "/execucoes" => await execucoes.ListarAsync(userId, prompt, cancellationToken),
                "/execucao" => await execucoes.DetalharAsync(userId, prompt, cancellationToken),
                _ => await execucoes.AguardandoAsync(userId, prompt, cancellationToken)
            };
            await SendLongMessageAsync(message.Chat.Id, reply, cancellationToken);
            return;
        }

        // Versioned artifacts (#425, AD-109): the adapter parses and formats; a verified artifact goes as a document. Lists,
        // comparisons and files are the owner's: they are answered only in the owner's private chat (in Telegram, the chat
        // whose id is the sender's). In a group nothing is read and nothing is sent, not even to the private chat.
        if (string.Equals(command, "/artefatos", StringComparison.OrdinalIgnoreCase))
        {
            var owner = message.From!.Id;
            if (message.Chat.Id != owner)
            {
                await SendReplyAsync(message.Chat.Id, TelegramArtefatos.SoNoPrivado, cancellationToken);
                return;
            }
            var reply = artefatosVersionados is null ? new RespostaDeArtefatos(TelegramArtefatos.Desabilitado)
                : await artefatosVersionados.AtenderAsync(owner, prompt, cancellationToken);
            if (reply.Arquivo is { } arquivo)
            {
                var (_, error) = delivery.SendContent(owner, owner, arquivo.Artefato.Nome, arquivo.Conteudo);
                await SendLongMessageAsync(owner, error is null ? reply.Texto! : $"Artefato não enviado: {error}.",
                    cancellationToken);
            }
            else await SendLongMessageAsync(owner, reply.Texto!, cancellationToken);
            return;
        }

        // Protected actions (AD-72, #311): listing and decision only forward to the application use case.
        if (string.Equals(command, "/acoes", StringComparison.OrdinalIgnoreCase))
        {
            var reply = acoes is null ? TelegramAprovacoesDeAcao.Desabilitado
                : await acoes.AtenderAsync(message.Chat.Id, message.From!.Id, prompt, cancellationToken);
            if (reply is not null) await SendLongMessageAsync(message.Chat.Id, reply, cancellationToken);
            return;
        }

        // GitHub mutations (#352, AD-82): /github only asks for a protected action; approval and execution stay in /acoes.
        if (string.Equals(command, "/github", StringComparison.OrdinalIgnoreCase))
        {
            var reply = github is null ? TelegramGitHub.Desabilitado
                : await github.AtenderAsync(message.From!.Id, prompt, cancellationToken);
            await SendLongMessageAsync(message.Chat.Id, reply, cancellationToken);
            return;
        }

        if (string.Equals(command, "/use", StringComparison.OrdinalIgnoreCase))
        {
            await SendReplyAsync(message.Chat.Id, HandleUseCommand(message.From!.Id, prompt),
                cancellationToken);
            await DiscardStalePendingAsync(message, cancellationToken);
            return;
        }

        if (string.Equals(command, "/status", StringComparison.OrdinalIgnoreCase))
        {
            // Only the requesting user's jobs (#305), like the sessions below.
            var visible = jobs.GetVisible(message.From!.Id);
            var response = visible.Count == 0
                ? "Nenhum job registrado."
                : string.Join('\n', visible.Select(FormatJob));
            if (execucoes is not null &&
                await execucoes.ResumoParaStatusAsync(message.From.Id, cancellationToken) is { } execucoesAtivas)
                response += "\n\n" + execucoesAtivas;
            // Sessions are listed apart from jobs (AD-16), and only the requesting user's own.
            var ownSessions = sessions?.List(message.From!.Id) ?? [];
            if (ownSessions.Count > 0)
            {
                response += "\n\nSessões:\n" + string.Join('\n', ownSessions.Select(session =>
                    FormatSession(session) + (session.Error is null || delivery.HidesOutput(session.Id)
                        ? string.Empty : $" | erro: {session.Error}")));
                // Live multi-repository sessions show where each checkout stands (AD-58).
                foreach (var session in ownSessions.Where(session => session.State is not (AgentSessionState.Failed or
                             AgentSessionState.Closing or AgentSessionState.Closed)))
                    if (await CheckoutReportAsync(session.Context, cancellationToken) is { Length: > 0 } report)
                        response += $"\n\n{session.Id}:{report}";
            }
            if (continuidade?.DescreverStatus(message, sessions?.GetActive(message.From!.Id)?.Id) is { } brainStatus)
                response += "\n\n" + brainStatus;
            if (pending?.Get(message.From!.Id) is { } batch)
                response += $"\n\nAnexos pendentes: {batch.Items.Count} " +
                    $"{(batch.Items.All(item => item.Kind == AttachmentKind.Image) ? "imagem(ns)" : "arquivo(s)")}, {batch.Bytes / 1024} KB, " +
                    $"expiram às {batch.ExpiresAtUtc:HH:mm:ss} UTC.";
            var deliveries = visible.Select(job => delivery.Get(job.Id, message.From!.Id))
                .Concat(ownSessions.Select(session => delivery.Get(session.Id, message.From!.Id)))
                .Concat(delivery.ListArtifacts(message.From!.Id))
                .Where(snapshot => snapshot is not null).ToArray();
            if (deliveries.Length > 0)
                response += "\n\nEntregas Telegram:\n" + string.Join('\n', deliveries.Select(snapshot =>
                    $"{snapshot!.Id}: {snapshot.State} ({snapshot.DeliveredChunks}/{snapshot.TotalChunks} partes)" +
                    (snapshot.Problem is null ? string.Empty : $" | {snapshot.Problem}")));
            await SendLongMessageAsync(message.Chat.Id, response, cancellationToken);
            return;
        }

        if (string.Equals(command, "/session", StringComparison.OrdinalIgnoreCase))
        {
            await HandleSessionCommandAsync(message, prompt, cancellationToken);
            await DiscardStalePendingAsync(message, cancellationToken);
            return;
        }

        if (string.Equals(command, "/compact", StringComparison.OrdinalIgnoreCase))
        {
            await HandleCompactCommandAsync(message, prompt, cancellationToken);
            return;
        }

        if (string.Equals(command, "/clear", StringComparison.OrdinalIgnoreCase))
        {
            await SendReplyAsync(message.Chat.Id, await HandleClearCommandAsync(message.From!.Id, prompt,
                cancellationToken), cancellationToken);
            return;
        }

        if (string.Equals(command, "/mode", StringComparison.OrdinalIgnoreCase))
        {
            await SendReplyAsync(message.Chat.Id, await HandleModeCommandAsync(message.From!.Id, prompt, cancellationToken), cancellationToken);
            return;
        }

        if (string.Equals(command, "/effort", StringComparison.OrdinalIgnoreCase))
        {
            await SendLongMessageAsync(message.Chat.Id, await HandleEffortCommandAsync(message.From!.Id, prompt,
                cancellationToken), cancellationToken);
            return;
        }

        if (string.Equals(command, "/model", StringComparison.OrdinalIgnoreCase))
        {
            await SendLongMessageAsync(message.Chat.Id, await HandleModelCommandAsync(message.From!.Id, prompt,
                cancellationToken), cancellationToken);
            return;
        }

        if (string.Equals(command, "/permissions", StringComparison.OrdinalIgnoreCase))
        {
            await SendReplyAsync(message.Chat.Id, HandlePermissionsCommand(message.From!.Id, prompt),
                cancellationToken);
            return;
        }

        if (command.Equals("/approve", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("/approve-session", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("/deny", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("/input", StringComparison.OrdinalIgnoreCase))
        {
            await HandleRequestCommandAsync(message, command, prompt, cancellationToken);
            return;
        }

        if (string.Equals(command, "/steer", StringComparison.OrdinalIgnoreCase))
        {
            await SubmitToSessionAsync(message, prompt, MessageDelivery.Steer, cancellationToken);
            return;
        }

        if (string.Equals(command, "/resend", StringComparison.OrdinalIgnoreCase))
        {
            if (prompt.Length == 0)
            {
                await SendReplyAsync(message.Chat.Id, "Uso: /resend <jobId|sessionId[/turnId]|arquivo>", cancellationToken);
                return;
            }
            var recovered = await delivery.RetryAsync(prompt, message.From!.Id, message.Chat.Id, cancellationToken);
            await SendReplyAsync(message.Chat.Id, recovered is null
                ? "Saída recente não encontrada para reenvio."
                : $"Entrega {recovered.Id}: {recovered.State} ({recovered.DeliveredChunks}/{recovered.TotalChunks} partes)" +
                  (recovered.Problem is null ? "." : $": {recovered.Problem}."),
                cancellationToken);
            return;
        }

        if (string.Equals(command, "/vitrine", StringComparison.OrdinalIgnoreCase))
        {
            await HandleShowcaseAsync(message, prompt, cancellationToken);
            return;
        }

        if (string.Equals(command, "/send", StringComparison.OrdinalIgnoreCase))
        {
            await HandleSendCommandAsync(message, prompt, cancellationToken);
            return;
        }

        if (string.Equals(command, "/cancel", StringComparison.OrdinalIgnoreCase))
        {
            await SendReplyAsync(message.Chat.Id, await HandleCancelCommandAsync(message.From!.Id, prompt,
                cancellationToken), cancellationToken);
            return;
        }

        AgentKind? explicitAgent = string.Equals(command, "/codex", StringComparison.OrdinalIgnoreCase)
            ? AgentKind.Codex
            : string.Equals(command, "/claude", StringComparison.OrdinalIgnoreCase) ? AgentKind.Claude : null;
        if (explicitAgent is null)
        {
            if (text.StartsWith('/'))
            {
                // Unknown commands are never forwarded to the default agent as prompts.
                await SendReplyAsync(message.Chat.Id, $"Comando desconhecido: {command}. Use /help para ver os comandos disponíveis.", cancellationToken);
                return;
            }

            if (text.Length == 0) return;
            if (sessions is not null)
            {
                await ConverseAsync(message, text, cancellationToken);
                return;
            }
            // Without a session registry, plain messages fall back to one-shot jobs of the default agent.
            prompt = text;
        }

        var resolution = resolver.Resolve(message.From!.Id, explicitAgent, prompt);
        var agent = resolution.Agent.ToString();
        if (!resolution.Succeeded)
        {
            await SendReplyAsync(message.Chat.Id, resolution.Failure == ContextResolutionFailure.EmptyPrompt
                ? $"Uso: /{agent.ToLowerInvariant()} [@alias] <prompt>" : resolution.Error!, cancellationToken);
            return;
        }

        // One-shot jobs use the user's default model of the agent they name; an unavailable one stops here (#77).
        var modelSelection = await ResolveModelAsync(message.From!.Id, resolution.Agent, null, message.Chat.Id,
            cancellationToken);
        if (modelSelection is null) return;
        var context = resolution.Context!;
        // Durable queue (AD-67): only with Orquestracao:Habilitada; same replies, the job runs when it is claimed.
        if (filaDeJobs is not null)
        {
            await EnqueueJobAsync(message, resolution, context, modelSelection, cancellationToken);
            return;
        }
        var (job, jobToken) = await jobs.CreateAsync(agent, context, message.From.Id, cancellationToken, modelSelection);
        // The pending images go with this one-shot and live in the job's directory until it ends (AD-29).
        var images = Adopt(message.From.Id, AttachmentContext(message.From.Id), job.Id, newScope: true);
        if (images is null)
        {
            jobs.Complete(job.Id, AgentProcessStatus.Failed, errorMessage: ImagesUnavailable);
            await SendReplyAsync(message.Chat.Id, ImagesUnavailable, cancellationToken);
            return;
        }
        try
        {
            await SendReplyAsync(message.Chat.Id,
                $"{agent} iniciado. Job ID: {job.Id} ({context.Descricao}){ModelSuffix(modelSelection)}{ImageSuffix(images)}." +
                OverrideNotice(message.From.Id, resolution), cancellationToken);
        }
        catch
        {
            jobs.Complete(job.Id, AgentProcessStatus.Failed, errorMessage: "Falha ao confirmar o início.");
            ReleaseJobImages(message.From.Id, job.Id, images);
            throw;
        }

        var task = RunJobAsync(job.Id, agent, resolution.Agent == AgentKind.Codex, resolution.Prompt, context,
            resolution.Environment, modelSelection, images, message.From!.Id, message.Chat.Id, jobToken,
            cancellationToken);
        lock (runningGate)
        {
            runningJobs.Add(task);
        }

        _ = task.ContinueWith(completed =>
        {
            lock (runningGate)
            {
                runningJobs.Remove(completed);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task HandleRepositoryCommandAsync(long chatId, long userId, string prompt,
        CancellationToken cancellationToken)
    {
        const string usage = "Uso: /repo add @alias <path> [owner/repo] | show @alias | remove @alias | " +
            "link @alias @vinculado | unlink @alias @vinculado | links @alias";
        var parts = SplitCommandArguments(prompt);
        if (parts is null)
        {
            await SendReplyAsync(chatId, "Aspas não fechadas no comando /repo.", cancellationToken);
            return;
        }
        if (repositories is null || parts.Length < 2)
        {
            await SendReplyAsync(chatId, usage, cancellationToken);
            return;
        }

        if (parts[0].Equals("env", StringComparison.OrdinalIgnoreCase))
        {
            await HandleRepositoryEnvironmentCommandAsync(chatId, parts, cancellationToken);
            return;
        }

        string response;
        try
        {
            if (parts[0].Equals("add", StringComparison.OrdinalIgnoreCase) && parts.Length is 3 or 4)
            {
                response = "Repositório cadastrado: " + FormatRepository(
                    repositories.Add(parts[1], parts[2], parts.Length == 4 ? parts[3] : null));
            }
            else if (parts[0].Equals("show", StringComparison.OrdinalIgnoreCase) && parts.Length == 2)
            {
                var found = repositories.Get(parts[1]);
                response = found is null ? "Repositório não cadastrado." : FormatRepository(found);
            }
            else if (parts[0].Equals("remove", StringComparison.OrdinalIgnoreCase) && parts.Length == 2)
            {
                var alias = RepositoryRegistry.NormalizeAlias(parts[1]);
                var linking = repositories.List().Where(repository => repository.Links?.Contains(alias) == true)
                    .Select(repository => repository.Alias).ToArray();
                var removed = repositories.Remove(parts[1]);
                if (removed) ClearActiveRepository(parts[1]);
                response = (!removed ? "Repositório não cadastrado." : linking.Length == 0 ? "Repositório removido." :
                    $"Repositório removido. Vínculos removidos junto: {string.Join(", ", linking.Select(from => $"{from} → {alias}"))}.") +
                    // A session may still hold it from before an earlier unlink: name it even without links left.
                    (removed && (linking.Length > 0 || LinkedHolders(userId, alias).Length > 0)
                        ? StillLinkedNotice(userId, alias) : string.Empty);
            }
            else if (parts[0].Equals("link", StringComparison.OrdinalIgnoreCase) && parts.Length == 3)
            {
                var (alias, linked) = (RepositoryRegistry.NormalizeAlias(parts[1]), RepositoryRegistry.NormalizeAlias(parts[2]));
                response = (repositories.Link(alias, linked)
                    ? $"Vínculo criado: execuções em {alias} também acessam {linked}."
                    : $"{linked} já está vinculado a {alias}.") + "\nVale para jobs e sessões novos; os que já estão " +
                    "em andamento mantêm o contexto com que começaram.";
            }
            else if (parts[0].Equals("unlink", StringComparison.OrdinalIgnoreCase) && parts.Length == 3)
            {
                var (alias, linked) = (RepositoryRegistry.NormalizeAlias(parts[1]), RepositoryRegistry.NormalizeAlias(parts[2]));
                response = repositories.Unlink(alias, linked)
                    ? $"Vínculo removido: jobs e sessões novos em {alias} não acessam mais {linked}." +
                      StillLinkedNotice(userId, linked, alias)
                    : $"{linked} não está vinculado a {alias}.";
            }
            else if (parts[0].Equals("links", StringComparison.OrdinalIgnoreCase) && parts.Length == 2)
            {
                var found = repositories.Get(parts[1]);
                response = found is null ? "Repositório não cadastrado." : found.Links is not { Count: > 0 } links
                    ? $"{found.Alias} não tem repositórios vinculados."
                    : $"Vinculados a {found.Alias}:\n" + string.Join('\n', links.Select(link =>
                        repositories.Get(link) is { } linked ? $"- {linked.Alias}: {linked.Path}" : $"- {link}: não cadastrado (use /repo unlink)"));
            }
            else response = usage;
        }
        catch (ArgumentException exception)
        {
            response = exception.Message;
        }
        catch (IOException)
        {
            response = "Não foi possível salvar o catálogo de repositórios.";
        }

        await SendReplyAsync(chatId, response, cancellationToken);
    }

    private async Task HandleSessionCommandAsync(TelegramMessage message, string prompt,
        CancellationToken cancellationToken)
    {
        const string usage = "Uso: /session start [claude|codex|<handle>] [@alias] [manual|auto|plan] [model=<modelo>] [effort=<nível>] | list | select <id|none> | stop [id] | close [id]";
        if (sessions is null)
        {
            await SendReplyAsync(message.Chat.Id, "Sessões indisponíveis.", cancellationToken);
            return;
        }
        var parts = prompt.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var userId = message.From!.Id;
        if (parts.Length == 0 || parts[0].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            var own = sessions.List(userId);
            await SendLongMessageAsync(message.Chat.Id, own.Count == 0 ? "Nenhuma sessão registrada." :
                string.Join('\n', own.Select(FormatSession)), cancellationToken);
            return;
        }

        if (parts[0].Equals("start", StringComparison.OrdinalIgnoreCase))
        {
            AgentKind? requestedAgent = null;
            var profile = DefaultMode(userId);
            string? alias = null;
            string? model = null;
            string? effort = null;
            string? registeredHandle = null;
            var profileSpecified = false;
            for (var index = 1; index < parts.Length; index++)
            {
                if (parts[index].Equals("claude", StringComparison.OrdinalIgnoreCase)) requestedAgent = AgentKind.Claude;
                else if (parts[index].Equals("codex", StringComparison.OrdinalIgnoreCase)) requestedAgent = AgentKind.Codex;
                else if (parts[index].StartsWith('@') && alias is null) alias = parts[index];
                else if (parts[index].StartsWith(ModelOption, StringComparison.OrdinalIgnoreCase) && model is null &&
                         parts[index].Length > ModelOption.Length) model = parts[index][ModelOption.Length..];
                else if (parts[index].StartsWith(EffortOption, StringComparison.OrdinalIgnoreCase) && effort is null &&
                         parts[index].Length > EffortOption.Length) effort = parts[index][EffortOption.Length..];
                else if (AgentSessionModes.TryParse(parts[index], out var requested) && !profileSpecified)
                {
                    profile = requested;
                    profileSpecified = true;
                }
                // A registered agent's handle (AD-68): never starts with @ (repository) nor matches the words above.
                else if (agentes is not null && registeredHandle is null && Agente.HandleValido(parts[index].ToLowerInvariant()))
                    registeredHandle = parts[index].ToLowerInvariant();
                else
                {
                    await SendReplyAsync(message.Chat.Id, usage, cancellationToken);
                    return;
                }
            }
            if (registeredHandle is not null)
            {
                await StartRegisteredSessionAsync(message, registeredHandle, requestedAgent is not null, alias,
                    profileSpecified ? profile : null, model, effort, cancellationToken);
                return;
            }
            var resolved = resolver.ResolveContext(userId, requestedAgent, alias);
            if (!resolved.Succeeded)
            {
                await SendReplyAsync(message.Chat.Id, resolved.Error!, cancellationToken);
                return;
            }
            var (agent, context, environment) = (resolved.Agent, resolved.Context!, resolved.Environment);
            // A model given here is for this session only and, like the default, is checked before any process starts.
            var modelSelection = await ResolveModelAsync(userId, agent, model, message.Chat.Id, cancellationToken, effort);
            if (modelSelection is null) return;
            var started = await sessions.StartAsync(new SessionStartRequest(userId, agent, context,
                environment?.Values, profile, modelSelection, message.ParaFerramentas()), cancellationToken);
            if (started.Accepted)
            {
                delivery.RegisterSession(started.Session!.Id, userId, message.Chat.Id,
                    environment?.HasSecrets == true);
                SyncActiveSession(userId);
                await SendReplyAsync(message.Chat.Id,
                    $"Sessão {started.Session.Id} iniciada com {agent} ({context.Descricao}), modo {AgentSessionModes.Label(profile)}{ModelSuffix(modelSelection)}. Envie uma mensagem para iniciar o turno.",
                    cancellationToken);
            }
            // Without a session the request was refused before any process started (e.g. unsupported mode).
            else await SendReplyAsync(message.Chat.Id,
                environment?.HasSecrets == true && started.Session is not null ? "Falha ao iniciar sessão." :
                    started.Error ?? "Falha ao iniciar sessão.", cancellationToken);
            return;
        }

        if (parts[0].Equals("select", StringComparison.OrdinalIgnoreCase) && parts.Length == 2)
        {
            var selected = sessions.Select(userId, parts[1].Equals("none", StringComparison.OrdinalIgnoreCase)
                ? null : parts[1]);
            SyncActiveSession(userId);
            await SendReplyAsync(message.Chat.Id, selected.Accepted
                ? selected.Session is null ? "Nenhuma sessão ativa." : $"Sessão ativa: {selected.Session.Id}."
                : selected.Error!, cancellationToken);
            return;
        }

        if (parts[0].Equals("stop", StringComparison.OrdinalIgnoreCase) && parts.Length <= 2)
        {
            var stopped = await sessions.InterruptAsync(userId, parts.ElementAtOrDefault(1), cancellationToken);
            await SendReplyAsync(message.Chat.Id, !stopped.Accepted ? stopped.Error!
                : stopped.Session!.Compacting
                    ? $"Cancelamento da compactação solicitado para {stopped.Session.Id}; aviso quando terminar."
                    : $"Interrupção solicitada para {stopped.Session.Id}" + (stopped.DiscardedMessages == 0 ? "."
                        : $"; {stopped.DiscardedMessages} mensagem(ns) removida(s) da fila."), cancellationToken);
            return;
        }

        if (parts[0].Equals("close", StringComparison.OrdinalIgnoreCase) && parts.Length <= 2)
        {
            var closed = await sessions.CloseAsync(userId, parts.ElementAtOrDefault(1), cancellationToken);
            SyncActiveSession(userId);
            await SendReplyAsync(message.Chat.Id, closed.Accepted
                ? $"Sessão {closed.Session!.Id} encerrada." : closed.Error!, cancellationToken);
            return;
        }

        await SendReplyAsync(message.Chat.Id, usage, cancellationToken);
    }

    // The persisted default applies to new sessions only. Explicit session mode changes are separate (#108, AD-24).
    private async Task<string> HandleModeCommandAsync(long userId, string prompt, CancellationToken cancellationToken)
    {
        const string usage = "Uso: /mode | /mode manual|auto|plan | /mode session manual|auto|plan";
        var parts = prompt.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0].Equals("set", StringComparison.OrdinalIgnoreCase)) parts = [parts[1]];
        if (parts.Length == 2 && parts[0].Equals("session", StringComparison.OrdinalIgnoreCase))
        {
            if (!AgentSessionModes.TryParse(parts[1], out var requested)) return usage;
            if (sessions is null) return "Sessões interativas indisponíveis.";
            var previous = sessions.GetActive(userId);
            var result = await sessions.ChangeModeAsync(userId, null, requested, cancellationToken);
            if (!result.Accepted) return result.Error!;
            var updated = result.Session!;
            var change = updated.PendingProfile is { } pending
                ? $"Troca de modo da sessão {updated.Id} agendada: {AgentSessionModes.Name(updated.Profile)} → {AgentSessionModes.Name(pending)}. " +
                  "Será aplicada e confirmada pelo Codex no próximo turno; o modo atual ainda não mudou."
                : previous!.PendingProfile is not null && previous.Profile == updated.Profile
                    ? $"Troca pendente da sessão {updated.Id} cancelada; modo efetivo mantido: {AgentSessionModes.Name(updated.Profile)}."
                    : $"Modo da sessão {updated.Id}: {AgentSessionModes.Name(previous.Profile)} → {AgentSessionModes.Name(updated.Profile)} (confirmado pelo agente).";
            return change + $" Padrão para novas sessões mantido: {AgentSessionModes.Name(DefaultMode(userId))}.";
        }
        if (parts.Length == 0)
        {
            var lines = new List<string>
            {
                $"Modo padrão para novas sessões: {AgentSessionModes.Label(DefaultMode(userId))}.",
                "Modos:"
            };
            lines.AddRange(AgentSessionModes.All.Select(mode =>
                $"- {AgentSessionModes.Label(mode)}: {AgentSessionModes.Description(mode)}"));
            lines.Add("Suporte: " + string.Join(" | ", new[] { AgentKind.Claude, AgentKind.Codex }.Select(agent =>
                $"{agent} {string.Join(", ", AgentDriverCapabilities.For(agent).Modes.Select(AgentSessionModes.Name))}")));
            if (sessions?.GetActive(userId) is { State: not (AgentSessionState.Failed or AgentSessionState.Closing or
                    AgentSessionState.Closed) } active)
                lines.Add($"Sessão ativa {active.Id}: modo {AgentSessionModes.Name(active.Profile)}.{(active.PendingProfile is { } pending ? $" Troca para {AgentSessionModes.Name(pending)} pendente para o próximo turno." : "")}");
            lines.Add("Use /mode <modo> para novas sessões, /mode session <modo> para a sessão ativa ou /session start [claude|codex] [@alias] <modo>. " +
                "Acesso irrestrito (full) não é oferecido.");
            return string.Join('\n', lines);
        }
        if (parts.Length != 1) return usage;
        if (!AgentSessionModes.TryParse(parts[0], out var selected))
            return $"Modo indisponível: {parts[0]}. Use /mode manual|auto|plan. Acesso irrestrito (full) não é oferecido.";
        if (!TrySetDefaultMode(userId, selected)) return "Não foi possível salvar as configurações do assistente.";
        return $"Modo padrão para novas sessões: {AgentSessionModes.Label(selected)}. Sessões existentes mantêm o modo atual. Use /mode session <modo> para trocar na sessão ativa." +
            (sessions?.GetActive(userId) is { } kept && kept.Profile != selected
                ? $"\nA sessão ativa {kept.Id} ({kept.Agent}, {kept.Context.Label}) continua no modo {AgentSessionModes.Name(kept.Profile)}; " +
                  $"use /mode session {AgentSessionModes.Name(selected)} para solicitar a troca."
                : string.Empty);
    }

    // Low-level alias of /mode kept from #67.
    private string HandlePermissionsCommand(long userId, string prompt)
    {
        if (prompt.Length == 0)
        {
            var profile = DefaultMode(userId);
            return $"Perfil para novas sessões: {AgentSessionModes.Name(profile)}. Opções: manual (recomendado), auto, plan. Use /permissions <perfil> ou /mode.";
        }
        if (!AgentSessionModes.TryParse(prompt, out var selected))
            return "Perfil indisponível. Use /permissions manual|auto|plan. Acesso full não é oferecido.";
        if (!TrySetDefaultMode(userId, selected)) return "Não foi possível salvar as configurações do assistente.";
        return $"Perfil para novas sessões: {AgentSessionModes.Name(selected)}. Sessões existentes mantêm o perfil original.";
    }

    private AgentPermissionProfile DefaultMode(long userId) =>
        settings?.GetSessionMode(userId) ?? selectedProfiles.GetValueOrDefault(userId, AgentPermissionProfile.Manual);

    private bool TrySetDefaultMode(long userId, AgentPermissionProfile mode)
    {
        if (settings is null)
        {
            selectedProfiles[userId] = mode;
            return true;
        }
        try
        {
            settings.SetSessionMode(userId, mode);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Models per agent and user (#77): the default applies to new sessions and one-shot jobs, a session keeps the model
    // it started with, and only a model the installed CLI offers is accepted. "default" returns to the CLI's own choice.
    private async Task<string> HandleModelCommandAsync(long userId, string prompt, CancellationToken cancellationToken)
    {
        const string usage = "Uso: /model | /model claude|codex [<modelo>|default]";
        if (settings is null) return "Configurações do assistente indisponíveis.";
        var parts = prompt.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 && parts[0].Equals("set", StringComparison.OrdinalIgnoreCase)) parts = parts[1..];
        if (parts.Length == 0)
        {
            var lines = new List<string> { "Modelo padrão para novas sessões e execuções one-shot:" };
            lines.AddRange(new[] { AgentKind.Claude, AgentKind.Codex }.Select(agent =>
                $"- {agent}: {new AgentModelSelection(settings.GetModel(userId, agent)).ModelLabel}"));
            if (sessions?.GetActive(userId) is { State: not (AgentSessionState.Failed or AgentSessionState.Closing or
                    AgentSessionState.Closed) } active)
                lines.Add($"Sessão ativa {active.Id}: {active.Agent}, modelo {active.ModelLabel}, fixo até ela ser encerrada.");
            lines.Add("Use /model claude|codex para ver os modelos oferecidos pela CLI instalada, " +
                "/model <agente> <modelo> para escolher ou /model <agente> default para voltar ao padrão da CLI.");
            return string.Join('\n', lines);
        }
        if (parts.Length > 2 || !AssistantSettingsStore.TryParseAgent(parts[0], out var selectedAgent)) return usage;
        var name = selectedAgent.ToString().ToLowerInvariant();
        var current = settings.GetModel(userId, selectedAgent);
        if (parts.Length == 1)
        {
            if (models is null) return "Catálogo de modelos indisponível.";
            IReadOnlyList<AgentModelInfo> offered;
            try { offered = await models.GetModelsAsync(selectedAgent, cancellationToken); }
            catch (AgentModelCatalogException exception)
            {
                return $"Não foi possível consultar os modelos do {selectedAgent}: {exception.Message}.";
            }
            var lines = new List<string>
            {
                $"Modelo padrão do {selectedAgent}: {new AgentModelSelection(current).ModelLabel}.",
                $"Modelos oferecidos pelo {selectedAgent} instalado:"
            };
            lines.AddRange(offered.Select(model =>
                $"- {model.Id}" +
                (model.DisplayName == model.Id && model.ResolvedId is null ? string.Empty
                    : $" ({model.DisplayName}{(model.ResolvedId is null ? string.Empty : $" → {model.ResolvedId}")})") +
                (model.IsDefault ? " — padrão da CLI" : string.Empty) +
                (current is not null && AgentModelCatalog.Find([model], current) is not null ? " — escolhido" : string.Empty)));
            lines.Add($"Use /model {name} <modelo> ou /model {name} default.");
            return string.Join('\n', lines);
        }

        AgentModelSelection selected;
        if (parts[1].Equals("default", StringComparison.OrdinalIgnoreCase)) selected = AgentModelSelection.CliDefault;
        else
        {
            if (!AgentModelSelection.IsValidName(parts[1])) return $"Nome de modelo inválido: {parts[1]}.";
            var (found, error) = await FindModelAsync(selectedAgent, parts[1], cancellationToken);
            if (found is null) return error ?? NotOffered(selectedAgent, parts[1]);
            selected = new AgentModelSelection(found);
        }
        try { settings.SetModel(userId, selectedAgent, selected.Model); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "Não foi possível salvar as configurações do assistente.";
        }
        return $"Modelo padrão do {selectedAgent}: {selected.ModelLabel}. Vale para novas sessões e para /{name}; " +
            "sessões existentes mantêm o modelo original." +
            KeptSessionNotice(userId, session => session.Agent == selectedAgent &&
                    !string.Equals(session.ModelSelection?.Model, selected.Model, StringComparison.Ordinal),
                $"usar o modelo {selected.ModelLabel}");
    }

    // The model a new session or job of the agent runs with: the explicit one or the user's default, checked against
    // what the installed CLI offers now. Null means refused, with the reason already sent; no model skips the check.
    private async Task<AgentModelSelection?> ResolveModelAsync(long userId, AgentKind agent, string? requested,
        long chatId, CancellationToken cancellationToken, string? requestedEffort = null)
    {
        var name = requested ?? settings?.GetModel(userId, agent);
        if (name is null || (requested is not null && requested.Equals("default", StringComparison.OrdinalIgnoreCase)))
            return await ResolveEffortAsync(userId, agent, AgentModelSelection.CliDefault, requestedEffort, chatId,
                cancellationToken);
        if (!AgentModelSelection.IsValidName(name))
        {
            await SendReplyAsync(chatId, $"Nome de modelo inválido: {name}.", cancellationToken);
            return null;
        }
        var (found, error) = await FindModelAsync(agent, name, cancellationToken);
        if (found is not null)
            return await ResolveEffortAsync(userId, agent, new AgentModelSelection(found), requestedEffort, chatId,
                cancellationToken);
        var command = $"/model {agent.ToString().ToLowerInvariant()}";
        // A default the CLI stopped offering is never swapped for another model silently.
        await SendReplyAsync(chatId, error ?? (requested is not null ? NotOffered(agent, name) :
            $"O modelo {name}, padrão do {agent}, não é mais oferecido pelo {agent} instalado. Escolha outro com " +
            $"{command} <modelo> ou volte ao padrão da CLI com {command} default."), cancellationToken);
        return null;
    }

    private async Task<(AgentModelInfo? Model, string? Error)> EffortModelAsync(AgentKind agent, string? model,
        CancellationToken cancellationToken)
    {
        if (models is null) return (null, "Catálogo de capacidades indisponível.");
        try
        {
            var offered = await models.GetModelsAsync(agent, cancellationToken);
            var selected = model is null ? offered.FirstOrDefault(item => item.IsDefault)
                : offered.FirstOrDefault(item => AgentModelCatalog.Find([item], model) is not null);
            return selected is null
                ? (null, "Não foi possível identificar o modelo e seus níveis de esforço. Escolha um modelo com /model.")
                : (selected, null);
        }
        catch (AgentModelCatalogException exception)
        {
            return (null, $"Não foi possível consultar os níveis de esforço do {agent}: {exception.Message}.");
        }
    }

    private async Task<AgentModelSelection?> ResolveEffortAsync(long userId, AgentKind agent,
        AgentModelSelection selection, string? requested, long chatId, CancellationToken cancellationToken)
    {
        var effort = requested ?? settings?.GetEffort(userId, agent);
        if (effort is null || effort.Equals("default", StringComparison.OrdinalIgnoreCase)) return selection;
        var (model, error) = await EffortModelAsync(agent, selection.Model, cancellationToken);
        var found = model?.EffortLevels.FirstOrDefault(level => level.Equals(effort, StringComparison.OrdinalIgnoreCase));
        if (found is not null) return selection with { Effort = found };
        await SendReplyAsync(chatId, error ??
            $"Esforço {effort} incompatível com {agent}, modelo {model!.Id}. Opções: " +
            $"{string.Join(", ", model.EffortLevels)}. Use /effort {agent.ToString().ToLowerInvariant()} default para voltar ao padrão da CLI.",
            cancellationToken);
        return null;
    }

    private async Task<string> HandleEffortCommandAsync(long userId, string prompt, CancellationToken cancellationToken)
    {
        const string usage = "Uso: /effort | /effort claude|codex [<nível>|default]";
        if (settings is null) return "Configurações do assistente indisponíveis.";
        var parts = prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 2 || parts.Length > 0 && !AssistantSettingsStore.TryParseAgent(parts[0], out _)) return usage;
        var agents = parts.Length == 0 ? new[] { AgentKind.Claude, AgentKind.Codex }
            : new[] { AssistantSettingsStore.TryParseAgent(parts[0], out var parsed) ? parsed : AgentKind.Claude };
        if (parts.Length == 2 && parts[1].Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            try { settings.SetEffort(userId, agents[0], null); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { return "Não foi possível salvar a preferência de esforço."; }
            return $"Esforço padrão do {agents[0]}: padrão da CLI. Sessões existentes mantêm o esforço original.";
        }
        var lines = new List<string>();
        foreach (var agent in agents)
        {
            var (model, error) = await EffortModelAsync(agent, settings.GetModel(userId, agent), cancellationToken);
            if (error is not null)
            {
                if (parts.Length == 2) return error;
                lines.Add($"{agent}: {settings.GetEffort(userId, agent) ?? "padrão da CLI"}. {error}");
                continue;
            }
            if (parts.Length == 2)
            {
                var found = model!.EffortLevels.FirstOrDefault(level => level.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                if (found is null) return $"Esforço {parts[1]} incompatível com {agent}, modelo {model.Id}. Opções: {string.Join(", ", model.EffortLevels)}.";
                try { settings.SetEffort(userId, agent, found); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                { return "Não foi possível salvar a preferência de esforço."; }
                return $"Esforço padrão do {agent}: {found}. Vale para novas sessões e execuções one-shot; sessões existentes mantêm o esforço original.";
            }
            lines.Add($"{agent}: {settings.GetEffort(userId, agent) ?? "padrão da CLI"}; modelo {model!.Id}. " +
                $"Opções: {(model.EffortLevels.Count == 0 ? "nenhum nível explícito" : string.Join(", ", model.EffortLevels))}, default.");
        }
        if (sessions?.GetActive(userId) is { } active)
            lines.Add($"Sessão ativa {active.Id}: esforço {active.EffortLabel}, fixo até ela ser encerrada.");
        lines.Add("Use /effort <agente> <nível> ou default. Esforço não altera permissões.");
        return string.Join('\n', lines);
    }

    // The name as the CLI spells it; neither a name nor an error means the CLI does not offer the model.
    private async Task<(string? Found, string? Error)> FindModelAsync(AgentKind agent, string name,
        CancellationToken cancellationToken)
    {
        if (models is null) return (null, $"Não foi possível validar o modelo {name}: catálogo de modelos indisponível.");
        try { return (AgentModelCatalog.Find(await models.GetModelsAsync(agent, cancellationToken), name), null); }
        catch (AgentModelCatalogException exception)
        {
            return (null, $"Não foi possível validar o modelo {name} do {agent}: {exception.Message}. " +
                $"Tente novamente ou use /model {agent.ToString().ToLowerInvariant()} default.");
        }
    }

    private static string NotOffered(AgentKind agent, string name) =>
        $"Modelo {name} não é oferecido pelo {agent} instalado. Use /model {agent.ToString().ToLowerInvariant()} " +
        "para ver os disponíveis.";

    private static string ModelSuffix(AgentModelSelection selection) =>
        (selection.Model is null ? string.Empty : $", modelo {selection.Model}") +
        (selection.Effort is null ? string.Empty : $", esforço {selection.Effort}");

    private async Task HandleRequestCommandAsync(TelegramMessage message, string command, string prompt,
        CancellationToken cancellationToken)
    {
        var parts = prompt.Split([' ', '\t', '\r', '\n'], 4, StringSplitOptions.RemoveEmptyEntries);
        var usage = $"Uso: {command} <sessionId> <turnId> <requestId>" +
            (command.Equals("/input", StringComparison.OrdinalIgnoreCase) ? " <resposta1> [ | <resposta2> ...]" :
             command.Equals("/deny", StringComparison.OrdinalIgnoreCase) ? " [motivo]" : "");
        if (sessions is null || parts.Length < 3 ||
            (command.Equals("/input", StringComparison.OrdinalIgnoreCase) && parts.Length < 4) ||
            ((command.Equals("/approve", StringComparison.OrdinalIgnoreCase) ||
              command.Equals("/approve-session", StringComparison.OrdinalIgnoreCase)) && parts.Length != 3))
        {
            await SendReplyAsync(message.Chat.Id, sessions is null ? "Sessões indisponíveis." : usage,
                cancellationToken);
            return;
        }

        var request = sessions.GetPendingRequest(message.From!.Id, parts[2]);
        if (request is null || !request.SessionId.Equals(parts[0], StringComparison.OrdinalIgnoreCase) ||
            !request.TurnId.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
        {
            await SendReplyAsync(message.Chat.Id, "Solicitação não encontrada neste turno da sessão.",
                cancellationToken);
            return;
        }

        AgentUserResponse response;
        if (command.Equals("/input", StringComparison.OrdinalIgnoreCase))
        {
            if (request.IsApproval)
            {
                await SendReplyAsync(message.Chat.Id, "Esta solicitação espera aprovação ou negação.", cancellationToken);
                return;
            }
            if (!TryInputResponse(request, parts[3], out var inputResponse, out var error))
            {
                await SendReplyAsync(message.Chat.Id, error, cancellationToken);
                return;
            }
            response = inputResponse;
        }
        else
        {
            if (!request.IsApproval)
            {
                await SendReplyAsync(message.Chat.Id, "Esta solicitação espera uma resposta em texto.", cancellationToken);
                return;
            }
            if (command.Equals("/approve-session", StringComparison.OrdinalIgnoreCase) &&
                !request.CanApproveForSession)
            {
                await SendReplyAsync(message.Chat.Id,
                    "Aprovação para a sessão indisponível nesta solicitação.", cancellationToken);
                return;
            }
            var decision = command.Equals("/deny", StringComparison.OrdinalIgnoreCase)
                ? AgentApprovalDecision.Deny
                : command.Equals("/approve-session", StringComparison.OrdinalIgnoreCase)
                    ? AgentApprovalDecision.ApproveForSession : AgentApprovalDecision.ApproveOnce;
            response = new AgentApprovalResponse(decision, decision == AgentApprovalDecision.Deny
                ? parts.ElementAtOrDefault(3) : null);
        }

        var result = await sessions.RespondAsync(message.From.Id, parts[0], parts[1], parts[2],
            response, cancellationToken);
        await SendReplyAsync(message.Chat.Id, result.Accepted
            ? $"Resposta entregue à solicitação {parts[2]} da sessão {parts[0]}."
            : result.Error!, cancellationToken);
    }

    // Session-first conversation (AD-23): a plain message goes to the active session or, without one, opens a session
    // with the default agent in the current context and becomes its first turn. The reply is the agent's output;
    // session, turn and delivery ids stay in /status and in the explicit commands.
    private async Task ConverseAsync(TelegramMessage message, string text, CancellationToken cancellationToken)
    {
        var userId = message.From!.Id;
        var chatId = message.Chat.Id;
        // Taken from the context the conversation is in now, before a new session changes it (AD-29).
        var pendingKey = AttachmentContext(userId);
        var active = sessions!.GetActive(userId);
        if (active is { State: AgentSessionState.Failed or AgentSessionState.Closing or AgentSessionState.Closed })
        {
            // AD-20: an ended session stays selected so the message is refused instead of going somewhere else.
            await SendReplyAsync(chatId,
                $"A sessão {active.Id} foi encerrada. Envie /session start para começar outra conversa.",
                cancellationToken);
            return;
        }

        if (active is not null && (await RefusedCommandTextAsync(userId, chatId, active.Agent, text, cancellationToken) ||
                                   await RefusedWhileCompactingAsync(userId, chatId, active, cancellationToken))) return;
        var sessionId = active?.Id;
        if (sessionId is null)
        {
            if (await OpenConversationAsync(userId, chatId, text, cancellationToken, message) is not { } opened) return;
            (sessionId, text) = opened;
        }

        var images = Adopt(userId, pendingKey, sessionId);
        if (images is null)
        {
            await SendReplyAsync(chatId, ImagesUnavailable, cancellationToken);
            return;
        }
        // The Brain package goes with the text as quoted data (#145); it counts as injected, and is measured (#148), only
        // once the session took it.
        // A registered agent receives Brain context only when its version grants the Brain (AD-68).
        var brainContext = continuidade is null || active?.RegisteredAgent?.Configuracao
            .PermiteFerramenta(Dante.Domain.Agentes.FerramentaDoDante.Brain) == false ? null :
            await continuidade.PrepararAsync(message, sessionId, text, cancellationToken);
        var result = await SessionSubmitAsync(userId, sessionId,
            new AgentInput(brainContext?.Texto ?? text, images) { Correlation = brainContext?.Correlacao, BrainConversation = message.ParaFerramentas() },
            MessageDelivery.Queue, cancellationToken);
        if (brainContext is not null && result.Outcome is SubmitOutcome.TurnStarted or SubmitOutcome.Queued)
            await continuidade!.RegistrarInjecaoAsync(brainContext, cancellationToken);
        var reply = result.Outcome switch
        {
            SubmitOutcome.TurnStarted => null,
            SubmitOutcome.Queued => "Recebido; envio ao agente quando a resposta atual terminar.",
            _ => result.Error ?? "A sessão recusou a mensagem."
        };
        if (reply is not null) await SendReplyAsync(chatId, reply, cancellationToken);
    }

    // Without an active session, a conversation opens one with the default agent in the current context (AD-23) and
    // the text, without a leading @alias, becomes its request. Null: it could not start, and the reason was sent.
    private async Task<(string SessionId, string Text)?> OpenConversationAsync(long userId, long chatId, string text,
        CancellationToken cancellationToken, TelegramMessage? brainConversation = null)
    {
        var resolved = resolver.Resolve(userId, null, text);
        if (!resolved.Succeeded)
        {
            await SendReplyAsync(chatId, resolved.Failure == ContextResolutionFailure.EmptyPrompt
                ? "Uso: @alias <mensagem>" : resolved.Error!, cancellationToken);
            return null;
        }
        var (agent, context, environment) = (resolved.Agent, resolved.Context!, resolved.Environment);
        // "@alias /clear" would open a session only to refuse its first message (#128).
        if (await RefusedCommandTextAsync(userId, chatId, agent, resolved.Prompt, cancellationToken)) return null;
        var mode = DefaultMode(userId);
        await SendTypingAsync(chatId, cancellationToken);
        var modelSelection = await ResolveModelAsync(userId, agent, null, chatId, cancellationToken);
        if (modelSelection is null) return null;
        var started = await sessions!.StartAsync(new SessionStartRequest(userId, agent, context,
            environment?.Values, mode, modelSelection, brainConversation?.ParaFerramentas()), cancellationToken);
        if (!started.Accepted)
        {
            // Without a session the request was refused before any process started (e.g. unsupported mode).
            await SendReplyAsync(chatId, started.Session is null
                ? $"Não foi possível iniciar a conversa com {agent}: {started.Error}"
                : $"Não foi possível iniciar a conversa com {agent}. Detalhes em /status.", cancellationToken);
            return null;
        }
        delivery.RegisterSession(started.Session!.Id, userId, chatId, environment?.HasSecrets == true);
        SyncActiveSession(userId);
        return (started.Session.Id, resolved.Prompt);
    }

    private const string NoPrints = "Nenhum print nesta conversa: envie as imagens (foto ou arquivo) e depois " +
        "/vitrine <pedido>, ou use /vitrine como legenda delas.";

    // /vitrine <pedido|ajuste> (#98): a turn of the conversation that asks the agent only for the texts and arrangement
    // of a showcase image; TelegramShowcase renders it from the prints of the conversation, unchanged, and sends it.
    // The pending prints go with the request. A busy session refuses, so the next turn is certainly this one.
    private async Task HandleShowcaseAsync(TelegramMessage message, string request, CancellationToken cancellationToken)
    {
        var userId = message.From!.Id;
        var chatId = message.Chat.Id;
        if (showcase is null || sessions is null || attachments is null)
        {
            await SendReplyAsync(chatId, "Vitrine indisponível.", cancellationToken);
            return;
        }
        if (request.Length == 0)
        {
            await SendReplyAsync(chatId, "Uso: /vitrine <pedido ou ajuste>. Envie os prints antes ou use /vitrine como " +
                "legenda deles.", cancellationToken);
            return;
        }
        if (showcase.Unavailable() is { } missing)
        {
            await SendReplyAsync(chatId, $"Vitrine indisponível: {missing}.", cancellationToken);
            return;
        }

        var pendingKey = AttachmentContext(userId);
        var active = sessions.GetActive(userId);
        if (active is { State: AgentSessionState.Failed or AgentSessionState.Closing or AgentSessionState.Closed })
        {
            await SendReplyAsync(chatId,
                $"A sessão {active.Id} foi encerrada. Envie /session start para começar outra conversa.",
                cancellationToken);
            return;
        }
        if (active is not null && (active.State != AgentSessionState.Idle || active.QueuedCount > 0 || active.Compacting))
        {
            await SendReplyAsync(chatId, $"A sessão {active.Id} ainda está respondendo. Aguarde terminar (ou use " +
                "/session stop) e peça a vitrine de novo; os prints pendentes continuam guardados.", cancellationToken);
            return;
        }
        // Prints are the pending images of this context or the images the session already has; without any, nothing starts.
        if (pending?.Get(userId) is not { } waiting || waiting.ContextKey != pendingKey ||
            !waiting.Items.Any(item => item.Kind == AttachmentKind.Image))
        {
            if (active is null || attachments.Images(userId, active.Id).Count == 0)
            {
                await SendReplyAsync(chatId, NoPrints, cancellationToken);
                return;
            }
        }
        string sessionId;
        if (active is null)
        {
            if (await OpenConversationAsync(userId, chatId, request, cancellationToken, message) is not { } opened) return;
            (sessionId, request) = opened;
        }
        else sessionId = active.Id;

        var images = Adopt(userId, pendingKey, sessionId);
        if (images is null)
        {
            await SendReplyAsync(chatId, ImagesUnavailable, cancellationToken);
            return;
        }
        var prints = attachments.Images(userId, sessionId);
        if (prints.Count == 0)
        {
            await SendReplyAsync(chatId, NoPrints, cancellationToken);
            return;
        }

        showcase.Expect(sessionId, userId, chatId);
        var text = TelegramShowcase.RequestText(request, prints,
            images.ToDictionary(image => image.Id, image => image.Name));
        var result = await SessionSubmitAsync(userId, sessionId, new AgentInput(text, images) { BrainConversation = message.ParaFerramentas() }, MessageDelivery.Queue,
            cancellationToken);
        if (result.Outcome == SubmitOutcome.Rejected)
        {
            showcase.Forget(sessionId);
            await SendReplyAsync(chatId, result.Error ?? "A sessão recusou o pedido.", cancellationToken);
        }
    }

    private async Task SubmitToSessionAsync(TelegramMessage message, string text, MessageDelivery mode,
        CancellationToken cancellationToken)
    {
        if (sessions is null || text.Length == 0)
        {
            await SendReplyAsync(message.Chat.Id,
                mode == MessageDelivery.Steer ? "Uso: /steer <orientação>" : "Sessão indisponível.",
                cancellationToken);
            return;
        }
        var userId = message.From!.Id;
        // A steer reaches a turn already running upstream, where audio and video cannot be prepared (#96): they stay
        // pending for the next ordinary message instead of being lost with a refused steer.
        if (mode == MessageDelivery.Steer && pending?.Get(userId) is { } waiting &&
            waiting.ContextKey == AttachmentContext(userId) && MediaPreparer.NeedsPreparation(waiting.Items))
        {
            await SendReplyAsync(message.Chat.Id, "Orientação não enviada: há áudio ou vídeo pendente, que vai ao " +
                "agente só como mensagem comum (entra na fila da sessão). Envie o pedido sem /steer.", cancellationToken);
            return;
        }
        IReadOnlyList<Attachment>? images = [];
        if (sessions.GetActive(userId) is { } active)
        {
            if (await RefusedCommandTextAsync(userId, message.Chat.Id, active.Agent, text, cancellationToken) ||
                await RefusedWhileCompactingAsync(userId, message.Chat.Id, active, cancellationToken)) return;
            images = Adopt(userId, AttachmentContext(userId), active.Id);
        }
        if (images is null)
        {
            await SendReplyAsync(message.Chat.Id, ImagesUnavailable, cancellationToken);
            return;
        }
        var result = await SessionSubmitAsync(userId, null, new AgentInput(text, images) { BrainConversation = message.ParaFerramentas() }, mode, cancellationToken);
        var response = result.Outcome switch
        {
            SubmitOutcome.TurnStarted => $"Turno {result.TurnId} iniciado na sessão {result.SessionId}.",
            SubmitOutcome.Queued => $"Mensagem enfileirada na sessão {result.SessionId}.",
            SubmitOutcome.Steered => $"Orientação enviada ao turno {result.TurnId}.",
            SubmitOutcome.SteerByInterrupt => $"Turno {result.TurnId} interrompido; orientação será enviada em seguida.",
            _ => result.Error ?? "A sessão recusou a mensagem."
        };
        await SendReplyAsync(message.Chat.Id, response, cancellationToken);
    }

    private string HandleAgentCommand(long userId, string prompt)
    {
        const string usage = "Uso: /agent | /agent set claude|codex";
        if (settings is null) return "Configurações do assistente indisponíveis.";
        var parts = prompt.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return $"Agente padrão: {settings.Current.DefaultAgent}" + ActiveSessionNotice(userId);
        if (parts.Length != 2 || !parts[0].Equals("set", StringComparison.OrdinalIgnoreCase)) return usage;
        if (!AssistantSettingsStore.TryParseAgent(parts[1], out var agent))
            return $"Agente desconhecido: {parts[1]}. Use claude ou codex.";
        try
        {
            var changed = settings.SetDefaultAgent(agent).DefaultAgent;
            return $"Agente padrão alterado para {changed}." +
                KeptSessionNotice(userId, session => session.Agent != changed, $"conversar com {changed}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "Não foi possível salvar as configurações do assistente.";
        }
    }

    private string HandleUseCommand(long userId, string prompt)
    {
        const string usage = "Uso: /use | /use @alias | /use general";
        if (settings is null) return "Configurações do assistente indisponíveis.";
        var parts = prompt.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        try
        {
            if (parts.Length == 0)
            {
                var active = settings.GetActiveRepository(userId);
                return (active is null ? "Contexto ativo: General" :
                    repositories?.Get(active) is null
                        ? $"Contexto ativo: {active} (não cadastrado; use /use @alias ou /use general)"
                        : $"Contexto ativo: {active}") + ActiveSessionNotice(userId);
            }
            if (parts.Length != 1) return usage;
            if (parts[0].Equals("general", StringComparison.OrdinalIgnoreCase))
            {
                settings.SetActiveRepository(userId, null);
                return "Contexto ativo: General" + KeptSessionNotice(userId,
                    session => session.Context.Mode != JobExecutionMode.General, "conversar em General");
            }
            if (!parts[0].StartsWith('@')) return usage;

            RepositoryDefinition? repository;
            try { repository = repositories?.Get(parts[0]); }
            catch (ArgumentException) { return "Alias inválido."; }
            if (repository is null) return $"Repositório {parts[0]} não cadastrado.";
            settings.SetActiveRepository(userId, repository.Alias);
            return $"Contexto ativo: {repository.Alias}" + KeptSessionNotice(userId,
                session => session.Context.RepositoryAlias != repository.Alias, $"conversar em {repository.Alias}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "Não foi possível salvar as configurações do assistente.";
        }
    }

    // Pending attachments belong to the context they arrived in (AD-29): the active session, or else the agent and
    // context a new conversation would use. They never move to another one.
    private string AttachmentContext(long userId)
    {
        if (sessions?.GetActive(userId) is { } active) return $"session:{active.Id}";
        var resolved = resolver.ResolveContext(userId, null, null);
        return resolved.Succeeded ? $"{resolved.Agent}:{resolved.Context!.Label}" : "unresolved";
    }

    private async Task DiscardStalePendingAsync(TelegramMessage message, CancellationToken cancellationToken)
    {
        if (pending?.DiscardIfContextChanged(message.From!.Id, AttachmentContext(message.From.Id)) is { } discarded)
            await SendReplyAsync(message.Chat.Id, $"{PendingCount(discarded, "descartada(s)", "descartado(s)")}: " +
                "o contexto da conversa mudou.", cancellationToken);
    }

    private async Task NotifyExpiredAttachmentsAsync(CancellationToken cancellationToken)
    {
        if (pending is null) return;
        foreach (var batch in pending.RemoveExpired())
        {
            try
            {
                await SendReplyAsync(batch.ChatId, $"{PendingCount(batch, "apagada(s)", "apagado(s)")}: nenhum " +
                    $"pedido chegou em {PendingAttachments.Expiry.TotalMinutes:0} min.", cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("Falha ao avisar a expiração de anexos ({ErrorType}).", exception.GetType().Name);
            }
        }
    }

    private static string PendingCount(PendingBatch batch, string images, string files) =>
        batch.Items.All(item => item.Kind == AttachmentKind.Image)
            ? $"{batch.Items.Count} imagem(ns) pendente(s) {images}"
            : $"{batch.Items.Count} arquivo(s) pendente(s) {files}";

    private void SweepAttachments()
    {
        try
        {
            var removed = attachments?.SweepStale(TimeSpan.FromHours(24)) ?? 0;
            if (removed > 0) logger.LogInformation("{Count} anexo(s) antigo(s) removido(s).", removed);
            // Copies of produced files are reachable only through in-memory records, gone with the previous run.
            var copies = artifacts?.SweepAll() ?? 0;
            if (copies > 0) logger.LogInformation("{Count} cópia(s) de arquivo(s) produzido(s) removida(s).", copies);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Falha ao limpar anexos antigos ({ErrorType}).", exception.GetType().Name);
        }
    }

    // /send <caminho>: the user asks for a file of the active session's working directory (#97, AD-29). Only that
    // directory is accepted, with links resolved, and nothing leaves a session with bound secrets (AD-10).
    private async Task HandleSendCommandAsync(TelegramMessage message, string path, CancellationToken cancellationToken)
    {
        var userId = message.From!.Id;
        string reply;
        if (path.Length == 0) reply = "Uso: /send <caminho no diretório da sessão>";
        else if (artifacts is null || sessions is null) reply = "Envio de arquivos indisponível.";
        else if (sessions.GetActive(userId) is not { State: not (AgentSessionState.Failed or AgentSessionState.Closing or
                     AgentSessionState.Closed) } active)
            reply = "Nenhuma sessão ativa: /send envia arquivos do diretório da sessão ativa.";
        else
        {
            var (_, error) = delivery.SendFile(active.Id, userId, message.Chat.Id, path, active.Context.WorkingDirectory);
            // On success the file itself is the answer; a failed upload is reported with its id.
            if (error is null) return;
            reply = $"Arquivo não enviado: {error}.";
        }
        await SendReplyAsync(message.Chat.Id, reply, cancellationToken);
    }

    // Refused before any attachment is taken, any turn is interrupted or any session opens (#128); the registry and the
    // Claude driver refuse it again, so no other path turns it into a CLI command.
    private async Task<bool> RefusedCommandTextAsync(long userId, long chatId, AgentKind agent, string text,
        CancellationToken cancellationToken)
    {
        if (!AgentDriverCapabilities.For(agent).CommandsInText || !AgentInput.StartsWithCommand(text)) return false;
        await SendReplyAsync(chatId, AgentInput.CommandRefusal(agent) +
            (pending?.Get(userId) is null ? "" : " Os anexos pendentes continuam guardados."), cancellationToken);
        return true;
    }

    // A compaction owns the conversation until it ends (#121): refused before any attachment is taken.
    private async Task<bool> RefusedWhileCompactingAsync(long userId, long chatId, AgentSessionSnapshot active,
        CancellationToken cancellationToken)
    {
        if (!active.Compacting) return false;
        await SendReplyAsync(chatId, $"A conversa da sessão {active.Id} está sendo compactada. Aguarde o aviso de " +
            "conclusão ou use /session stop para cancelar a compactação." +
            (pending?.Get(userId) is null ? "" : " Os anexos pendentes continuam guardados."), cancellationToken);
        return true;
    }

    private const string ImagesUnavailable = "Não foi possível preparar as imagens pendentes; nada foi enviado ao agente.";

    // The next text that reaches an agent takes the images pending in the conversation's context and moves them to the
    // directory of the session or job that uses them (AD-29). Null: they could not be moved and were deleted. Job ids
    // restart with the process, so a job's directory is cleared first; a session's was cleared when it started.
    private IReadOnlyList<Attachment>? Adopt(long userId, string contextKey, string scope, bool newScope = false)
    {
        if (pending?.Take(userId, contextKey) is not { } batch) return [];
        var moved = new List<Attachment>();
        try
        {
            if (newScope) attachments!.DeleteScope(userId, scope);
            foreach (var item in batch.Items) moved.Add(attachments!.MoveTo(item, scope));
            return moved;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Falha ao mover anexos para {Scope} ({ErrorType}).", scope, exception.GetType().Name);
            foreach (var item in batch.Items.Concat(moved)) DeleteQuietly(item);
            return null;
        }
    }

    // A message the session refused never reaches the agent, so its images are not kept.
    private async Task<SessionSubmitResult> SessionSubmitAsync(long userId, string? sessionId, AgentInput input,
        MessageDelivery mode, CancellationToken cancellationToken)
    {
        var result = await sessions!.SubmitAsync(userId, sessionId, input, mode, cancellationToken);
        if (result.Outcome == SubmitOutcome.Rejected)
            foreach (var image in input.Attachments) DeleteQuietly(image);
        return result;
    }

    private void ReleaseJobImages(long userId, string jobId, IReadOnlyList<Attachment> images)
    {
        if (images.Count == 0) return;
        try { attachments!.DeleteScope(userId, jobId); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Falha ao apagar os anexos do job {JobId} ({ErrorType}).", jobId, exception.GetType().Name);
        }
    }

    private void DeleteQuietly(Attachment attachment)
    {
        try { attachments!.Delete(attachment); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Falha ao apagar um anexo ({ErrorType}).", exception.GetType().Name);
        }
    }

    private static string ImageSuffix(IReadOnlyList<Attachment> attachments)
    {
        var images = attachments.Count(attachment => attachment.Kind == AttachmentKind.Image);
        var media = MediaPreparer.Describe(attachments);
        return (images == 0 ? string.Empty : $", {images} {(images == 1 ? "imagem" : "imagens")}") +
            (media.Length == 0 ? string.Empty : $", {media}");
    }

    // The delivery identifies output of every session other than the one selected here (AD-23).
    private void SyncActiveSession(long userId) => delivery.SetActiveSession(userId, sessions?.GetActive(userId)?.Id);

    // A Brain space/project change keeps the active session (#145, like AD-20): its next message gets the new scope's
    // context, while what was sent before stays in the upstream conversation until /clear.
    private string BrainScopeNotice(TelegramMessage message, string? before) =>
        before is not null && continuidade!.EscopoSelecionado(message) != before &&
        sessions?.GetActive(message.From!.Id) is { State: not (AgentSessionState.Failed or AgentSessionState.Closing or
            AgentSessionState.Closed) } active
            ? $"\nA sessão ativa {active.Id} ({active.Agent}, {active.Context.Label}) continua: a próxima mensagem leva o " +
              "contexto do Brain do novo escopo. O que foi enviado do escopo anterior segue na conversa; use /clear para " +
              "removê-lo ou /session start para outra conversa."
            : string.Empty;

    // AD-20: preferences apply to new sessions only; say that the active one is kept instead of switching silently.
    private string KeptSessionNotice(long userId, Func<AgentSessionSnapshot, bool> differs, string purpose) =>
        sessions?.GetActive(userId) is { State: not (AgentSessionState.Failed or AgentSessionState.Closing or
            AgentSessionState.Closed) } active && differs(active)
            ? $"\nA sessão ativa {active.Id} ({active.Agent}, {active.Context.Label}) continua; envie /session start para {purpose}."
            : string.Empty;

    // Plain messages go to the live active session whatever the defaults say (AD-23), so the queries tell it (#38).
    private string ActiveSessionNotice(long userId) =>
        sessions?.GetActive(userId) is { State: not (AgentSessionState.Failed or AgentSessionState.Closing or
            AgentSessionState.Closed) } active
            ? $"\nMensagens comuns vão para a sessão ativa {active.Id} ({active.Agent}, {active.Context.Label}) até /session close."
            : string.Empty;

    // A one-shot /claude, /codex or @alias that differs from the user's defaults applies to that execution only (AD-27).
    private string OverrideNotice(long userId, AgentContextResolution resolution)
    {
        var kept = new List<string>();
        var defaultAgent = (settings?.Current ?? AssistantSettings.Default).DefaultAgent;
        if (resolution.AgentSource == AgentSource.Explicit && resolution.Agent != defaultAgent)
            kept.Add($"o agente padrão continua {defaultAgent}");
        var activeContext = settings?.GetActiveRepository(userId) ?? "General";
        if (resolution.ContextSource == ContextSource.Explicit &&
            !string.Equals(resolution.Context!.Label, activeContext, StringComparison.OrdinalIgnoreCase))
            kept.Add($"o contexto ativo continua {activeContext}");
        return kept.Count == 0 ? string.Empty : $"\nOverride só desta execução: {string.Join(" e ", kept)}.";
    }

    private void ClearActiveRepository(string alias)
    {
        try { settings?.ClearActiveRepository(alias); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The repository is already removed; a stale active context is still rejected at execution time.
            logger.LogWarning("Falha ao limpar o repositório ativo removido ({ErrorType}).", exception.GetType().Name);
        }
    }

    private static string FormatRepository(RepositoryDefinition repository) =>
        $"{repository.Alias}: {repository.Path}" +
        (repository.GitHub is null ? string.Empty : $" ({repository.GitHub})") +
        (repository.Links is { Count: > 0 } links ? $" | vinculados: {string.Join(", ", links)}" : string.Empty);

    // A link is read when an execution starts (AD-58, AD-11): running jobs and open sessions keep their checkouts until
    // they end. Name them, with the command that revokes the access now, instead of a generic warning.
    private string StillLinkedNotice(long userId, string linked, string? primary = null) =>
        LinkedHolders(userId, linked, primary) is { Length: > 0 } holders
            ? $"\nAinda acessam {linked} até terminar, porque guardam o contexto com que começaram: {string.Join(", ", holders)}."
            : "\nNenhum job ou sessão em andamento acessa " + linked + ".";

    private string[] LinkedHolders(long userId, string linked, string? primary = null)
    {
        bool Reaches(JobExecutionContext context) =>
            (primary is null || string.Equals(context.RepositoryAlias, primary, StringComparison.OrdinalIgnoreCase)) &&
            context.RepositoriosVinculados.Any(repository =>
                string.Equals(repository.Alias, linked, StringComparison.OrdinalIgnoreCase));
        return (sessions?.List(userId) ?? [])
            .Where(session => session.State is not (AgentSessionState.Failed or AgentSessionState.Closing or
                AgentSessionState.Closed) && Reaches(session.Context))
            .Select(session => $"sessão {session.Id} (encerre com /session close {session.Id})")
            .Concat(jobs.GetVisible(userId).Where(job => job.Status is JobStatus.Queued or JobStatus.Running && Reaches(job.Context))
                .Select(job => $"job {job.Id} (cancele com /cancel {job.Id})"))
            .ToArray();
    }

    // Read-only state of each checkout of a context with linked repositories (AD-58), so a partial result is visible:
    // one repository with commits to push while the other has none, or a branch that never reached the remote.
    private async Task<string> CheckoutReportAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        if (checkouts is null || context.RepositoriosVinculados.Count == 0) return string.Empty;
        var lines = new List<string>();
        try
        {
            foreach (var (alias, path) in context.RepositoriosVinculados
                         .Select(repository => (repository.Alias, repository.Caminho))
                         .Prepend((context.RepositoryAlias!, context.WorkingDirectory)))
                lines.Add($"- {alias}: {FormatCheckout(await checkouts.LerAsync(path, cancellationToken))}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return string.Empty; }
        return "\nEstado dos repositórios:\n" + string.Join('\n', lines);
    }

    private static string FormatCheckout(EstadoDoCheckout state) => state.Branch is null ? state.Erro! :
        $"branch {state.Branch}, " +
        (state.ArquivosAlterados is not { } changed ? state.Erro
            : changed == 0 ? "sem alterações locais" : $"{changed} arquivo(s) alterado(s) sem commit") + ", " +
        (!state.TemUpstream ? "sem upstream (branch não enviada)"
            : state.CommitsNaoEnviados == 0 ? "nada a enviar" : $"{state.CommitsNaoEnviados} commit(s) não enviado(s)");

    private static string[]? SplitCommandArguments(string input)
    {
        var arguments = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var started = false;
        foreach (var character in input)
        {
            if (character == '"')
            {
                quoted = !quoted;
                started = true;
            }
            else if (char.IsWhiteSpace(character) && !quoted)
            {
                if (!started) continue;
                arguments.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else
            {
                current.Append(character);
                started = true;
            }
        }
        if (quoted) return null;
        if (started) arguments.Add(current.ToString());
        return arguments.ToArray();
    }

    private async Task HandleRepositoryEnvironmentCommandAsync(long chatId, string[] parts,
        CancellationToken cancellationToken)
    {
        const string usage = "Uso: /repo env list @alias | set @alias KEY VALUE | bind @alias KEY HOST_ENV | remove @alias KEY";
        string response;
        try
        {
            if (parts.Length == 3 && parts[1].Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                var repository = repositories!.Get(parts[2]);
                response = repository is null ? "Repositório não cadastrado." :
                    repository.Environment is not { Count: > 0 } ? "Nenhuma variável configurada." :
                    string.Join('\n', repository.Environment.Select(entry => entry.HostVariable is null
                        ? $"{entry.Key} (literal)" : $"{entry.Key} (host: {entry.HostVariable})"));
            }
            else if (parts.Length >= 5 && parts[1].Equals("set", StringComparison.OrdinalIgnoreCase))
            {
                repositories!.SetLiteral(parts[2], parts[3], string.Join(' ', parts.Skip(4)));
                response = $"Variável {parts[3]} configurada como literal. Não use env set para segredos.";
            }
            else if (parts.Length == 5 && parts[1].Equals("bind", StringComparison.OrdinalIgnoreCase))
            {
                repositories!.Bind(parts[2], parts[3], parts[4]);
                response = $"Variável {parts[3]} vinculada à variável do host {parts[4]}.";
            }
            else if (parts.Length == 4 && parts[1].Equals("remove", StringComparison.OrdinalIgnoreCase))
            {
                response = repositories!.RemoveEnvironment(parts[2], parts[3])
                    ? $"Variável {parts[3]} removida." : "Variável não configurada.";
            }
            else response = usage;
        }
        catch (ArgumentException exception) { response = exception.Message; }
        catch (IOException) { response = "Não foi possível salvar o catálogo de repositórios."; }
        await SendReplyAsync(chatId, response, cancellationToken);
    }

    private async Task RunJobAsync(string id, string agent, bool isCodex, string prompt,
        JobExecutionContext context, ResolvedRepositoryEnvironment? repositoryEnvironment, AgentModelSelection selection,
        IReadOnlyList<Attachment> images, long userId, long chatId, CancellationToken jobToken,
        CancellationToken stoppingToken, ExecucaoSobPosse? posse = null)
    {
        AgentProcessResult? result = null;
        var status = AgentProcessStatus.Cancelled;
        string? errorMessage = null;
        var received = images;
        try
        {
            if (jobs.TryStart(id))
            {
                // Queued job (AD-67): step and execution go to running under the work item's lease first.
                if (posse is not null) await posse.IniciarAsync(jobToken);
                // Audio and video become transcript and frames inside the job, so /cancel stops the tools (#96).
                if (MediaPreparer.NeedsPreparation(images))
                {
                    var prepared = await (media ?? throw new MediaPreparationException(
                            "Áudio e vídeo indisponíveis neste Worker.")).PrepareAsync(new AgentInput(prompt, images),
                        jobToken);
                    (prompt, images) = (prepared.Text, prepared.Attachments);
                }
                // Linked repositories (AD-58): their checkouts go to the CLI and the request carries the contract.
                var linked = context.RepositoriosVinculados.Select(repository => repository.Caminho).ToArray();
                prompt = ContratoMultirrepositorio.NoPedido(context, prompt);
                result = isCodex
                    ? await codexRunner.RunAsync(prompt, context.WorkingDirectory, jobToken,
                        context.Mode == JobExecutionMode.General,
                        repositoryEnvironment?.Values, selection.Model, selection.Effort, images, linked)
                    : await claudeRunner.RunAsync(prompt, context.WorkingDirectory, jobToken,
                        context.Mode == JobExecutionMode.General,
                        repositoryEnvironment?.Values, selection.Model, selection.Effort, images, linked);
                status = result.Status;
                errorMessage = result.ErrorMessage;
            }
        }
        catch (OperationCanceledException) when (jobToken.IsCancellationRequested)
        {
            status = AgentProcessStatus.Cancelled;
        }
        catch (MediaPreparationException exception)
        {
            status = AgentProcessStatus.Failed;
            errorMessage = exception.Message;
        }
        catch (PosseDoTrabalhoPerdidaException)
        {
            status = AgentProcessStatus.Failed;
            errorMessage = "A execução foi assumida por outro processador da fila; o agente não foi iniciado.";
        }
        catch (Exception exception)
        {
            status = AgentProcessStatus.Failed;
            errorMessage = "Erro interno de execução.";
            logger.LogError("Falha inesperada no runner {Agent} ({ErrorType}).", agent,
                exception.GetType().Name);
        }

        var completed = jobs.Complete(id, status, result?.ExitCode, errorMessage);
        // The result is recorded before it is delivered; a lost lease records nothing (AD-67).
        if (posse is not null) await RecordQueuedResultAsync(posse, completed);
        ReleaseJobImages(userId, id, received);
        var label = completed.Context.Descricao;
        var report = await CheckoutReportAsync(completed.Context, stoppingToken);
        var response = completed.Status switch
        {
            _ when repositoryEnvironment?.HasSecrets == true =>
                $"{agent} {completed.Status}. Job {id} ({label}). Saída omitida para proteger segredos do ambiente.{report}",
            // The checkout report goes right after the header, before an output that may be long.
            JobStatus.Succeeded => $"{agent} concluído. Job {id} ({label}).{report}\n\n{OutputOrFallback(result!.StandardOutput)}",
            JobStatus.Cancelled => $"{agent} cancelado. Job {id} ({label}).{report}",
            _ => $"{agent} falhou. Job {id} ({label}).{report}\n\n{(result is null ? errorMessage : FailureDetails(result))}"
        };

        try
        {
            await delivery.DeliverJobAsync(id, userId, chatId, response, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The worker is shutting down; the job state is already final.
        }
        catch (Exception exception)
        {
            logger.LogWarning("Falha ao informar o resultado do job {JobId} ({ErrorType}).", id,
                exception.GetType().Name);
        }
    }

    private static string FormatJob(JobSnapshot job) =>
        $"{job.Id} {job.Agent} {job.Context.Descricao}: {job.Status}" +
        (job.CancellationRequested && job.Status is JobStatus.Queued or JobStatus.Running
            ? " (cancelamento solicitado)" : string.Empty) +
        (job.ModelSelection?.Model is { } model ? $" | modelo {model}" : string.Empty) +
        $" | esforço {job.ModelSelection?.EffortLabel ?? "padrão da CLI"}" +
        $" | criado {job.CreatedAtUtc:yyyy-MM-dd HH:mm:ss} UTC";

    private static string FormatSession(AgentSessionSnapshot session) =>
        $"{session.Id} {session.Agent}" +
        (session.RegisteredAgent is null ? string.Empty : $" (agente {session.RegisteredAgent.Descricao})") +
        $" {session.Context.Descricao}: {session.State}" +
        (session.IsActive ? " (ativa)" : string.Empty) +
        (session.ActiveTurnId is null ? string.Empty : $" | turno {session.ActiveTurnId}") +
        (session.Compacting ? " | compactando" : string.Empty) +
        (session.QueuedCount == 0 ? string.Empty : $" | {session.QueuedCount} na fila") +
        (session.PendingRequestIds.Count == 0 ? string.Empty :
            $" | aguardando {string.Join(", ", session.PendingRequestIds)}") +
        (session.LastTurnOutcome is null ? string.Empty :
            $" | último turno {session.LastTurnOutcome switch
            {
                AgentTurnOutcome.Completed => "concluído",
                AgentTurnOutcome.Interrupted => "interrompido",
                _ => "falhou"
            }}") +
        $" | modo {AgentSessionModes.Name(session.Profile)}" +
        (session.PendingProfile is { } pending ? $" (troca para {AgentSessionModes.Name(pending)} no próximo turno, pendente)" : "") +
        $" | modelo {session.ModelLabel} | esforço {session.EffortLabel}" +
        $" | criada {session.CreatedAtUtc:yyyy-MM-dd HH:mm:ss} UTC";

    private async Task SendTypingAsync(long chatId, CancellationToken cancellationToken)
    {
        try { await botApi.SendChatActionAsync(chatId, "typing", cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException ||
                                          !cancellationToken.IsCancellationRequested)
        {
            // Presence is cosmetic; the conversation continues without it.
            logger.LogDebug("Falha ao indicar digitação ({ErrorType}).", exception.GetType().Name);
        }
    }

    // The primary repository of the live active session, which is where ordinary messages go; linked ones never count.
    private string? RepositorioDaSessaoAtiva(long userId) =>
        sessions?.GetActive(userId) is { Context: { Mode: JobExecutionMode.Repository, RepositoryAlias: { } alias } } session &&
        session.State is not (AgentSessionState.Failed or AgentSessionState.Closing or AgentSessionState.Closed)
            ? alias
            : null;

    private async Task SendLongMessageAsync(long chatId, string text, CancellationToken cancellationToken)
    {
        text = RedactHostAuthSecrets(text);
        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(MaxMessageLength, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]))
            {
                length--;
            }

            await SendReplyAsync(chatId, text.Substring(start, length), cancellationToken);
            start += length;
        }
    }

    private async Task SendReplyAsync(long chatId, string text, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await botApi.SendMessageAsync(chatId, RedactHostAuthSecrets(text), cancellationToken);
                return;
            }
            catch (Exception exception) when (attempt < 3 &&
                (exception is HttpRequestException http &&
                    (http.StatusCode is null or HttpStatusCode.TooManyRequests || (int)http.StatusCode >= 500) ||
                 exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                var backoff = TimeSpan.FromSeconds(Math.Pow(2, attempt));
                if (exception is TelegramRateLimitException { RetryAfter: { } retryAfter } &&
                    retryAfter > backoff) backoff = retryAfter;
                await Task.Delay(backoff, cancellationToken);
            }
        }
    }

    private static string OutputOrFallback(string output) =>
        string.IsNullOrWhiteSpace(output) ? "(sem saída)" : output;

    private static string RedactHostAuthSecrets(string message)
    {
        foreach (var name in new[] { "OPENAI_API_KEY", "ANTHROPIC_API_KEY" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
                message = message.Replace(value, "[segredo omitido]", StringComparison.Ordinal);
        }
        return message;
    }

    private static string FailureDetails(AgentProcessResult result)
    {
        var details = new[] { result.ErrorMessage, result.StandardError, result.StandardOutput }
            .Where(detail => !string.IsNullOrWhiteSpace(detail));
        return OutputOrFallback(string.Join("\n\n", details));
    }
}
