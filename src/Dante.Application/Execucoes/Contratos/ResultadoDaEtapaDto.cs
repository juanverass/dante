using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// EstadoFinal: Concluida, Falhou ou Cancelada. Erro é o texto já seguro para o ledger (sem saída de processo).
// Demanda (#406, AD-108): a entrega do agente para a demanda da execução, gravada com a conclusão da etapa, na mesma
// transação sob posse. Só vale numa etapa Concluida de execução raiz ligada a uma demanda.
public sealed record ResultadoDaEtapaDto(EstadoDaEtapa EstadoFinal, int? CodigoDeSaida = null, string? Erro = null,
    Dante.Application.Demandas.EntregaDaDemandaDto? Demanda = null);

// A conclusão gravada da etapa com o estado em que a execução ficou na mesma transação (#426, AD-125): a etapa Concluida não diz se a
// execução terminou, passou a esperar um pedido (AguardandoAprovacao) ou voltou à fila para uma etapa nova (Pendente).
public sealed record ConclusaoDaEtapaDto(EstadoDaEtapa EstadoDaEtapa, EstadoDaExecucao EstadoDaExecucao);
