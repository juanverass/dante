using Dante.Infrastructure.Composicao;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Toda credencial que a configuração do host referencia como secret://host/NOME (CI da AD-76, porta de código)
        // fica reservada ao Worker: nunca entra no ambiente de um agente, nem por binding (#348).
        Agentes.PoliticaDeAmbienteDosAgentes.ReservarReferencias(configuration.AsEnumerable().Select(par => par.Value));

        // Sem configuração, os hosts continuam operando sem banco ou adapters do Brain.
        var connectionString = configuration.GetConnectionString("Dante");
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            services.AddBanco(connectionString);
            services.AddBrain(configuration);
            services.AddOrquestracao(connectionString);
            services.AddFilaDuravel(connectionString);
        }

        services.AddContextos();
        services.AddAgentes();
        services.AddPlanilhas(configuration);
        services.AddIntegracaoDeCi(configuration);
        services.AddIntegracaoDeCodigo(configuration);
        services.AddConectores(configuration);
        return services;
    }
}
