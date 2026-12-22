namespace Dante.Application.Conectores;

// Motivo preenchido: o catálogo inteiro foi recusado e a lista vem vazia.
public sealed record EstadoDosConectoresDto(IReadOnlyList<EstadoDoConectorDto> Conectores, string? Motivo = null);
