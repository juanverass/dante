using Dante.Application.Comum;
using Dante.Domain.Catalogo;

namespace Dante.Application.Catalogo;

// Versões são imutáveis: a porta só adiciona e lê.
public interface IVersaoDaSkillRepository : IRepository<VersaoDaSkill>
{
    Task<IReadOnlyList<VersaoDaSkill>> ListarDaSkillAsync(Guid idSkill, CancellationToken cancellationToken = default);
}
