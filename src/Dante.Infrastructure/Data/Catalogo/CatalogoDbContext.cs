using Dante.Infrastructure.Data.Modulos;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Data.Catalogo;

// Módulo catalogo (AD-102): schema e histórico de migrations próprios no mesmo PostgreSQL. Mappings só em
// Dante.Infrastructure.Modulos.Catalogo, de entidades de Dante.Domain.Catalogo.
public sealed class CatalogoDbContext(DbContextOptions<CatalogoDbContext> options) : ContextoDeModulo(options)
{
    public const string Schema = "catalogo";

    protected override ModuloDePersistencia Modulo => ModulosDePersistencia.Catalogo;
}

public sealed class CatalogoDbContextFactory() : FabricaDeContextoDeModulo<CatalogoDbContext>(ModulosDePersistencia.Catalogo);
