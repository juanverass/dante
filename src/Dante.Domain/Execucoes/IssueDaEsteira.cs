using Dante.Domain.Comum;

namespace Dante.Domain.Execucoes;

public enum EstadoDaIssueDaEsteira
{
    // A esteira conduz a execução.
    EmAndamento,
    // PR aberta e Issue encaminhada para revisão, sem esperar o CI (AD-163); o merge é do dono.
    Entregue,
    // A esteira parou e espera uma pessoa; o motivo diz por quê. Volta a EmAndamento por decisão do dono.
    AguardandoPessoa,
    // Encerrada sem entrega (execução falhou, foi recusada ou cancelada). Só volta se a falha foi da sessão, não do trabalho (AD-144).
    Encerrada
}

// Issue que a esteira assumiu sob uma autorização prévia (#369, AD-97), com a execução que a resolve. É o vínculo que o
// gateway exige para aprovar por autorização prévia e o registro que conta o limite de Issues: uma Issue entra uma vez por
// autorização, então uma falha nunca vira repetição automática; na operação permanente, volta quando uma pessoa a devolve à fila. O vínculo só muda quando o dono troca a autorização (AD-143); no
// resto, só o acompanhamento muda.
public sealed class IssueDaEsteira : EntidadeBase
{
    // Motivo de quem parou só porque a autorização acabou: a próxima operação do projeto a devolve ao andamento (AD-154).
    public const string SemAutorizacao = "a autorização prévia venceu ou foi revogada";

    private IssueDaEsteira()
    {
    }

    public IssueDaEsteira(AutorizacaoPrevia autorizacao, Execucao execucao, int issue, DateTimeOffset quando, int tentativa = 1)
    {
        ArgumentNullException.ThrowIfNull(autorizacao);
        ArgumentNullException.ThrowIfNull(execucao);
        if (!autorizacao.Vigente(quando)) throw new InvalidOperationException("A autorização prévia não está vigente.");
        if (issue < 1 || !autorizacao.AdmiteIssue(issue))
            throw new InvalidOperationException($"A autorização prévia não cobre a Issue #{issue}.");
        if (execucao.Canal != autorizacao.CanalDoDono || execucao.IdDoUsuarioNoCanal != autorizacao.IdDoDono || !execucao.Raiz)
            throw new InvalidOperationException("A execução não é do dono da autorização prévia.");
        if (tentativa < 1 || (tentativa > 1 && !autorizacao.EhPermanente))
            throw new InvalidOperationException($"A autorização prévia assume a Issue #{issue} uma vez só.");
        Tentativa = tentativa;
        IdAutorizacao = autorizacao.Id;
        IdExecucao = execucao.Id;
        // A autorização por projeto (#419, AD-112) não tem repositório e não conduz Issues.
        Alias = autorizacao.Alias ?? throw new InvalidOperationException("A autorização por projeto não assume Issues da esteira.");
        Issue = issue;
        CriadaEm = AtualizadaEm = quando;
    }

    public Guid IdAutorizacao { get; private set; }
    public Guid IdExecucao { get; private set; }
    public string Alias { get; private set; } = "";
    public int Issue { get; private set; }
    // Vez da Issue sob a mesma autorização. Passa de 1 só na operação permanente, quando um autorizador a devolve à fila no GitHub (AD-154).
    public int Tentativa { get; private set; } = 1;
    public EstadoDaIssueDaEsteira Estado { get; private set; } = EstadoDaIssueDaEsteira.EmAndamento;
    public string? Motivo { get; private set; }
    public int? PullRequest { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }
    public DateTimeOffset AtualizadaEm { get; private set; }
    // Quem fez a última mudança de estado desta instância (#478, AD-153): vai para o marco da transição, não para a tabela da Issue.
    public OrigemDaTransicao Origem { get; private set; }

