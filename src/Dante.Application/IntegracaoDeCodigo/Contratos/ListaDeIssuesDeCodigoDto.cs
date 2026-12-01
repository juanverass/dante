namespace Dante.Application.IntegracaoDeCodigo;

// Issues abertas lidas de uma vez, em ordem do provedor e sem repetição por número. Completo é falso quando a paginação
// parou no limite da política com mais páginas anunciadas: quem decide não escolhe nada sobre uma lista incompleta.
public sealed record ListaDeIssuesDeCodigoDto
{
    public required RepositorioDeCodigo Repositorio { get; init; }
    public required bool Completo { get; init; }
    public required DateTimeOffset ObtidaEm { get; init; }
    public IReadOnlyList<IssueDeCodigoDto> Itens { get; init; } = [];
}
