using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Dante.Infrastructure.Data.Modulos;

// Contexto de um módulo (AD-102), no padrão do OrquestracaoDbContext (AD-66): sem as políticas do Brain, só com o
// schema e os mappings do próprio módulo.
public abstract class ContextoDeModulo(DbContextOptions options) : DbContext(options)
{
    protected abstract ModuloDePersistencia Modulo { get; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema(Modulo.Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ContextoDeModulo).Assembly, Modulo.MapeiaComEsteModulo);
    }
}

// Design-time do dotnet-ef: a conexão vem só do ambiente, como no ledger.
public abstract class FabricaDeContextoDeModulo<TContexto>(ModuloDePersistencia modulo) : IDesignTimeDbContextFactory<TContexto>
    where TContexto : ContextoDeModulo
{
    public TContexto CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Dante");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Configure ConnectionStrings__Dante fora do repositório.");
        return (TContexto)modulo.CriarContexto(connectionString);
    }
}
