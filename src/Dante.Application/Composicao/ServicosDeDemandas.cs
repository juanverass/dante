using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Projetos operacionais e demandas (AD-103). Como o cadastro de agentes e grupos, os casos de uso são sempre
// registrados; as portas só existem com banco. Nenhum adaptador do host os usa ainda.
internal static class ServicosDeDemandas
{
    internal static void Registrar(IServiceCollection services)
    {
        services.TryAddScoped<Dante.Application.Demandas.IProjetosOperacionaisAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Demandas.ProjetosOperacionaisAppService>(provider));
        services.TryAddScoped<Dante.Application.Demandas.IDemandasAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Demandas.DemandasAppService>(provider));
    }
}
