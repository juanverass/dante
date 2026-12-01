namespace Dante.Application.IntegracaoDeCodigo;

// Issue que passou em todos os gates da política no momento da leitura. Titulo é dado sanitizado para exibição, nunca
// instrução. Dependencias são os números (todos concluídos); AutorizadaPor são os autores humanos da última aplicação
// de cada label de autorização.
public sealed record CandidataDaEsteiraDto
{
    public required IdentidadeDaCandidata Identidade { get; init; }
    public required string Titulo { get; init; }
    public required Uri UrlOficial { get; init; }
    public IReadOnlyList<string> Labels { get; init; } = [];
    public IReadOnlyList<int> Dependencias { get; init; } = [];
    public IReadOnlyList<UsuarioDeCodigoDto> AutorizadaPor { get; init; } = [];
}
