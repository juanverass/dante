using Dante.Worker.Coordenacao;
using Dante.Worker.Sessions;

namespace Dante.Worker.Execucoes;

// Eventos da sessão reservada de um passo de Roteiro (#308) no lugar do Telegram: a última mensagem e o desfecho de
// cada turno, um turno por vez (a revisão pode receber um lembrete de registrar o veredito). Nenhuma aprovação
// interativa é concedida: a escrita confinada e a revisão confinada rodam com approvalPolicy never, e um pedido que
// chegue mesmo assim é negado na hora.
public sealed class ObservadorDoRoteiro(SessionRegistry sessoes, long idDoDono, LimiteDaConta? limite = null)
    : IAgentSessionEventSink, IAgentProviderErrorSink
{
    // Recusa do provider vista pelo driver, uma chamada por recusa, antes da limpeza da sessão (#403): o limite fecha a conta na
    // hora, inclusive quando é a segunda recusa do passo.
    public void ProviderRefusal(string message) => limite?.Recusa(message);

    // Falha vista pelo registro, que pode repetir a recusa já avisada pelo driver: só registra se o passo ainda não viu limite.
    public void ProviderError(string message) => limite?.Receber(message);

    // O preparo da credencial da escrita falhou na abertura (#513, AD-170): o passo espera a conta, sem recusa do provider.
    public void CredentialPreparationFailed(string reason) => limite?.PreparoDaCredencialFalhou(reason);

    public const string MotivoDaNegacao = "Passo de roteiro: nenhuma ação que exija aprovação é concedida.";

    private readonly object gate = new();
    private TaskCompletionSource<(AgentTurnOutcome Desfecho, string? Erro)> turno = Novo();
    private string? ultimaMensagem;
    // Blocos de texto da mensagem final do turno, em ordem: os da mesma mensagem (o Claude emite um evento por bloco, com o
    // mesmo Id) desde a última ferramenta ou pergunta. Texto de outra mensagem ou anterior a uma ferramenta é comentário
    // intermediário e recomeça a contagem; deltas nunca entram.
    private readonly List<string> blocosDaMensagemFinal = [];
    private string? idDaMensagemFinal;

    public Task<(AgentTurnOutcome Desfecho, string? Erro)> Turno
    {
        get { lock (gate) return turno.Task; }
    }

    public string? UltimaMensagem
    {
        get { lock (gate) return ultimaMensagem; }
    }

    // A mensagem final inteira do turno, os blocos unidos em ordem; nula se o turno não teve texto depois da última ferramenta.
    public string? MensagemFinal
    {
        get { lock (gate) return blocosDaMensagemFinal.Count == 0 ? null : string.Join("\n\n", blocosDaMensagemFinal); }
    }

    public int AprovacoesNegadas { get; private set; }

    // Contagens para o diagnóstico de uma revisão sem veredito (#369): nunca o conteúdo.
    public int Turnos { get; private set; }
    public int Comandos { get; private set; }
    public int EntregasIniciadas { get; private set; }
    public int ConsultasIniciadas { get; private set; }
    public int OutrasFerramentas { get; private set; }

    // Antes de enviar o próximo turno: a espera seguinte é dele.
    public void ProximoTurno()
    {
        lock (gate)
        {
            if (turno.Task.IsCompleted) turno = Novo();
            ultimaMensagem = null;
            RecomecarMensagemFinal();
            Turnos++;
        }
        // A causa da falha deste turno é só o limite que ele trouxer (#403, AD-133).
        limite?.IniciarTurno();
    }

    public Task PublishAsync(AgentSessionSnapshot session, AgentEvent agentEvent, CancellationToken cancellationToken)
    {
        switch (agentEvent)
        {
            case MessageCompletedEvent mensagem when !string.IsNullOrWhiteSpace(mensagem.Text):
                lock (gate)
                {
                    ultimaMensagem = mensagem.Text;
                    if (idDaMensagemFinal != mensagem.ItemId) RecomecarMensagemFinal();
                    idDaMensagemFinal = mensagem.ItemId;
                    blocosDaMensagemFinal.Add(mensagem.Text);
                }
                break;
            case ToolStartedEvent ferramenta:
                lock (gate)
                {
                    RecomecarMensagemFinal();
                    if (ferramenta.Kind == AgentToolKind.Command) Comandos++;
                    else if (ferramenta.Server != ServidorMcpDeCoordenacao.Nome) OutrasFerramentas++;
                    else if (ferramenta.ToolName == ServidorMcpDeCoordenacao.EntregarResultado) EntregasIniciadas++;
                    else if (ferramenta.ToolName == ServidorMcpDeCoordenacao.EstadoDaExecucao) ConsultasIniciadas++;
                    else OutrasFerramentas++;
                }
                break;
            case ApprovalRequestedEvent aprovacao:
                lock (gate) RecomecarMensagemFinal();
                AprovacoesNegadas++;
                _ = Task.Run(() => sessoes.RespondReservedAsync(idDoDono, aprovacao.RequestId,
                    new AgentApprovalResponse(AgentApprovalDecision.Deny, MotivoDaNegacao), CancellationToken.None),
                    CancellationToken.None);
                break;
            case UserInputRequestedEvent pergunta:
                lock (gate) RecomecarMensagemFinal();
                // Ninguém responde a um passo de roteiro: respostas vazias, para o turno seguir em vez de esperar.
                _ = Task.Run(() => sessoes.RespondReservedAsync(idDoDono, pergunta.RequestId,
                    new AgentInputResponse(new Dictionary<string, string>()), CancellationToken.None), CancellationToken.None);
                break;
            case TurnCompletedEvent fim:
                // Limite do provider fecha a conta antes de o executor ver o desfecho (#403). Turno concluído encerra a causa:
                // um 429 com nova tentativa dentro dele não torna limite a próxima falha comum do passo (a conta segue fechada).
                if (fim.Outcome != AgentTurnOutcome.Completed) limite?.Receber(fim.Error);
                else limite?.TurnoConcluido();
                lock (gate) turno.TrySetResult((fim.Outcome, fim.Error));
                break;
            case ErrorEvent erro:
                // Todo erro do provider, do turno ou da sessão, fecha a conta se for limite (#403), mesmo que o fim do turno
                // venha sem a mensagem. Só a falha da sessão inteira conclui o turno aqui.
                limite?.Receber(erro.Message);
                if (agentEvent.TurnId is null) lock (gate) turno.TrySetResult((AgentTurnOutcome.Failed, erro.Message));
                break;
        }
        return Task.CompletedTask;
    }

    // Sob o gate.
    private void RecomecarMensagemFinal()
    {
        blocosDaMensagemFinal.Clear();
        idDaMensagemFinal = null;
    }

    private static TaskCompletionSource<(AgentTurnOutcome, string?)> Novo() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
