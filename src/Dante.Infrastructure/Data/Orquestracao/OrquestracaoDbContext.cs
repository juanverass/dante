using Dante.Domain.Execucoes;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Data.Orquestracao;

// Ledger de execuções (AD-66): mesmo PostgreSQL do Brain, schema e histórico de migrations próprios. Não usa
// AutorizacaoDoBrain, FiltrosDoBrain nem ValidacaoDeEscritaDoBrain: execuções e sessões não são conhecimento.
public sealed class OrquestracaoDbContext(DbContextOptions<OrquestracaoDbContext> options) : DbContext(options)
{
    public const string Schema = "orquestracao";
    public const string TabelaDeHistorico = "__historico_de_migrations";
    public const string SequenciaDeExecucoes = "seq_numero_da_execucao";
    public const string SequenciaDeSessoes = "seq_numero_da_sessao";
    public const string SequenciaDeEventos = "seq_eventos";
    // Demandas (AD-103): D… nunca se repete.
    public const string SequenciaDeDemandas = "seq_numero_da_demanda";
    // Trava consultiva das reservas de seq_eventos (#410, AD-135): compartilhada por quem grava evento, do nextval ao fim da
    // transação; a leitura ao vivo tenta a exclusiva para provar que nenhuma reserva está em aberto.
    public const string TravaDasReservasDeEventos = "orquestracao.seq_eventos.reservas";
    private const string NamespaceDosMappings = "Dante.Infrastructure.Modulos.Execucoes";
    // Cadastro de agentes (AD-68): mesmo schema e mesmo histórico de migrations do ledger.
    private const string NamespaceDosMappingsDeAgentes = "Dante.Infrastructure.Modulos.Agentes";
    // Grupos de agentes (AD-69): idem.
    private const string NamespaceDosMappingsDeGrupos = "Dante.Infrastructure.Modulos.Grupos";
    // Projetos operacionais e demandas (AD-103): idem.
    private const string NamespaceDosMappingsDeDemandas = "Dante.Infrastructure.Modulos.Demandas";
    // Artefatos versionados das execuções (#425, AD-109): idem.
    private const string NamespaceDosMappingsDeArtefatos = "Dante.Infrastructure.Modulos.Artefatos";

    // Os mappings do ledger vivem no mesmo assembly do Brain; cada contexto carrega só os seus.
    internal static bool PertenceAoLedger(Type tipo) =>
        tipo.Namespace is NamespaceDosMappings or NamespaceDosMappingsDeAgentes or NamespaceDosMappingsDeGrupos
            or NamespaceDosMappingsDeDemandas or NamespaceDosMappingsDeArtefatos;

    // Eventos adicionados e ainda sem sequência, na ordem em que foram adicionados.
    private readonly List<EventoDeOrquestracao> eventosSemSequencia = [];

    internal void AguardarSequencia(EventoDeOrquestracao evento) => eventosSemSequencia.Add(evento);

    public override int SaveChanges() => SaveChangesAsync().GetAwaiter().GetResult();
    public override int SaveChanges(bool acceptAllChangesOnSuccess) =>
        SaveChangesAsync(acceptAllChangesOnSuccess).GetAwaiter().GetResult();

    // Com evento novo, a sequência é reservada aqui, na mesma transação do INSERT: a própria, se ninguém abriu uma, ou a de
    // quem abriu (fila, aprovação), que segura a trava até o seu commit ou rollback.
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        RegistrarTransicoesDaEsteira();
        eventosSemSequencia.RemoveAll(evento => Entry(evento).State != EntityState.Added);
        if (eventosSemSequencia.Count == 0) return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        var propria = Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            await ReservarSequenciasAsync(cancellationToken);
            var gravados = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            if (propria is not null) await propria.CommitAsync(cancellationToken);
            eventosSemSequencia.Clear();
            return gravados;
        }
        finally
        {
            if (propria is not null) await propria.DisposeAsync();
        }
    }

    // Toda mudança de estado de uma Issue da esteira vira um marco na mesma gravação (#478, AD-153), qualquer que seja o caso de uso que
    // a fez: o relatório conta o estado no período, não o atual, e a mudança só existe para ele depois de gravada. A tentativa anterior
    // que falhou deixa o marco dela sem gravar: ele é refeito aqui, nunca duplicado.
    internal void RegistrarTransicoesDaEsteira()
    {
        foreach (var entrada in ChangeTracker.Entries<IssueDaEsteira>().ToList())
        {
            EstadoDaIssueDaEsteira? de;
            if (entrada.State == EntityState.Added) de = null;
            else if (entrada.State == EntityState.Modified && entrada.Property(i => i.Estado) is { IsModified: true } estado &&
                     estado.OriginalValue != estado.CurrentValue) de = estado.OriginalValue;
            else continue;
            var issue = entrada.Entity;
            foreach (var pendente in ChangeTracker.Entries<MarcoDaEsteira>().Where(m => m.State == EntityState.Added &&
                         m.Entity.Tipo == TipoDeMarcoDaEsteira.IssueTransitou && m.Entity.IdIssueDaEsteira == issue.Id).ToList())
                pendente.State = EntityState.Detached;
            Add(MarcoDaEsteira.Transicao(issue, de, issue.Estado, issue.Origem, issue.AtualizadaEm));
        }
    }

    // A trava vem antes do nextval: não há instante em que uma sequência esteja reservada sem ela. Uma nova tentativa depois
    // de falha reserva de novo; a sequência da transação desfeita vira uma falta que a leitura ao vivo prova e atravessa.
    private async Task ReservarSequenciasAsync(CancellationToken cancellationToken)
    {
        await Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock_shared(hashtext({0}))", [TravaDasReservasDeEventos],
            cancellationToken);
        var sequencias = await Database.SqlQueryRaw<long>(
                $"SELECT nextval('{Schema}.{SequenciaDeEventos}') AS \"Value\" FROM generate_series(1, {{0}}) ORDER BY 1",
                eventosSemSequencia.Count)
            .ToListAsync(cancellationToken);
        for (var i = 0; i < eventosSemSequencia.Count; i++)
            Entry(eventosSemSequencia[i]).Property(evento => evento.Sequencia).CurrentValue = sequencias[i];
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);
        // Sequências persistentes: J…/E… e S… nunca se repetem, nem depois de reiniciar o Worker.
        modelBuilder.HasSequence<long>(SequenciaDeExecucoes);
        modelBuilder.HasSequence<long>(SequenciaDeSessoes);
        modelBuilder.HasSequence<long>(SequenciaDeEventos);
        modelBuilder.HasSequence<long>(SequenciaDeDemandas);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(OrquestracaoDbContext).Assembly, PertenceAoLedger);
    }
}
