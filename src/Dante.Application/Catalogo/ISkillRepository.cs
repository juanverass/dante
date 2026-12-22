using Dante.Application.Comum;
using Dante.Domain.Catalogo;

namespace Dante.Application.Catalogo;

public interface ISkillRepository : IRepository<Skill>
{
    Task<Skill?> ObterPorNomeAsync(string nome, CancellationToken cancellationToken = default);
    // O estado gravado agora, sem reaproveitar uma entidade já carregada neste escopo: a entrega confere a ativação a cada
    // lista e leitura, e uma instância rastreada guardaria o estado de antes de uma desativação feita em outro escopo.
    Task<Skill?> ObterEstadoGravadoPorNomeAsync(string nome, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Skill>> ListarAsync(CancellationToken cancellationToken = default);
}
