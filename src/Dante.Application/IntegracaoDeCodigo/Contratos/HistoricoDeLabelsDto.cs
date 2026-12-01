namespace Dante.Application.IntegracaoDeCodigo;

// Eventos de label de uma Issue, em ordem cronológica. Completo é falso quando a paginação parou no limite: sem o
// histórico inteiro não se sabe quem aplicou a label por último.
public sealed record HistoricoDeLabelsDto
{
    public required int NumeroDaIssue { get; init; }
    public required bool Completo { get; init; }
    public IReadOnlyList<EventoDeLabelDto> Eventos { get; init; } = [];
}
