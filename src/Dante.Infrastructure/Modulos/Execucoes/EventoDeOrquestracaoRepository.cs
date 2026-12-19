using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Modulos.Execucoes;

public sealed class EventoDeOrquestracaoRepository(OrquestracaoDbContext context)
    : Repository<EventoDeOrquestracao>(context), IEventoDeOrquestracaoRepository
{
    // A sequência não é reservada aqui: o contexto a reserva ao salvar, dentro da transação do INSERT e na ordem em que os
    // eventos foram adicionados (OrquestracaoDbContext.ReservarSequenciasAsync). Reservada fora dela, ficaria sem dono
    // entre o nextval e o commit, e a leitura ao vivo não teria como provar que ela foi desfeita (#410, AD-135).
    public override async Task AdicionarAsync(EventoDeOrquestracao entidade, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entidade);
        await base.AdicionarAsync(entidade, cancellationToken);
        ((OrquestracaoDbContext)Context).AguardarSequencia(entidade);
    }

    public async Task<IReadOnlyList<EventoDeOrquestracao>> ListarDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdExecucao == idExecucao).OrderBy(x => x.Sequencia).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<EventoDeOrquestracao>> ListarDaSessaoAsync(Guid idSessaoDeAgente,
        CancellationToken cancellationToken = default) =>
        await DbSet.Where(x => x.IdSessaoDeAgente == idSessaoDeAgente).OrderBy(x => x.Sequencia)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<EventoDeOrquestracao>> ConsultarDoTipoAsync(IReadOnlyCollection<Guid> idsExecucao,
        TipoDeEventoDeOrquestracao tipo, CancellationToken cancellationToken = default) =>
        idsExecucao.Count == 0 ? [] : await DbSet.AsNoTracking()
            .Where(x => x.IdExecucao != null && idsExecucao.Contains(x.IdExecucao.Value) && x.Tipo == tipo)
            .OrderBy(x => x.Sequencia).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<EventoDeOrquestracao>> ListarDepoisDeAsync(long depoisDe, int limite,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limite, 1);
        return await DbSet.AsNoTracking().Where(x => x.Sequencia > depoisDe).OrderBy(x => x.Sequencia).Take(limite)
            .ToListAsync(cancellationToken);
    }

    public async Task<long> UltimaSequenciaAsync(CancellationToken cancellationToken = default) =>
        await DbSet.MaxAsync(x => (long?)x.Sequencia, cancellationToken) ?? 0;

    // A versão exclusiva da trava que toda reserva segura compartilhada até o fim da sua transação. Sem esperar e fora de
    // transação: obtida, é solta no fim do próprio comando, e nenhuma gravação fica parada por ela além disso.
    public async Task<bool> ReservasEncerradasAsync(CancellationToken cancellationToken = default)
    {
        if (Context.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("A prova das reservas não pode rodar dentro de uma transação.");
        return await Context.Database.SqlQueryRaw<bool>(
                "SELECT pg_try_advisory_xact_lock(hashtext({0})) AS \"Value\"", OrquestracaoDbContext.TravaDasReservasDeEventos)
            .SingleAsync(cancellationToken);
    }
}
