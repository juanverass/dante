namespace Dante.Application.IntegracaoDeCodigo;

// PR lido agora no provedor (#346): head e base com SHA completo, como o provedor os informa no momento da leitura.
// Repositorio é o de destino (base), confirmado por nome e ID; DeFork diz que o head vem de outro repositório (ou de um
// fork apagado). Titulo vem sanitizado; o corpo do PR não é lido.
public sealed record PullRequestDeCodigoDto
{
    public PullRequestDeCodigoDto(RepositorioDeCodigo repositorio, int numero, long idNoProvedor,
        EstadoDoPullRequestDeCodigo estado, bool rascunho, string shaDoHead, string branchDoHead, bool deFork,
        string shaDaBase, string branchDaBase, string titulo, IEnumerable<string> labels, UsuarioDeCodigoDto? autor,
        DateTimeOffset atualizadoEm, Uri urlOficial)
    {
        Repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        if (repositorio.IdNoProvedor is null)
            throw new ArgumentException("PR devolvido pelo provedor precisa do ID do repositório.", nameof(repositorio));
        Numero = CodigoValidator.ExigirNumero(numero, nameof(numero));
        IdNoProvedor = CodigoValidator.ExigirPositivo(idNoProvedor, nameof(idNoProvedor));
        Estado = CodigoValidator.ExigirDefinido(estado, nameof(estado));
        Rascunho = rascunho;
        ShaDoHead = CodigoValidator.ExigirSha(shaDoHead);
        BranchDoHead = CodigoValidator.ExigirBranch(branchDoHead, nameof(branchDoHead));
        DeFork = deFork;
        ShaDaBase = CodigoValidator.ExigirSha(shaDaBase);
        BranchDaBase = CodigoValidator.ExigirBranch(branchDaBase, nameof(branchDaBase));
        Titulo = CodigoValidator.ExigirTitulo(titulo, IssueDeCodigoDto.TamanhoMaximoDoTitulo);
        Labels = CodigoValidator.ExigirLabels(labels, nameof(labels));
        Autor = autor;
        AtualizadoEm = atualizadoEm;
        UrlOficial = CodigoValidator.ExigirUrlOficial(urlOficial, repositorio.NomeCompleto, "pull", numero, nameof(urlOficial));
    }

    public RepositorioDeCodigo Repositorio { get; }
    public int Numero { get; }
    public long IdNoProvedor { get; }
    public EstadoDoPullRequestDeCodigo Estado { get; }
    public bool Rascunho { get; }
    public string ShaDoHead { get; }
    public string BranchDoHead { get; }
    public bool DeFork { get; }
    public string ShaDaBase { get; }
    public string BranchDaBase { get; }
    public string Titulo { get; }
    public IReadOnlyList<string> Labels { get; }
    public UsuarioDeCodigoDto? Autor { get; }
    public DateTimeOffset AtualizadoEm { get; }
    public Uri UrlOficial { get; }
}
