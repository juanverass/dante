using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Ponto de registro do módulo catalogo (AD-102): os casos de uso do módulo entram só aqui. Sem banco ou com a
// orquestração desligada nada do módulo é composto, e a Application não lê configuração: AddApplication não registra
// nada do módulo, e a persistência do módulo (CatalogoServiceCollectionExtensions, só com banco e
// Orquestracao:Habilitada=true) chama AddCasosDeUsoDeCatalogo junto com as portas.
public static class ServicosDeCatalogo
{
    internal static void Registrar(IServiceCollection services) => ArgumentNullException.ThrowIfNull(services);

    public static IServiceCollection AddCasosDeUsoDeCatalogo(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Catálogo de skills (AD-115): importar, ativar e desativar, e a entrega às sessões. Nenhum serviço hospedado.
        services.TryAddScoped<Catalogo.ICatalogoDeSkillsAppService>(provider =>
            ActivatorUtilities.CreateInstance<Catalogo.CatalogoDeSkillsAppService>(provider));
        services.TryAddScoped<Catalogo.IEntregaDeSkillsAppService>(provider =>
            ActivatorUtilities.CreateInstance<Catalogo.EntregaDeSkillsAppService>(provider));
        return services;
    }
}
