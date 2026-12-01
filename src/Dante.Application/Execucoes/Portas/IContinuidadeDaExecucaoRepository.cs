using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Estado durável da continuidade por cota de um Roteiro (#344): um por execução, alterado só sob posse do trabalho.
public interface IContinuidadeDaExecucaoRepository : IRepository<ContinuidadeDaExecucao>
{
    Task<ContinuidadeDaExecucao?> ObterDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default);
}
