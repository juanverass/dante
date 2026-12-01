namespace Dante.Application.IntegracaoDeCodigo;

// Limites de paginação da leitura de código (#346). Timeout, repetição só de GET com backoff e jitter, separação do 403
// de limite de taxa e espera máxima vêm da PoliticaDeConsultaDeCi (AD-76), aplicada pelo mesmo transporte. Parar no
// limite com mais páginas anunciadas é resultado incompleto, nunca "não há mais".
public sealed record PoliticaDeLeituraDeCodigo
{
    public static PoliticaDeLeituraDeCodigo Padrao { get; } = new();

    public int ItensPorPagina { get; init; } = 100;
    public int PaginasMaximasDeIssues { get; init; } = 10;
    public int PaginasMaximasDeEventos { get; init; } = 5;

    public PoliticaDeLeituraDeCodigo Validada() =>
        ItensPorPagina is >= 1 and <= 100 && PaginasMaximasDeIssues is >= 1 and <= 50 && PaginasMaximasDeEventos is >= 1 and <= 20
            ? this
            : throw new ArgumentOutOfRangeException(nameof(PoliticaDeLeituraDeCodigo),
                "Limites de paginação fora da faixa permitida.");
}
