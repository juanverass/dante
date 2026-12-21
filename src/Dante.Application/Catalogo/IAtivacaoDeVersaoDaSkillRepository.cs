using Dante.Application.Comum;
using Dante.Domain.Catalogo;

namespace Dante.Application.Catalogo;

// Decisões de ativação: só acrescentadas, nunca alteradas.
public interface IAtivacaoDeVersaoDaSkillRepository : IRepository<AtivacaoDeVersaoDaSkill>
{
    Task<IReadOnlyList<AtivacaoDeVersaoDaSkill>> ListarDaSkillAsync(Guid idSkill, CancellationToken cancellationToken = default);
}
