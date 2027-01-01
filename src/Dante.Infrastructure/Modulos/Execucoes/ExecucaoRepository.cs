using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Execucoes;

public sealed class ExecucaoRepository(OrquestracaoDbContext context) : Repository<Execucao>(context), IExecucaoRepository
{
    public Task<long> ReservarNumeroAsync(long acimaDe = 0, CancellationToken cancellationToken = default) =>
        SequenciasDoLedger.ReservarAsync(Context, OrquestracaoDbContext.SequenciaDeExecucoes, acimaDe, cancellationToken);

    public Task<Execucao?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default) =>
        DbSet.SingleOrDefaultAsync(x => x.Numero == numero, cancellationToken);

    public Task<Execucao?> ConsultarPorNumeroAsync(long numero, CancellationToken cancellationToken = default) =>
        DbSet.AsNoTracking().SingleOrDefaultAsync(x => x.Numero == numero, cancellationToken);

    public async Task<Execucao?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (Context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Travar a execução exige uma transação.");
        // Já rastreada neste escopo (lida antes sem trava), a consulta devolve a mesma instância com os valores daquela leitura
        // (#426, AD-125): a trava relê, na mesma instância, os de agora. Com alteração pendente, fica como está, e a gravação
        // confere a versão (xmin).
        var lida = DbSet.Local.FirstOrDefault(x => x.Id == id);
        var travada = (await DbSet.FromSql($"SELECT *, xmin FROM orquestracao.execucoes WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (travada is not null && ReferenceEquals(travada, lida))
        {
            Context.ChangeTracker.DetectChanges();
            var entrada = Context.Entry(travada);
            if (entrada.State == EntityState.Unchanged) await entrada.ReloadAsync(cancellationToken);
        }
        return travada;
    }

    // Só as prontas entram no limite (#426, AD-125): a espera sem pedido de conector aberto. Esperas antigas ainda abertas não
    // ocupam o lote, e as já conferidas nesta varredura ficam de fora, para a próxima página avançar.
    public async Task<IReadOnlyList<Guid>> ListarAguardandoAprovacaoAsync(string motivo, IReadOnlyCollection<Guid> excluidas,
        int limite, CancellationToken cancellationToken = default)
    {
        var acao = CatalogoDeAcoes.ExecutarConector.Nome;
        var ignoradas = excluidas.ToArray();
        return await DbSet.AsNoTracking()
            .Where(x => x.Estado == EstadoDaExecucao.AguardandoAprovacao && x.Motivo == motivo && !ignoradas.Contains(x.Id))
            .Where(x => !Context.Set<AprovacaoDeAcao>().Any(a => a.IdExecucao == x.Id && a.Acao == acao &&
                (a.Estado == EstadoDaAprovacaoDeAcao.Pendente || a.Estado == EstadoDaAprovacaoDeAcao.Aprovada ||
                 a.Estado == EstadoDaAprovacaoDeAcao.EmExecucao)))
            .OrderBy(x => x.CriadaEm).ThenBy(x => x.Id).Select(x => x.Id).Take(limite).ToListAsync(cancellationToken);
    }

    public async Task<Execucao?> TravarComAncestraisAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (Context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Travar a execução exige uma transação.");
        // A hierarquia é imutável (AD-70): ler o pai sem trava é seguro, e a raiz é travada primeiro.
        var pai = await DbSet.AsNoTracking().Where(x => x.Id == id).Select(x => x.IdExecucaoPai)
            .SingleOrDefaultAsync(cancellationToken);
        if (pai is { } idPai) await TravarComAncestraisAsync(idPai, cancellationToken);
        return await ObterParaAtualizarAsync(id, cancellationToken);
    }

    public async Task<IReadOnlyList<Execucao>> ListarDoProprietarioAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        int limiteDeEncerradas, CancellationToken cancellationToken = default)
    {
        var doDono = DbSet.AsNoTracking().Where(FiltroDeIdentidades.De<Execucao>(identidades, x => x.Canal, x => x.IdDoUsuarioNoCanal));
        var ativas = await doDono.Where(x => !Terminais.Contains(x.Estado))
            .OrderByDescending(x => x.CriadaEm).ThenByDescending(x => x.Numero).ToListAsync(cancellationToken);
        var encerradas = limiteDeEncerradas <= 0 ? [] : await doDono.Where(x => Terminais.Contains(x.Estado))
            .OrderByDescending(x => x.CriadaEm).ThenByDescending(x => x.Numero).Take(limiteDeEncerradas)
            .ToListAsync(cancellationToken);
        return [.. ativas.Concat(encerradas).OrderByDescending(x => x.CriadaEm).ThenByDescending(x => x.Numero)];
    }

    public async Task<IReadOnlyList<Execucao>> ListarDaDemandaAsync(Guid idDemanda,
        CancellationToken cancellationToken = default) =>
        await DbSet.AsNoTracking().Where(x => x.IdDemanda == idDemanda && x.IdExecucaoPai == null)
            .OrderBy(x => x.CriadaEm).ThenBy(x => x.Numero).ToListAsync(cancellationToken);

    private static readonly EstadoDaExecucao[] Terminais =
        [EstadoDaExecucao.Concluida, EstadoDaExecucao.Falhou, EstadoDaExecucao.Cancelada];
}
