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
            // Módulos de persistência (AD-102): só com banco e Orquestracao:Habilitada=true, sem conectar nem migrar. Com
            // a chave ausente, falsa ou inválida, nada dos módulos é composto. A migração administrativa não depende
            // deste registro: cria o contexto do módulo a partir da conexão configurada.
            if (OrquestracaoHabilitada(configuration))
            {
                services.AddPersistenciaDeAutomacao(connectionString);
                services.AddPersistenciaDeConversas(connectionString);
                services.AddPersistenciaDeCatalogo(connectionString);
                services.AddPersistenciaDeComunicacao(connectionString);
            }
        }

        services.AddContextos();
        services.AddAgentes();
        services.AddPlanilhas(configuration);
        services.AddIntegracaoDeCi(configuration);
        services.AddIntegracaoDeCodigo(configuration);
        services.AddConectores(configuration);
        return services;
    }

    // Mesma leitura do Worker: só o valor booleano true habilita.
    private static bool OrquestracaoHabilitada(IConfiguration configuration) =>
        bool.TryParse(configuration["Orquestracao:Habilitada"], out var habilitada) && habilitada;
}
