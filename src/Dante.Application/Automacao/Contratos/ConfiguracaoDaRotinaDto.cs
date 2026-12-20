using Dante.Domain.Automacao;

namespace Dante.Application.Automacao;

// Entrada de uma versão de rotina. O gatilho já chega estruturado (GatilhoDaRotina): texto livre nunca vira agenda.
public sealed record ConfiguracaoDaRotinaDto
{
    public Guid IdProjetoOperacional { get; init; }
    public TipoDeDestinatario TipoDoDestinatario { get; init; }
    public Guid IdDestinatario { get; init; }
    public string TituloDaDemanda { get; init; } = "";
    public string InstrucoesDaDemanda { get; init; } = "";
    public required GatilhoDaRotina Gatilho { get; init; }
    public int ExecucoesPorDia { get; init; }
    public int CustoEmVagas { get; init; } = 1;
    public DateTimeOffset? ValidaAte { get; init; }
    public PoliticaDeAtraso PoliticaDeAtraso { get; init; }
}
