using Dante.Worker.Sessions;

namespace Dante.Worker.Execucoes;

// Recebe os eventos da sessão reservada de uma etapa de Tarefa (AD-68) no lugar do Telegram: guarda a última mensagem
// concluída do turno e o seu desfecho. A tarefa é somente leitura (plan): todo pedido de aprovação é negado na hora,
// pelo próprio executor; nada espera um humano que não vê a sessão.
public sealed class ObservadorDaTarefa(SessionRegistry sessoes, long idDoDono, LimiteDaConta? limite = null)
    : IAgentSessionEventSink, IAgentProviderErrorSink
{
    // Recusa do provider vista pelo driver, uma chamada por recusa, antes da limpeza da sessão (#403): o limite fecha a conta na
    // hora, inclusive quando é a segunda recusa do passo.
    public void ProviderRefusal(string message) => limite?.Recusa(message);

    // Falha vista pelo registro, que pode repetir a recusa já avisada pelo driver: só registra se o passo ainda não viu limite.
    public void ProviderError(string message) => limite?.Receber(message);

    // O preparo da credencial da escrita falhou na abertura (#513, AD-170): o passo espera a conta, sem recusa do provider.
    public void CredentialPreparationFailed(string reason) => limite?.PreparoDaCredencialFalhou(reason);

    public const string MotivoDaNegacao = "Tarefa somente leitura: nenhuma ação que exija aprovação é concedida.";

    private readonly object gate = new();
    private readonly TaskCompletionSource<(AgentTurnOutcome Desfecho, string? Erro)> turno =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? ultimaMensagem;

    // Concluída com o primeiro turno encerrado (ou com a falha da sessão).
    public Task<(AgentTurnOutcome Desfecho, string? Erro)> Turno => turno.Task;

    public string? UltimaMensagem
    {
        get { lock (gate) return ultimaMensagem; }
    }

    public int AprovacoesNegadas { get; private set; }

    public Task PublishAsync(AgentSessionSnapshot session, AgentEvent agentEvent, CancellationToken cancellationToken)
    {
        switch (agentEvent)
        {
            case MessageCompletedEvent mensagem when !string.IsNullOrWhiteSpace(mensagem.Text):
                lock (gate) ultimaMensagem = mensagem.Text;
                break;
            case ApprovalRequestedEvent aprovacao:
                AprovacoesNegadas++;
                // Fora do laço de eventos: responder espera a mesma serialização que publica este evento.
                _ = Task.Run(() => sessoes.RespondReservedAsync(idDoDono, aprovacao.RequestId,
                    new AgentApprovalResponse(AgentApprovalDecision.Deny, MotivoDaNegacao), CancellationToken.None),
                    CancellationToken.None);
                break;
            case TurnCompletedEvent fim:
                // Limite do provider fecha a conta antes de o executor ver o desfecho (#403). Turno concluído encerra a causa:
                // um 429 com nova tentativa dentro dele não torna limite a próxima falha comum do passo (a conta segue fechada).
                if (fim.Outcome != AgentTurnOutcome.Completed) limite?.Receber(fim.Error);
                else limite?.TurnoConcluido();
                turno.TrySetResult((fim.Outcome, fim.Error));
                break;
            case ErrorEvent erro:
                // Todo erro do provider, do turno ou da sessão, fecha a conta se for limite (#403), mesmo que o fim do turno
                // venha sem a mensagem.
                limite?.Receber(erro.Message);
                // Falha da sessão inteira: não haverá fim de turno.
                if (agentEvent.TurnId is null) turno.TrySetResult((AgentTurnOutcome.Failed, erro.Message));
                break;
        }
        return Task.CompletedTask;
    }
}
