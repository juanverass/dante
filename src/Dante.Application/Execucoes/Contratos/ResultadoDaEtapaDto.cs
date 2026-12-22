using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// EstadoFinal: Concluida, Falhou ou Cancelada. Erro é o texto já seguro para o ledger (sem saída de processo).
// Demanda (#406, AD-108): a entrega do agente para a demanda da execução, gravada com a conclusão da etapa, na mesma
// transação sob posse. Só vale numa etapa Concluida de execução raiz ligada a uma demanda.
public sealed record ResultadoDaEtapaDto(EstadoDaEtapa EstadoFinal, int? CodigoDeSaida = null, string? Erro = null,
    Dante.Application.Demandas.EntregaDaDemandaDto? Demanda = null);
