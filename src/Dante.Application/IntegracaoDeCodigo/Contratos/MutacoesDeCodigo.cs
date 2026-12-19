using System.Globalization;

namespace Dante.Application.IntegracaoDeCodigo;

// Operações de escrita no provedor de código (#350, Epic #334). Conjunto fechado: cada uma é uma ação protegida do
// gateway da AD-72 (CatalogoDeAcoes.DoProvedorDeCodigo) e pede ao provedor uma credencial com exatamente as permissões
// dela. Não existe operação genérica com caminho, método ou payload livres.
public enum OperacaoDeEscritaDeCodigo
{
    ReivindicarIssue,
    PublicarBranch,
    AbrirPullRequest,
    ComentarRevisao,
    EncaminharParaRevisao,
    DispararCi
}

// A aprovação que autoriza um comando: o ID do pedido no ledger e o hash do payload aprovado. O adapter confere, antes de
// qualquer rede, que o pedido existe, está EmExecucao, é desta operação, tem este hash e que o comando é exatamente o
// payload aprovado (IConferenciaDeMutacaoAutorizada). Um comando montado fora do gateway não passa.
public sealed record AutorizacaoDeMutacao
{
    public AutorizacaoDeMutacao(Guid idAprovacao, string hash)
    {
        IdAprovacao = idAprovacao != Guid.Empty ? idAprovacao : throw new ArgumentException("Aprovação obrigatória.", nameof(idAprovacao));
        Hash = CodigoValidator.ExigirHash(hash);
    }

    public Guid IdAprovacao { get; }
    public string Hash { get; }

    // Chave de idempotência gravada no que o provedor guarda (comentário): reconhece o efeito desta aprovação depois de
    // uma queda, sem confiar em texto de terceiros (só conta comentário da própria App).
    public string Marcador => $"<!-- dante:acao:{Hash} -->";
}

// Comando tipado de mutação. Parametros devolve exatamente os parâmetros do payload da ação (nomes e valores
// canônicos), para a conferência contra o aprovado.
public abstract record ComandoDeMutacaoDeCodigo
{
    private protected ComandoDeMutacaoDeCodigo(OperacaoDeEscritaDeCodigo operacao, RepositorioDeCodigo repositorio,
        AutorizacaoDeMutacao autorizacao)
    {
        Operacao = operacao;
        Repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        if (repositorio.IdNoProvedor is null)
            throw new ArgumentException("A mutação exige o repositório confirmado no provedor.", nameof(repositorio));
        Autorizacao = autorizacao ?? throw new ArgumentNullException(nameof(autorizacao));
    }

    public OperacaoDeEscritaDeCodigo Operacao { get; }
    public RepositorioDeCodigo Repositorio { get; }
    public AutorizacaoDeMutacao Autorizacao { get; }

    public abstract IReadOnlyDictionary<string, string> Parametros();

    private protected string IdDoRepositorio => Texto(Repositorio.IdNoProvedor!.Value);

    private protected static string Texto(long valor) => valor.ToString(CultureInfo.InvariantCulture);
}

// Claim: a Issue (número + ID) passa de Remover para Adicionar, e o D.A.N.T.E. comenta uma vez. Os fatos da seleção
// (base, política) vão no payload para a conferência; o adapter só confere as labels de novo antes de escrever.
public sealed record ReivindicacaoDeIssue : ComandoDeMutacaoDeCodigo
{
    public ReivindicacaoDeIssue(RepositorioDeCodigo repositorio, AutorizacaoDeMutacao autorizacao, int numero, long idDaIssue,
        string remover, string adicionar, string comentario, string branchDaBase, string shaDaBase, int versaoDaPolitica,
        string hashDaPolitica) : base(OperacaoDeEscritaDeCodigo.ReivindicarIssue, repositorio, autorizacao)
    {
        Numero = CodigoValidator.ExigirNumero(numero, nameof(numero));
        IdDaIssue = CodigoValidator.ExigirPositivo(idDaIssue, nameof(idDaIssue));
        Remover = CodigoValidator.ExigirLabels([remover], nameof(remover))[0];
        Adicionar = CodigoValidator.ExigirLabels([adicionar], nameof(adicionar))[0];
        // Só a transição do claim: a de revisão é de outra ação (#352).
        if (!TransicoesDeStatus.Permitida(Remover, Adicionar) || Remover != PoliticaDaEsteira.LabelPronta)
            throw new ArgumentException("Transição de status fora das definidas.", nameof(adicionar));
        Comentario = CodigoValidator.ExigirTextoLongo(comentario, 2000, nameof(comentario));
        BranchDaBase = CodigoValidator.ExigirBranch(branchDaBase, nameof(branchDaBase));
        ShaDaBase = CodigoValidator.ExigirSha(shaDaBase);
        VersaoDaPolitica = versaoDaPolitica >= 1 ? versaoDaPolitica : throw new ArgumentOutOfRangeException(nameof(versaoDaPolitica));
        HashDaPolitica = CodigoValidator.ExigirHash(hashDaPolitica);
    }

