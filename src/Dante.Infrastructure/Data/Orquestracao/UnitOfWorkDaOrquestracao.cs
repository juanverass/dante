using Dante.Application.Execucoes;
using Dante.Domain.Demandas;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Dante.Infrastructure.Data.Orquestracao;

public sealed class UnitOfWorkDaOrquestracao(OrquestracaoDbContext context) : UnitOfWork(context), IUnitOfWorkDaOrquestracao
{
    // Projetos operacionais e demandas (AD-103): a recusa de um trigger (restrict_violation) vira a recusa de estado
    // pública dos casos de uso, InvalidOperationException, com o motivo escrito pelo trigger e sem SQL nem exceção do
    // provedor. Acontece quando a aplicação conferiu uma leitura que outro escopo já mudou (participante arquivado,
    // projeto arquivado, destinatário removido). Só vale quando todas as linhas recusadas são desses tipos: os outros
    // módulos do ledger mantêm o comportamento anterior.
    public override async Task SalvarAlteracoesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await base.SalvarAlteracoesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (RecusaDasDemandas(exception) is { } motivo)
        {
            throw new InvalidOperationException(motivo);
        }
    }

    public void DescartarAlteracoesPendentes()
    {
        // Uma entidade alterada só em memória (sem Atualizar) ainda aparece Unchanged: a detecção a torna Modified e ela sai
        // junto, para que a próxima gravação do escopo não a leve.
        context.ChangeTracker.DetectChanges();
        foreach (var entrada in context.ChangeTracker.Entries()
                     .Where(entrada => entrada.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                     .ToArray())
            entrada.State = EntityState.Detached;
    }

    public async Task RecarregarAsync(IEnumerable<object> entidades, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entidades);
        // Alteração só em memória aparece Unchanged até a detecção: ela não é sobrescrita.
        context.ChangeTracker.DetectChanges();
        foreach (var entidade in entidades)
        {
            var entrada = context.Entry(entidade);
            if (entrada.State == EntityState.Unchanged) await entrada.ReloadAsync(cancellationToken);
        }
    }

    private static string? RecusaDasDemandas(DbUpdateException exception)
    {
        if (exception.InnerException is not PostgresException { SqlState: PostgresErrorCodes.RestrictViolation } banco
            || exception.Entries.Count == 0
            || !exception.Entries.All(entrada => entrada.Entity is ProjetoOperacional or Demanda or DependenciaDeDemanda))
            return null;
        var texto = banco.MessageText.Trim();
        return texto.Length == 0 ? "A gravação foi recusada." : char.ToUpperInvariant(texto[0]) + texto[1..].TrimEnd('.') + ".";
    }
}
