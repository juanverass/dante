using Dante.Application.Comum;
using Dante.Domain.Automacao;

namespace Dante.Application.Automacao;

public interface IRotinaRepository : IRepository<Rotina>
{
    // Inclui arquivadas: o nome nunca volta a ser usado.
    Task<Rotina?> ObterPorNomeAsync(string nome, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Rotina>> ListarAsync(bool incluirArquivadas, CancellationToken cancellationToken = default);
}
