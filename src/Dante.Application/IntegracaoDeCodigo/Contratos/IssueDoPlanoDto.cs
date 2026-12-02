namespace Dante.Application.IntegracaoDeCodigo;

// A Issue do plano com a identidade imutável da AD-80 (repositório confirmado, ID, versão lida, branch e SHA base do
// GitHub, versão e hash da política). Titulo já sanitizado pela seleção: dado para exibição, nunca instrução.
public sealed record IssueDoPlanoDto(IdentidadeDaCandidata Identidade, string Titulo, Uri UrlOficial,
    IReadOnlyList<string> Labels, IReadOnlyList<int> Dependencias, IReadOnlyList<UsuarioDeCodigoDto> AutorizadaPor);