    // Andamento para a interface (por exemplo, "agentes trabalhando"); não muda o estado.
    public bool Anotar(string? motivo, DateTimeOffset quando)
    {
        var texto = Execucao.TextoOpcional(motivo);
        if (Estado != EstadoDaIssueDaEsteira.EmAndamento || texto == Motivo) return false;
        (Motivo, AtualizadaEm) = (texto, quando);
        return true;
    }

    public void RegistrarPullRequest(int numero, DateTimeOffset quando)
    {
        if (numero < 1) throw new ArgumentOutOfRangeException(nameof(numero));
        if (PullRequest is { } atual && atual != numero) throw new InvalidOperationException("A Issue já tem outra PR registrada.");
        (PullRequest, AtualizadaEm) = (numero, quando);
    }

    public void Entregar(DateTimeOffset quando) => Encerrar(EstadoDaIssueDaEsteira.Entregue, null, quando);

    public void AguardarPessoa(string motivo, DateTimeOffset quando) =>
        Encerrar(EstadoDaIssueDaEsteira.AguardandoPessoa, motivo, quando);

    public void EncerrarSemEntrega(string motivo, DateTimeOffset quando) =>
        Encerrar(EstadoDaIssueDaEsteira.Encerrada, motivo, quando);

    // A pendência foi resolvida (pelo dono, pela troca de autorização ou pela própria esteira): a esteira volta a conduzir a mesma execução.
    public void Retomar(DateTimeOffset quando, OrigemDaTransicao origem = OrigemDaTransicao.Esteira)
    {
        if (Estado != EstadoDaIssueDaEsteira.AguardandoPessoa)
            throw new TransicaoInvalidaException("Issue da esteira", Estado.ToString(), EstadoDaIssueDaEsteira.EmAndamento.ToString());
        (Estado, Motivo, AtualizadaEm, Origem) = (EstadoDaIssueDaEsteira.EmAndamento, null, quando, origem);
    }

    // A sessão acabou antes do fim e o trabalho ficou guardado (#454, AD-144): a mesma execução continua. Quem chama confere que ela é
    // recuperável; o banco confere a falha, a autorização e a vaga.
    public void Reabrir(DateTimeOffset quando, OrigemDaTransicao origem = OrigemDaTransicao.Esteira)
    {
        if (Estado != EstadoDaIssueDaEsteira.Encerrada || PullRequest is not null)
            throw new TransicaoInvalidaException("Issue da esteira", Estado.ToString(), EstadoDaIssueDaEsteira.EmAndamento.ToString());
        (Estado, Motivo, AtualizadaEm, Origem) = (EstadoDaIssueDaEsteira.EmAndamento, null, quando, origem);
    }

    // O dono trocou a autorização (#452, AD-143): execução, worktree, estado e motivo continuam; só muda sob qual ela está. Quem chama
    // confere a cobertura, e o banco confere de novo.
    public void Transferir(AutorizacaoPrevia nova, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(nova);
        if (Estado == EstadoDaIssueDaEsteira.Entregue || (nova.Substitui != IdAutorizacao && !nova.EhPermanente) || nova.Alias != Alias || !nova.Vigente(quando) ||
            !nova.AdmiteIssue(Issue) || nova.Refazer.Contains(Issue))
            throw new InvalidOperationException($"A Issue #{Issue} não pode seguir sob a nova autorização.");
        IdAutorizacao = nova.Id;
    }

    private void Encerrar(EstadoDaIssueDaEsteira para, string? motivo, DateTimeOffset quando)
    {
        if (Estado is EstadoDaIssueDaEsteira.Entregue or EstadoDaIssueDaEsteira.Encerrada || Estado == para)
            throw new TransicaoInvalidaException("Issue da esteira", Estado.ToString(), para.ToString());
        (Estado, Motivo, AtualizadaEm, Origem) = (para, Execucao.TextoOpcional(motivo), quando, OrigemDaTransicao.Esteira);
    }
}
