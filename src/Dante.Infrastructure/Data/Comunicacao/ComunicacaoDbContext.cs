using Dante.Infrastructure.Data.Modulos;
using Microsoft.EntityFrameworkCore;

namespace Dante.Infrastructure.Data.Comunicacao;

// Módulo comunicacao (AD-102): schema e histórico de migrations próprios no mesmo PostgreSQL. Mappings só em
// Dante.Infrastructure.Modulos.Comunicacao, de entidades de Dante.Domain.Comunicacao.
public sealed class ComunicacaoDbContext(DbContextOptions<ComunicacaoDbContext> options) : ContextoDeModulo(options)
{
    public const string Schema = "comunicacao";

    protected override ModuloDePersistencia Modulo => ModulosDePersistencia.Comunicacao;
}

public sealed class ComunicacaoDbContextFactory() : FabricaDeContextoDeModulo<ComunicacaoDbContext>(ModulosDePersistencia.Comunicacao);
