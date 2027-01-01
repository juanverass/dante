using System.Text.RegularExpressions;
using Dante.Domain.Agentes;
using Dante.Domain.Comum;

namespace Dante.Domain.Execucoes;

public enum TipoDeMarcoDaEsteira
{
    // A esteira deste Worker começou a rodar (Boot): a partir daqui o tempo é medido.
    WorkerIniciado,
    // Sinal periódico do mesmo Boot: sem ele, o tempo depois do último sinal é indisponível, nunca ocioso.
    WorkerAtivo,
    // A esteira parou pelo encerramento do Worker.
    WorkerEncerrado,
    // Vagas de sessão de um provedor neste Boot (Valor): a capacidade de cada intervalo, não a atual aplicada ao passado.
    Capacidade,
    // O motivo da seleção de um projeto mudou: por que nenhuma Issue nova foi assumida, ou Nenhum quando uma foi.
    MotivoDaSelecao,
    // O motivo da espera de uma Issue em andamento mudou (credencial, cota, vaga, disco), ou Nenhum quando ela deixou de esperar.
    EsperaDaIssue,
    // A Issue da esteira mudou de estado (De nulo: assumida).
    IssueTransitou,
    // O CI confirmou verde no head publicado da PR, uma vez por head.
    CiVerde
}

// Por que uma vaga ficou ociosa. Nenhum: a seleção assumiu uma Issue, ou a Issue não espera vaga.
public enum MotivoDaOciosidade
{
    Nenhum,
    // A seleção terminou sem Issue elegível.
    SemIssueElegivel,
    // Havia candidata, mas nenhuma pôde virar tarefa (descrição de quem não autoriza, longa demais, mudou na leitura).
    CandidataRecusada,
    LimiteDaAutorizacao,
    PoliticaDoProjeto,
    FreioDeFalhas,
    SemValidacao,
    // A seleção não foi concluída (provedor de código indisponível, limite de leitura).
    SelecaoIndisponivel,
    // O projeto não tem autorização em vigor.
    SemAutorizacao,
    // Todas as vagas da autorização, da conta ou do projeto estão ocupadas.
    Vaga,
    Disco,
    Cota,
    Credencial,
    // Capacidade, confinamento ou outro gate do plano recusou o grupo; não é cota.
    PlanoRecusado,
    GrupoIndisponivel,
    Outro,
    // Causas fechadas da seleção sem candidata (ExplicacaoDaSelecao), sem texto de Issue: a candidata pronta espera outra Issue,
    DependenciaPendente,
    // as labels não permitem,
    MarcacoesImpeditivas,
    // a autorização humana nas labels não está comprovada (inclusive label aplicada por um app),
    SemAutorizacaoHumana,
    // a Issue pronta já teve a vez,
    JaTeveAVez,
    // as Issues da autorização estão paradas à espera de uma pessoa,
    IssuesParadas,
    // ou encerradas sem entrega,
    IssuesEncerradas,
    // não foram avaliadas nesta leitura,
    NaoAvaliadas,
    // ou têm a seção de dependências inválida.
    DependenciaInvalida,
    // Só no relatório: o trabalho elegível espera outro provedor.
    OutroProvedor,
    // Só no relatório: nenhum motivo registrado no instante.
    SemMotivoRegistrado,
    // Só no relatório: a vaga livre está reservada para pedidos de pessoas, e o contínuo não a usa (ReservaParaPessoas da conta).
    ReservaParaPessoas
}

// Quem fez a Issue voltar ao andamento.
public enum OrigemDaTransicao
{
    Esteira,
    Pessoa,
    TrocaDeAutorizacao
}

// Marco da operação contínua (#478, AD-153): o que o relatório de produtividade precisa e o ledger não guardava, gravado no banco e só
// acrescentado (o trigger recusa UPDATE e DELETE). Só a mudança é gravada, nunca cada volta. Dados são só identificadores, estados e
// motivos enumerados: nunca texto de Issue, diff, saída de build ou credencial.
public sealed partial class MarcoDaEsteira : EntidadeBase
{
    public const int TamanhoMaximoDoAlias = ReservaDeWorktree.TamanhoMaximoDoAlias;

    private MarcoDaEsteira()
    {
    }

    private MarcoDaEsteira(TipoDeMarcoDaEsteira tipo, DateTimeOffset quando)
    {
        if (!Enum.IsDefined(tipo)) throw new ArgumentOutOfRangeException(nameof(tipo));
        (Tipo, Quando) = (tipo, quando.ToUniversalTime());
    }

    public TipoDeMarcoDaEsteira Tipo { get; private set; }
    public DateTimeOffset Quando { get; private set; }
    public Guid? Boot { get; private set; }
    public string? Alias { get; private set; }
    public Guid? IdAutorizacao { get; private set; }
    public Guid? IdIssueDaEsteira { get; private set; }
    public int? Issue { get; private set; }
    public int? PullRequest { get; private set; }
    // Provedores a que o marco se aplica, um bit por AgentKind; nulo é todos.
    public int? Provedores { get; private set; }
    public MotivoDaOciosidade? Motivo { get; private set; }
    // Havia Issue elegível que uma vaga apta poderia ter assumido.
    public bool? ComTrabalho { get; private set; }
    public EstadoDaIssueDaEsteira? De { get; private set; }
    public EstadoDaIssueDaEsteira? Para { get; private set; }
    public OrigemDaTransicao? Origem { get; private set; }
    public int? Valor { get; private set; }
    // Na capacidade: das vagas (Valor), quantas a conta reserva para pedidos de pessoas neste Boot; o contínuo não as usa.
    public int? Reserva { get; private set; }
    // SHA do head (40 ou 64 hexadecimais), só no CiVerde.
    public string? Head { get; private set; }

