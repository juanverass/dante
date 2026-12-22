using Dante.Application.Demandas;
using Dante.Domain.Demandas;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Demandas;

public sealed class ProjetoOperacionalRepository(OrquestracaoDbContext context)
    : Repository<ProjetoOperacional>(context), IProjetoOperacionalRepository
{
    // Toda leitura deste repositório traz a linha atual: o mesmo escopo pode atender várias operações. A leitura de uma
    // entidade (Repository.Atuais) é a que se altera; as listas (Repository.Listagem) são retratos sem rastreamento e não
    // desanexam a entidade que o chamador já leu para alterar.
    public override Task<ProjetoOperacional?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Atuais().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

    public Task<ProjetoOperacional?> ObterPorChaveAsync(string chave, CancellationToken cancellationToken = default) =>
        Atuais().SingleOrDefaultAsync(x => x.Chave == chave, cancellationToken);

    public async Task<IReadOnlyList<ProjetoOperacional>> ListarDoDonoAsync(string canal, long idDoDono,
        bool incluirArquivados, CancellationToken cancellationToken = default) =>
        await Listagem().Where(x => x.CanalDoDono == canal && x.IdDoDono == idDoDono &&
                (incluirArquivados || x.Estado != EstadoDoProjetoOperacional.Arquivado))
            .OrderBy(x => x.Chave).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ProjetoOperacional>> ListarPorIdsAsync(IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default) =>
        await Listagem().Where(x => ids.Contains(x.Id)).ToListAsync(cancellationToken);

    public Task<int> ContarDemandasAbertasAsync(Guid idProjeto, CancellationToken cancellationToken = default) =>
        Context.Set<Demanda>().CountAsync(x => x.IdProjeto == idProjeto &&
            x.Estado != EstadoDaDemanda.Concluida && x.Estado != EstadoDaDemanda.Cancelada, cancellationToken);
}
