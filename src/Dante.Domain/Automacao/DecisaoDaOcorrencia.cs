namespace Dante.Domain.Automacao;

// Resultado puro de AgendaDaRotina.Decidir (AD-118). Disparar: criar uma execução agora. Proxima: a ocorrência seguinte;
// nula com Encerrada = a validade terminou; nula sem Encerrada = gatilho contínuo que disparou agora, cuja próxima
// depende do fim dessa execução.
public sealed record DecisaoDaOcorrencia(bool Disparar, DateTimeOffset? Proxima, bool Encerrada = false);
