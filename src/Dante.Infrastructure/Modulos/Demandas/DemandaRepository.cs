using Dante.Application.Demandas;
using Dante.Domain.Demandas;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Demandas;

public sealed class DemandaRepository(OrquestracaoDbContext context) : Repository<Demanda>(context), IDemandaRepository
{
    // Toda leitura deste repositório traz a linha atual (Repository.Atuais): o mesmo escopo pode atender várias operações.
    public override Task<Demanda?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Atuais().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

    public Task<long> ReservarNumeroAsync(CancellationToken cancellationToken = default) =>
        SequenciasDoLedger.ProximoAsync(Context, OrquestracaoDbContext.SequenciaDeDemandas, cancellationToken);

    public Task<Demanda?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default) =>
        Atuais().SingleOrDefaultAsync(x => x.Numero == numero, cancellationToken);

    public Task<Demanda?> ObterPorChaveDeDeduplicacaoAsync(Guid idProjeto, string chave,
        CancellationToken cancellationToken = default) =>
        DbSet.AsNoTracking().SingleOrDefaultAsync(x => x.IdProjeto == idProjeto && x.ChaveDeDeduplicacao == chave,
            cancellationToken);

    public async Task<IReadOnlyList<Demanda>> ListarDoDonoAsync(string canal, long idDoDono, Guid? idProjeto,
        EstadoDaDemanda? estado, CancellationToken cancellationToken = default) =>
        await Atuais().Where(x => x.CanalDoDono == canal && x.IdDoDono == idDoDono &&
                (idProjeto == null || x.IdProjeto == idProjeto) && (estado == null || x.Estado == estado))
            .OrderBy(x => x.Prioridade).ThenBy(x => x.Numero).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Demanda>> ListarPorIdsAsync(IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default) =>
        await Atuais().Where(x => ids.Contains(x.Id)).ToListAsync(cancellationToken);
}
