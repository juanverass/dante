using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Execucoes;

public sealed class AprovacaoDeAcaoRepository(OrquestracaoDbContext context)
    : Repository<AprovacaoDeAcao>(context), IAprovacaoDeAcaoRepository
{
    public Task<AprovacaoDeAcao?> ObterEstadoGravadoAsync(Guid id, CancellationToken cancellationToken = default) =>
        DbSet.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<IReadOnlyList<AprovacaoDeAcao>> ListarDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdExecucao == idExecucao).OrderBy(x => x.CriadaEm).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AprovacaoDeAcao>> ListarAprovadasPelaAutorizacaoAsync(Guid idAutorizacao,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdAutorizacaoPrevia == idAutorizacao && x.Estado == EstadoDaAprovacaoDeAcao.Aprovada)
            .OrderBy(x => x.CriadaEm).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AprovacaoDeAcao>> ListarEmAbertoDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(DoDono(identidades))
            .Where(x => x.Estado == EstadoDaAprovacaoDeAcao.Pendente || x.Estado == EstadoDaAprovacaoDeAcao.Aprovada)
            .OrderBy(x => x.CriadaEm).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AprovacaoDeAcao>> ListarRecentesDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        int limite, CancellationToken cancellationToken = default) =>
        await DbSet.Where(DoDono(identidades))
            .OrderByDescending(x => x.CriadaEm).ThenBy(x => x.Id).Take(limite).ToListAsync(cancellationToken);

    private static System.Linq.Expressions.Expression<Func<AprovacaoDeAcao, bool>> DoDono(
        IReadOnlyCollection<IdentidadeDeCanal> identidades) =>
        FiltroDeIdentidades.De<AprovacaoDeAcao>(identidades, x => x.CanalDoDono, x => x.IdDoDono);

    public async Task<IReadOnlyList<AprovacaoDeAcao>> ListarVencidasAsync(DateTimeOffset agora, int limite,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.ExpiraEm <= agora &&
                (x.Estado == EstadoDaAprovacaoDeAcao.Pendente || x.Estado == EstadoDaAprovacaoDeAcao.Aprovada))
            .OrderBy(x => x.ExpiraEm).Take(limite).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AprovacaoDeAcao>> ListarEmExecucaoAsync(int limite,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.Estado == EstadoDaAprovacaoDeAcao.EmExecucao).OrderBy(x => x.IniciadaEm).Take(limite)
            .ToListAsync(cancellationToken);

    public Task<AprovacaoDeAcao?> ObterVigentePorHashAsync(string hash, CancellationToken cancellationToken = default) =>
        DbSet.Where(x => x.Hash == hash && AprovacaoDeAcaoDbMapping.Vigentes.Contains(x.Estado))
            .FirstOrDefaultAsync(cancellationToken);
}
