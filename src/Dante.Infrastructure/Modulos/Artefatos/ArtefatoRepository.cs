using Dante.Application.Artefatos;
using Dante.Domain.Artefatos;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Artefatos;

public sealed class ArtefatoRepository(OrquestracaoDbContext context) : Repository<Artefato>(context), IArtefatoRepository
{
    private static readonly EstadoDaExecucao[] Encerradas =
        [EstadoDaExecucao.Concluida, EstadoDaExecucao.Falhou, EstadoDaExecucao.Cancelada];

    public override Task<Artefato?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Listagem().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

    public Task<Artefato?> ObterUltimaAsync(Guid idExecucao, string nome, CancellationToken cancellationToken = default) =>
        Listagem().Where(x => x.IdExecucao == idExecucao && x.Nome == nome).OrderByDescending(x => x.NumeroDaVersao)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<Artefato?> ObterVersaoAsync(Guid idExecucao, string nome, int numeroDaVersao,
        CancellationToken cancellationToken = default) =>
        Listagem().SingleOrDefaultAsync(x => x.IdExecucao == idExecucao && x.Nome == nome && x.NumeroDaVersao == numeroDaVersao,
            cancellationToken);

    public async Task<IReadOnlyList<Artefato>> ListarDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default) =>
        await Listagem().Where(x => x.IdExecucao == idExecucao).OrderBy(x => x.Nome).ThenBy(x => x.NumeroDaVersao)
            .ToListAsync(cancellationToken);

    // Rastreadas: a limpeza as remove neste escopo.
    public async Task<IReadOnlyList<Artefato>> ListarParaLimpezaAsync(string canal, long idDoDono, DateTimeOffset anteriorA,
        CancellationToken cancellationToken = default)
    {
        var encerradas = Context.Set<Execucao>()
            .Where(e => Encerradas.Contains(e.Estado) && e.EncerradaEm != null && e.EncerradaEm < anteriorA).Select(e => e.Id);
        return await DbSet.Where(x => x.CanalDoDono == canal && x.IdDoDono == idDoDono && encerradas.Contains(x.IdExecucao))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlySet<string>> HashesEmUsoAsync(IReadOnlyCollection<string> hashes,
        IReadOnlyCollection<Guid> exceto, CancellationToken cancellationToken = default)
    {
        if (hashes.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        var lista = hashes.ToArray();
        var ignorar = exceto.ToArray();
        var emUso = await Listagem().Where(x => lista.Contains(x.Sha256) && !ignorar.Contains(x.Id)).Select(x => x.Sha256)
            .Distinct().ToListAsync(cancellationToken);
        return emUso.ToHashSet(StringComparer.Ordinal);
    }
}