    public int Numero { get; }
    public long IdDaIssue { get; }
    public string Remover { get; }
    public string Adicionar { get; }
    public string Comentario { get; }
    public string BranchDaBase { get; }
    public string ShaDaBase { get; }
    public int VersaoDaPolitica { get; }
    public string HashDaPolitica { get; }

    public override IReadOnlyDictionary<string, string> Parametros() => new Dictionary<string, string>
    {
        ["adicionar"] = Adicionar,
        ["base_branch"] = BranchDaBase,
        ["base_sha"] = ShaDaBase,
        ["comentario"] = Comentario,
        ["issue"] = Texto(Numero),
        ["issue_id"] = Texto(IdDaIssue),
        ["politica_hash"] = HashDaPolitica,
        ["politica_versao"] = Texto(VersaoDaPolitica),
        ["remover"] = Remover,
        ["repositorio_id"] = IdDoRepositorio
    };
}

// Push de Commit para a branch Branch do provedor, criada agora ou já no mesmo commit. Base é o SHA da branch padrão
// lido no provedor no pedido; o adapter inspeciona de novo base..commit (ancestralidade, linearidade e contenção de
// caminhos) imediatamente antes do push.
public sealed record PublicacaoDeBranch : ComandoDeMutacaoDeCodigo
{
    public PublicacaoDeBranch(RepositorioDeCodigo repositorio, AutorizacaoDeMutacao autorizacao, int issue, string branch,
        string commit, string baseDoCommit, string branchDaBase, int commits, int arquivos)
        : base(OperacaoDeEscritaDeCodigo.PublicarBranch, repositorio, autorizacao)
    {
        Issue = CodigoValidator.ExigirNumero(issue, nameof(issue));
        Branch = CodigoValidator.ExigirBranchDoDante(branch);
        Commit = CodigoValidator.ExigirSha(commit);
        Base = CodigoValidator.ExigirSha(baseDoCommit);
        BranchDaBase = CodigoValidator.ExigirBranch(branchDaBase, nameof(branchDaBase));
        Commits = commits >= 1 ? commits : throw new ArgumentOutOfRangeException(nameof(commits));
        Arquivos = arquivos >= 1 ? arquivos : throw new ArgumentOutOfRangeException(nameof(arquivos));
    }

    public int Issue { get; }
    public string Branch { get; }
    public string Commit { get; }
    public string Base { get; }
    public string BranchDaBase { get; }
    public int Commits { get; }
    public int Arquivos { get; }

    public override IReadOnlyDictionary<string, string> Parametros() => new Dictionary<string, string>
    {
        ["arquivos"] = Texto(Arquivos),
        ["base"] = Base,
        ["base_branch"] = BranchDaBase,
        ["branch"] = Branch,
        ["commit"] = Commit,
        ["commits"] = Texto(Commits),
        ["issue"] = Texto(Issue),
        ["repositorio_id"] = IdDoRepositorio
    };
}

// PR de Branch (no mesmo repositório) para BranchDaBase, com o head esperado. Uma PR já aberta da mesma branch, no mesmo
// head e para a mesma base, é o efeito desta (idempotência por branch de origem).
public sealed record AberturaDePullRequest : ComandoDeMutacaoDeCodigo
{
    public AberturaDePullRequest(RepositorioDeCodigo repositorio, AutorizacaoDeMutacao autorizacao, int issue, long idDaIssue,
        string branch, string commit, string branchDaBase, string titulo, string corpo)
        : base(OperacaoDeEscritaDeCodigo.AbrirPullRequest, repositorio, autorizacao)
    {
        Issue = CodigoValidator.ExigirNumero(issue, nameof(issue));
        IdDaIssue = CodigoValidator.ExigirPositivo(idDaIssue, nameof(idDaIssue));
        Branch = CodigoValidator.ExigirBranchDoDante(branch);
        Commit = CodigoValidator.ExigirSha(commit);
        BranchDaBase = CodigoValidator.ExigirBranch(branchDaBase, nameof(branchDaBase));
        Titulo = CodigoValidator.ExigirTitulo(titulo, IssueDeCodigoDto.TamanhoMaximoDoTitulo);
        Corpo = CodigoValidator.ExigirTextoLongo(corpo, 4000, nameof(corpo));
    }