    public static MarcoDaEsteira Inicio(Guid boot, DateTimeOffset quando) => DoBoot(TipoDeMarcoDaEsteira.WorkerIniciado, boot, quando);

    public static MarcoDaEsteira Presenca(Guid boot, DateTimeOffset quando) => DoBoot(TipoDeMarcoDaEsteira.WorkerAtivo, boot, quando);

    public static MarcoDaEsteira Fim(Guid boot, DateTimeOffset quando) => DoBoot(TipoDeMarcoDaEsteira.WorkerEncerrado, boot, quando);

    public static MarcoDaEsteira Capacidade(Guid boot, AgentKind provedor, int vagas, DateTimeOffset quando, int reserva = 0)
    {
        if (vagas < 0) throw new ArgumentOutOfRangeException(nameof(vagas));
        if (reserva < 0 || reserva > vagas) throw new ArgumentOutOfRangeException(nameof(reserva));
        var marco = DoBoot(TipoDeMarcoDaEsteira.Capacidade, boot, quando);
        (marco.Provedores, marco.Valor, marco.Reserva) = (Bit(provedor), vagas, reserva);
        return marco;
    }

    public static MarcoDaEsteira Selecao(string alias, Guid? idAutorizacao, MotivoDaOciosidade motivo, bool comTrabalho,
        IReadOnlyCollection<AgentKind>? provedores, DateTimeOffset quando)
    {
        if (string.IsNullOrWhiteSpace(alias) || alias.Length > TamanhoMaximoDoAlias) throw new ArgumentException("Alias inválido.", nameof(alias));
        if (!Enum.IsDefined(motivo) || motivo >= MotivoDaOciosidade.OutroProvedor) throw new ArgumentOutOfRangeException(nameof(motivo));
        return new(TipoDeMarcoDaEsteira.MotivoDaSelecao, quando)
        {
            Alias = alias, IdAutorizacao = idAutorizacao, Motivo = motivo, ComTrabalho = motivo != MotivoDaOciosidade.Nenhum && comTrabalho,
            Provedores = Bits(provedores)
        };
    }

    public static MarcoDaEsteira Espera(IssueDaEsteira issue, MotivoDaOciosidade motivo, AgentKind? provedor, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(issue);
        if (!Enum.IsDefined(motivo) || motivo >= MotivoDaOciosidade.OutroProvedor) throw new ArgumentOutOfRangeException(nameof(motivo));
        var marco = DaIssue(TipoDeMarcoDaEsteira.EsperaDaIssue, issue, quando);
        (marco.Motivo, marco.ComTrabalho, marco.Provedores) = (motivo, motivo != MotivoDaOciosidade.Nenhum,
            provedor is { } p ? Bit(p) : null);
        return marco;
    }

    // A espera pelos provedores aptos ao trabalho da Issue (o da etapa que espera ou os do grupo dela), mesmo quando o impedimento é
    // genérico (sessões do projeto, worktrees, disco): só as vagas deles ficam ociosas com trabalho. Sem nenhum conhecido, a espera não
    // torna apta a vaga de ninguém.
    public static MarcoDaEsteira EsperaDosProvedores(IssueDaEsteira issue, MotivoDaOciosidade motivo, IReadOnlyCollection<AgentKind> provedores,
        DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(provedores);
        var marco = Espera(issue, motivo, null, quando);
        (marco.ComTrabalho, marco.Provedores) = (motivo != MotivoDaOciosidade.Nenhum && provedores.Count > 0, Bits(provedores));
        return marco;
    }

    public static MarcoDaEsteira Transicao(IssueDaEsteira issue, EstadoDaIssueDaEsteira? de, EstadoDaIssueDaEsteira para,
        OrigemDaTransicao origem, DateTimeOffset quando)
    {
        var marco = DaIssue(TipoDeMarcoDaEsteira.IssueTransitou, issue, quando);
        (marco.De, marco.Para, marco.Origem, marco.PullRequest) = (de, para, origem, issue.PullRequest);
        return marco;
    }

    public static MarcoDaEsteira CiVerde(IssueDaEsteira issue, int pullRequest, string head, DateTimeOffset quando)
    {
        if (pullRequest < 1) throw new ArgumentOutOfRangeException(nameof(pullRequest));
        if (head is null || !Sha().IsMatch(head)) throw new ArgumentException("Head inválido.", nameof(head));
        var marco = DaIssue(TipoDeMarcoDaEsteira.CiVerde, issue, quando);
        (marco.PullRequest, marco.Head) = (pullRequest, head.ToLowerInvariant());
        return marco;
    }

    // Vale para o provedor: nulo é todos.
    public bool AplicaSe(AgentKind provedor) => Provedores is not { } bits || (bits & Bit(provedor)) != 0;

    public static int Bit(AgentKind provedor) => 1 << (int)provedor;

    private static int? Bits(IReadOnlyCollection<AgentKind>? provedores) =>
        provedores is null || provedores.Count == 0 ? null : provedores.Aggregate(0, (bits, p) => bits | Bit(p));

    private static MarcoDaEsteira DoBoot(TipoDeMarcoDaEsteira tipo, Guid boot, DateTimeOffset quando)
    {
        if (boot == Guid.Empty) throw new ArgumentException("Boot inválido.", nameof(boot));
        return new(tipo, quando) { Boot = boot };
    }

    private static MarcoDaEsteira DaIssue(TipoDeMarcoDaEsteira tipo, IssueDaEsteira issue, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(issue);
        return new(tipo, quando) { Alias = issue.Alias, IdAutorizacao = issue.IdAutorizacao, IdIssueDaEsteira = issue.Id, Issue = issue.Issue };
    }

    [GeneratedRegex("^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha();
}
