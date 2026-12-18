using Dante.Infrastructure.Data.Modulos;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Data.Automacao;

// Módulo automacao (AD-102): schema e histórico de migrations próprios no mesmo PostgreSQL. Mappings só em
// Dante.Infrastructure.Modulos.Automacao, de entidades de Dante.Domain.Automacao.
public sealed class AutomacaoDbContext(DbContextOptions<AutomacaoDbContext> options) : ContextoDeModulo(options)
{
    public const string Schema = "automacao";

    protected override ModuloDePersistencia Modulo => ModulosDePersistencia.Automacao;
}

public sealed class AutomacaoDbContextFactory() : FabricaDeContextoDeModulo<AutomacaoDbContext>(ModulosDePersistencia.Automacao);
