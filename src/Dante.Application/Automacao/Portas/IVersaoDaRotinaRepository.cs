using Dante.Application.Comum;
using Dante.Domain.Automacao;

namespace Dante.Application.Automacao;

// Versões são imutáveis: a porta só adiciona e lê.
public interface IVersaoDaRotinaRepository : IRepository<VersaoDaRotina>
{
    Task<IReadOnlyList<VersaoDaRotina>> ListarDaRotinaAsync(Guid idRotina, CancellationToken cancellationToken = default);
}
