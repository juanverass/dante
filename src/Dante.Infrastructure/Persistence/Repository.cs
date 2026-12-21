using Dante.Application.Comum;
using Dante.Domain.Comum;
using Microsoft.EntityFrameworkCore;
using Dante.Infrastructure.Data;

namespace Dante.Infrastructure.Persistence;

public class Repository<TEntity> : IRepository<TEntity>
    where TEntity : EntidadeBase
{
    public Repository(DanteDbContext context) : this((DbContext)context)
    {
    }

    // Outro contexto do mesmo banco (o ledger de orquestração, AD-66) reutiliza o mesmo contrato e a mesma proteção.
    protected Repository(DbContext context)
    {
        Context = context;
        DbSet = context.Set<TEntity>();
    }

    protected DbContext Context { get; }
    protected DbSet<TEntity> DbSet { get; }

    public virtual async Task<TEntity?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        await DbSet.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

    // Consulta que devolve a linha atual do banco mesmo num escopo que já carregou a entidade: a resolução de identidade do
    // EF reutilizaria a instância rastreada (filtrada pelo SQL atual, mas com os valores antigos e o token antigo). Antes de
    // consultar, as instâncias deste tipo sem alteração pendente saem do rastreamento; a consulta materializa versões novas,
    // num comando só, e uma referência antiga guardada pelo chamador não grava mais (Atualizar a recusa). Alterações e
    // inclusões pendentes do próprio escopo continuam rastreadas.
    protected IQueryable<TEntity> Atuais()
    {
        foreach (var entrada in Context.ChangeTracker.Entries<TEntity>().Where(e => e.State == EntityState.Unchanged).ToList())
            entrada.State = EntityState.Detached;
        return DbSet;
    }

    // Lista de leitura: a linha atual do banco, sem rastrear e sem tirar do rastreamento o que o escopo já carregou. Uma
    // entidade lida antes para ser alterada continua anexada e grava com o seu token; os itens da lista não se gravam.
    protected IQueryable<TEntity> Listagem() => DbSet.AsNoTracking();

    public virtual async Task AdicionarAsync(TEntity entidade, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entidade);
        await DbSet.AddAsync(entidade, cancellationToken);
    }

    public void Atualizar(TEntity entidade)
    {
        ArgumentNullException.ThrowIfNull(entidade);
        // Não anexar cópia sem token original: isso perderia a proteção de concorrência.
        if (Context.Entry(entidade).State == EntityState.Detached)
            throw new InvalidOperationException("Carregue a entidade neste escopo antes de atualizar.");
        Context.Entry(entidade).State = EntityState.Modified;
    }

    // Desfaz no contexto, sem gravar, a inclusão ou alteração pendente: depois de um SaveChanges recusado, a entidade sai do
    // rastreamento e a próxima gravação do escopo não tenta de novo. Uma releitura posterior traz o que está no banco.
    public void Descartar(TEntity entidade)
    {
        ArgumentNullException.ThrowIfNull(entidade);
        Context.Entry(entidade).State = EntityState.Detached;
    }

    public void Remover(TEntity entidade)
    {
        ArgumentNullException.ThrowIfNull(entidade);
        if (Context.Entry(entidade).State == EntityState.Detached)
            throw new InvalidOperationException("Carregue a entidade neste escopo antes de remover.");
        DbSet.Remove(entidade);
    }
}
