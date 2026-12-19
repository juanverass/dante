using Dante.Application;
using Dante.Application.Automacao;
using Dante.Infrastructure.Data.Modulos;
using Dante.Infrastructure.Data.Automacao;
using Dante.Infrastructure.Modulos.Automacao;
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
        // Cadastro de rotinas (AD-118).
        services.AddScoped<IRotinaRepository, RotinaRepository>();
        services.AddScoped<IVersaoDaRotinaRepository, VersaoDaRotinaRepository>();
        services.AddScoped<IAtivacaoDeVersaoDaRotinaRepository, AtivacaoDeVersaoDaRotinaRepository>();
        // Os casos de uso entram junto com as portas: sem banco ou com a orquestração desligada, nada do módulo é composto.
        services.AddCasosDeUsoDeAutomacao();
    }
}
