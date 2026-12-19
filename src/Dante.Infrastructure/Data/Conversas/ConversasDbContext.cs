using Dante.Infrastructure.Data.Modulos;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Data.Conversas;

// Módulo conversas (AD-102): schema e histórico de migrations próprios no mesmo PostgreSQL. Mappings só em
// Dante.Infrastructure.Modulos.Conversas, de entidades de Dante.Domain.Conversas.
public sealed class ConversasDbContext(DbContextOptions<ConversasDbContext> options) : ContextoDeModulo(options)
{
    public const string Schema = "conversas";

    protected override ModuloDePersistencia Modulo => ModulosDePersistencia.Conversas;
}

public sealed class ConversasDbContextFactory() : FabricaDeContextoDeModulo<ConversasDbContext>(ModulosDePersistencia.Conversas);