    public int Issue { get; }
    public long IdDaIssue { get; }
    public string Branch { get; }
    public string Commit { get; }
    public string BranchDaBase { get; }
    public string Titulo { get; }
    public string Corpo { get; }

    // O resultado gravado quando esta aprovação criou a PR (#417, AD-132), comprovado pelo próprio GitHub: a resposta da criação aponta
    // a PR relida, ou, com a resposta perdida, a PR foi criada pela própria App; o marcador no corpo, editável, nunca basta sozinho, e a
    // recusa explícita da criação nunca grava este texto. Só ele prova autoria: a PR que já existia ("Já aplicada: …") pode ser de outra
    // via. O texto é distinto do que a abertura gravava antes da AD-132 ("PR #n aberta de … para …, sem merge."), gravado sem prova de
    // criação: o registro antigo continua legível (começa por "PR #n"), mas não prova autoria.
    public static string ResultadoDaCriacao(int numero, string branch, string branchDaBase) =>
        $"PR #{CodigoValidator.ExigirNumero(numero, nameof(numero))} criada por esta aprovação (criação comprovada pelo GitHub), " +
        $"de {branch} para {branchDaBase}, sem merge.";

    public override IReadOnlyDictionary<string, string> Parametros() => new Dictionary<string, string>
    {
        ["base_branch"] = BranchDaBase,
        ["branch"] = Branch,
        ["commit"] = Commit,
        ["corpo"] = Corpo,
        ["issue"] = Texto(Issue),
        ["issue_id"] = Texto(IdDaIssue),
        ["repositorio_id"] = IdDoRepositorio,
        ["titulo"] = Titulo
    };
}

// Comentário de revisão na PR (número + ID) cujo head ainda é o revisado.
public sealed record ComentarioDeRevisao : ComandoDeMutacaoDeCodigo
{
    public ComentarioDeRevisao(RepositorioDeCodigo repositorio, AutorizacaoDeMutacao autorizacao, int pullRequest,
        long idDoPullRequest, string head, string corpo)
        : base(OperacaoDeEscritaDeCodigo.ComentarRevisao, repositorio, autorizacao)
    {
        PullRequest = CodigoValidator.ExigirNumero(pullRequest, nameof(pullRequest));
        IdDoPullRequest = CodigoValidator.ExigirPositivo(idDoPullRequest, nameof(idDoPullRequest));
        Head = CodigoValidator.ExigirSha(head);
        Corpo = CodigoValidator.ExigirTextoLongo(corpo, 8000, nameof(corpo));
    }

    public int PullRequest { get; }
    public long IdDoPullRequest { get; }
    public string Head { get; }
    public string Corpo { get; }

    public override IReadOnlyDictionary<string, string> Parametros() => new Dictionary<string, string>
    {
        ["corpo"] = Corpo,
        ["head"] = Head,
        ["pull_request"] = Texto(PullRequest),
        ["pull_request_id"] = Texto(IdDoPullRequest),
        ["repositorio_id"] = IdDoRepositorio
    };
}

// Encaminhamento para revisão (#352): a Issue (número + ID) passa de Remover (status:in-progress) para Adicionar
// (status:review), presa à PR (número + ID) e ao head lidos no pedido, e o D.A.N.T.E. comenta uma vez. O adapter relê a
// PR (aberta, mesmo ID, mesmo head) e as labels antes de escrever.
public sealed record EncaminhamentoParaRevisao : ComandoDeMutacaoDeCodigo
{
    public EncaminhamentoParaRevisao(RepositorioDeCodigo repositorio, AutorizacaoDeMutacao autorizacao, int issue,
        long idDaIssue, int pullRequest, long idDoPullRequest, string head, string remover, string adicionar,
        string comentario) : base(OperacaoDeEscritaDeCodigo.EncaminharParaRevisao, repositorio, autorizacao)
    {
        Issue = CodigoValidator.ExigirNumero(issue, nameof(issue));
        IdDaIssue = CodigoValidator.ExigirPositivo(idDaIssue, nameof(idDaIssue));
        PullRequest = CodigoValidator.ExigirNumero(pullRequest, nameof(pullRequest));
        IdDoPullRequest = CodigoValidator.ExigirPositivo(idDoPullRequest, nameof(idDoPullRequest));
        Head = CodigoValidator.ExigirSha(head);
        Remover = CodigoValidator.ExigirLabels([remover], nameof(remover))[0];
        Adicionar = CodigoValidator.ExigirLabels([adicionar], nameof(adicionar))[0];
        if (!TransicoesDeStatus.Permitida(Remover, Adicionar) || Remover != TransicoesDeStatus.EmAndamento)
            throw new ArgumentException("Transição de status fora das definidas.", nameof(adicionar));
        Comentario = CodigoValidator.ExigirTextoLongo(comentario, 2000, nameof(comentario));
    }

