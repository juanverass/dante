using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Issues assumidas pela esteira (#369, AD-97).
public interface IIssueDaEsteiraRepository : IRepository<IssueDaEsteira>
{
    Task<IssueDaEsteira?> ObterDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IssueDaEsteira>> ListarDaAutorizacaoAsync(Guid idAutorizacao, CancellationToken cancellationToken = default);

    // Da autorização e de todas as que ela substituiu, direta ou indiretamente (#452, AD-143).
    Task<IReadOnlyList<IssueDaEsteira>> ListarDaCadeiaAsync(Guid idAutorizacao, CancellationToken cancellationToken = default);

    // Em andamento, de qualquer autorização (inclusive pausada ou revogada: a execução em curso ainda precisa ser encerrada).
    Task<IReadOnlyList<IssueDaEsteira>> ListarEmAndamentoAsync(CancellationToken cancellationToken = default);
}
