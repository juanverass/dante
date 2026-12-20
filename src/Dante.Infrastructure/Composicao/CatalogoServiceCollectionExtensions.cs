using Dante.Application;
using Dante.Application.Catalogo;
using Dante.Infrastructure.Catalogo;
using Dante.Infrastructure.Data.Modulos;
using Dante.Infrastructure.Data.Catalogo;
using Dante.Infrastructure.Modulos.Catalogo;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Infrastructure.Composicao;

// Ponto de registro da persistência do módulo catalogo (AD-102): contexto, unidade de trabalho e repositories do módulo
// entram só aqui. Chamado só com banco e Orquestracao:Habilitada=true; registrar não conecta nem migra.
internal static class CatalogoServiceCollectionExtensions
{
    internal static void AddPersistenciaDeCatalogo(this IServiceCollection services, string connectionString)
    {
        // Sem AddDbContext, como no ledger: não duplica o registro não genérico de DbContextOptions do Brain.
        var opcoes = ModulosDePersistencia.Opcoes<CatalogoDbContext>(connectionString, CatalogoDbContext.Schema);
        services.AddScoped(_ => new CatalogoDbContext(opcoes));
        services.AddScoped<IUnitOfWorkDaCatalogo, UnitOfWorkDaCatalogo>();
        // Catálogo de skills (AD-115).
        services.AddScoped<ISkillRepository, SkillRepository>();
        services.AddScoped<IVersaoDaSkillRepository, VersaoDaSkillRepository>();
        services.AddScoped<IAtivacaoDeVersaoDaSkillRepository, AtivacaoDeVersaoDaSkillRepository>();
        services.AddSingleton<ILeitorDeDiretorioDeSkill, LeitorDeDiretorioDeSkill>();
        // Os casos de uso entram junto com as portas: sem banco ou com a orquestração desligada, nada do módulo é composto.
        services.AddCasosDeUsoDeCatalogo();
    }
}