    public int Issue { get; }
    public long IdDaIssue { get; }
    public int PullRequest { get; }
    public long IdDoPullRequest { get; }
    public string Head { get; }
    public string Remover { get; }
    public string Adicionar { get; }
    public string Comentario { get; }

    public override IReadOnlyDictionary<string, string> Parametros() => new Dictionary<string, string>
    {
        ["adicionar"] = Adicionar,
        ["comentario"] = Comentario,
        ["head"] = Head,
        ["issue"] = Texto(Issue),
        ["issue_id"] = Texto(IdDaIssue),
        ["pull_request"] = Texto(PullRequest),
        ["pull_request_id"] = Texto(IdDoPullRequest),
        ["remover"] = Remover,
        ["repositorio_id"] = IdDoRepositorio
    };
}

// Disparo do CI manual (#417, AD-132): o workflow declarado no host, na branch da PR (número + ID) do próprio D.A.N.T.E., só enquanto o
// head é o do pedido. O adapter relê a PR e as execuções do workflow nesse head antes de disparar: com uma execução lá, nada é disparado.
public sealed record DisparoDeCiDoPullRequest : ComandoDeMutacaoDeCodigo
{
    public DisparoDeCiDoPullRequest(RepositorioDeCodigo repositorio, AutorizacaoDeMutacao autorizacao, int pullRequest,
        long idDoPullRequest, string branch, string head, string workflow)
        : base(OperacaoDeEscritaDeCodigo.DispararCi, repositorio, autorizacao)
    {
        PullRequest = CodigoValidator.ExigirNumero(pullRequest, nameof(pullRequest));
        IdDoPullRequest = CodigoValidator.ExigirPositivo(idDoPullRequest, nameof(idDoPullRequest));
        Branch = CodigoValidator.ExigirBranchDoDante(branch);
        Head = CodigoValidator.ExigirSha(head);
        Workflow = IntegracaoDeCi.CiValidator.ExigirArquivoDeWorkflow(workflow);
    }

    public int PullRequest { get; }
    public long IdDoPullRequest { get; }
    public string Branch { get; }
    public string Head { get; }
    public string Workflow { get; }

    public override IReadOnlyDictionary<string, string> Parametros() => new Dictionary<string, string>
    {
        ["branch"] = Branch,
        ["head"] = Head,
        ["pull_request"] = Texto(PullRequest),
        ["pull_request_id"] = Texto(IdDoPullRequest),
        ["repositorio_id"] = IdDoRepositorio,
        ["workflow"] = Workflow
    };
}

// O que a mutação de fato fez, conferido no provedor depois da escrita (ou da falha):
//   Aplicada     a escrita foi feita agora e o estado relido é o pedido
//   JaAplicada   o estado pedido já existia (efeito desta mesma aprovação ou equivalente); nada foi escrito
//   Recusada     nada mudou: conferência, permissão, conflito ou falha antes da escrita, ou estado relido sem efeito
//   Incerta      a escrita pode ter tido efeito e a releitura não comprovou nem um nem outro; nunca é repetida
public abstract record DesfechoDaMutacaoDeCodigo
{
    private DesfechoDaMutacaoDeCodigo()
    {
    }

    public sealed record Aplicada(string Detalhe) : DesfechoDaMutacaoDeCodigo;

    public sealed record JaAplicada(string Detalhe) : DesfechoDaMutacaoDeCodigo;

    public sealed record Recusada(MotivoDaFalhaDeCodigo? Motivo, string Mensagem) : DesfechoDaMutacaoDeCodigo;

    public sealed record Incerta(string Mensagem, string? EstadoObservado) : DesfechoDaMutacaoDeCodigo;
}

// Transições de status que uma mutação pode fazer (backlog.md): o claim (ready → in-progress, #350) e o encaminhamento
// para revisão (in-progress → review, #352), cada uma só pela própria ação. Qualquer outra é recusada.
public static class TransicoesDeStatus
{
    public const string EmAndamento = "status:in-progress";
    public const string EmRevisao = "status:review";

    public static bool Permitida(string de, string para) =>
        (de == PoliticaDaEsteira.LabelPronta && para == EmAndamento) || (de == EmAndamento && para == EmRevisao);
}

// O que o D.A.N.T.E. encontrou ao inspecionar localmente uma branch para publicação (#350): o commit dela, quantos
// commits e arquivos há desde a base, e a primeira violação de contenção (nula quando pode publicar).
public sealed record InspecaoDePublicacaoDto(string Commit, string Base, int Commits, int Arquivos, string? Violacao);
