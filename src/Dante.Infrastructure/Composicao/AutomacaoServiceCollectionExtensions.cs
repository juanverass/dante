using Dante.Application.Automacao;
using Dante.Infrastructure.Data.Modulos;
using Dante.Infrastructure.Data.Automacao;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Infrastructure.Composicao;

// Ponto de registro da persistência do módulo automacao (AD-102): contexto, unidade de trabalho e repositories do módulo
// entram só aqui. Chamado só com banco e Orquestracao:Habilitada=true; registrar não conecta nem migra.
internal static class AutomacaoServiceCollectionExtensions
{
    internal static void AddPersistenciaDeAutomacao(this IServiceCollection services, string connectionString)
    {
        // Sem AddDbContext, como no ledger: não duplica o registro não genérico de DbContextOptions do Brain.
        var opcoes = ModulosDePersistencia.Opcoes<AutomacaoDbContext>(connectionString, AutomacaoDbContext.Schema);
        services.AddScoped(_ => new AutomacaoDbContext(opcoes));
        services.AddScoped<IUnitOfWorkDaAutomacao, UnitOfWorkDaAutomacao>();
    }
}
