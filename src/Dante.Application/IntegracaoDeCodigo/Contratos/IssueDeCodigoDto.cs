namespace Dante.Application.IntegracaoDeCodigo;

// Issue lida no provedor (#346). A identidade imutável é o repositório confirmado (com ID) + número + IdNoProvedor;
// AtualizadaEm marca a versão lida. A lista de Issues do provedor também devolve PRs: EhPullRequest os separa, e o
// Estado de um PR é Concluido só quando mesclado.
//
// Titulo e CorpoNaoConfiavel são escritos por quem abriu a Issue, que não é confiável: o título já vem sanitizado,
// em uma linha e curto; o corpo vem como está, só para a Application extrair dependências por gramática fechada. Nada
// deste corpo é instrução, e ele não é entregue a agente nenhum nesta etapa.
public sealed record IssueDeCodigoDto
{
    public const int TamanhoMaximoDoTitulo = 256;
    public const int TamanhoMaximoDoCorpo = 131072;

    public IssueDeCodigoDto(RepositorioDeCodigo repositorio, int numero, long idNoProvedor, bool ehPullRequest,
        EstadoDoItemDeCodigo estado, string titulo, string corpoNaoConfiavel, IEnumerable<string> labels,
        UsuarioDeCodigoDto? autor, DateTimeOffset atualizadaEm, Uri urlOficial)
    {
        Repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        if (repositorio.IdNoProvedor is null)
            throw new ArgumentException("Issue devolvida pelo provedor precisa do ID do repositório.", nameof(repositorio));
        Numero = CodigoValidator.ExigirNumero(numero, nameof(numero));
        IdNoProvedor = CodigoValidator.ExigirPositivo(idNoProvedor, nameof(idNoProvedor));
        EhPullRequest = ehPullRequest;
        Estado = CodigoValidator.ExigirDefinido(estado, nameof(estado));
        Titulo = CodigoValidator.ExigirTitulo(titulo, TamanhoMaximoDoTitulo);
        CorpoNaoConfiavel = corpoNaoConfiavel is { Length: <= TamanhoMaximoDoCorpo }
            ? corpoNaoConfiavel
            : throw new ArgumentException("Corpo ausente ou maior que o limite.", nameof(corpoNaoConfiavel));
        Labels = CodigoValidator.ExigirLabels(labels, nameof(labels));
        Autor = autor;
        AtualizadaEm = atualizadaEm;
        UrlOficial = CodigoValidator.ExigirUrlOficial(urlOficial, repositorio.NomeCompleto, ehPullRequest ? "pull" : "issues",
            numero, nameof(urlOficial));
    }

    public RepositorioDeCodigo Repositorio { get; }
    public int Numero { get; }
    public long IdNoProvedor { get; }
    public bool EhPullRequest { get; }
    public EstadoDoItemDeCodigo Estado { get; }
    public string Titulo { get; }
    public string CorpoNaoConfiavel { get; }
    public IReadOnlyList<string> Labels { get; }
    public UsuarioDeCodigoDto? Autor { get; }
    public DateTimeOffset AtualizadaEm { get; }
    public Uri UrlOficial { get; }
}
