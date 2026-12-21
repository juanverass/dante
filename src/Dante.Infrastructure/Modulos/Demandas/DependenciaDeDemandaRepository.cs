using Dante.Application.Demandas;
using Dante.Domain.Demandas;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Demandas;

public sealed class DependenciaDeDemandaRepository(OrquestracaoDbContext context)
    : Repository<DependenciaDeDemanda>(context), IDependenciaDeDemandaRepository
{
    // Toda leitura deste repositório traz a linha atual: o mesmo escopo pode atender várias operações. A leitura de uma
    // entidade (Repository.Atuais) é a que se altera; as listas (Repository.Listagem) são retratos sem rastreamento e não
    // desanexam a entidade que o chamador já leu para alterar.
    public override Task<DependenciaDeDemanda?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Atuais().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<IReadOnlyList<DependenciaDeDemanda>> ListarDoDonoAsync(string canal, long idDoDono,
        CancellationToken cancellationToken = default)
    {
        var doDono = Context.Set<Demanda>().Where(x => x.CanalDoDono == canal && x.IdDoDono == idDoDono).Select(x => x.Id);
        return await Listagem().Where(x => doDono.Contains(x.IdDemanda)).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DependenciaDeDemanda>> ListarDaDemandaAsync(Guid idDemanda,
        CancellationToken cancellationToken = default) =>
        await Listagem().Where(x => x.IdDemanda == idDemanda).ToListAsync(cancellationToken);
}
