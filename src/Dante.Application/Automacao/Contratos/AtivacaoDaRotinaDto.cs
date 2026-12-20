namespace Dante.Application.Automacao;

public sealed record AtivacaoDaRotinaDto(int NumeroDaVersao, string HashAprovado, long IdDoAutor, DateTimeOffset Em);
