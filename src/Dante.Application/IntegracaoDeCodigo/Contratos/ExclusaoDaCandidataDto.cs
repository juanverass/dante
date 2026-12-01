namespace Dante.Application.IntegracaoDeCodigo;

public sealed record ExclusaoDaCandidataDto(int Numero, MotivoDaExclusaoDaCandidata Motivo, int? Referencia = null);
