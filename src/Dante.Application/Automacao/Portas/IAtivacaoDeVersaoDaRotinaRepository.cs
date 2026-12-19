using Dante.Application.Comum;
using Dante.Domain.Automacao;

namespace Dante.Application.Automacao;

// Decisões de ativação: só acrescentadas, nunca alteradas.
public interface IAtivacaoDeVersaoDaRotinaRepository : IRepository<AtivacaoDeVersaoDaRotina>
{
    Task<IReadOnlyList<AtivacaoDeVersaoDaRotina>> ListarDaRotinaAsync(Guid idRotina,
        CancellationToken cancellationToken = default);
}
