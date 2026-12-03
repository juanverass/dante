using Dante.Application;
using Dante.Application.Agentes;
using Dante.Infrastructure;
using Dante.Infrastructure.Agentes.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Cli.Transporte;

// Composição do modo local (#361), comum ao plano e ao cadastro (#373): AddApplication().AddInfrastructure(configuração),
// como o Worker e a WebApi, sem Host, hosted service, polling ou Telegram. O confinamento de escrita é o que o host
// autoriza em SandboxDeSo:EscritaAutorizada, conferido pela mesma ComposicaoDoSandboxDeSo do Worker; sem a seção, o
// padrão. Só a lista entra: o sandbox não é composto nem reconciliado. Configuração malformada vira
// ConfiguracaoLocalInvalidaException com a parte culpada, nunca o valor.
internal static class ComposicaoLocal
{
    internal static ServiceProvider Compor(IConfiguration configuracao, string homeDoHost,
        Action<IServiceCollection>? configurar = null)
    {
        var services = new ServiceCollection();
        // Sem provedor de log: nada da composição escreve no stdout (só dados) nem no stderr (só erros da CLI).
        services.AddLogging();
        try
        {
            services.AddApplication().AddInfrastructure(configuracao);
        }
        catch (Exception erro) when (erro is ArgumentException or InvalidOperationException or FormatException)
        {
            throw new ConfiguracaoLocalInvalidaException("Application/Infrastructure", erro);
        }

        ComposicaoDoSandboxDeSo? sandbox;
        try
        {
            sandbox = ComposicaoDoSandboxDeSo.DaConfiguracao(configuracao, homeDoHost);
            if (sandbox is not null)
                services.Replace(ServiceDescriptor.Singleton(new ConfinamentoDeEscrita(sandbox.EscritaAutorizada)));
        }
        catch (Exception erro) when (erro is ArgumentException or InvalidOperationException or FormatException)
        {
            throw new ConfiguracaoLocalInvalidaException(ComposicaoDoSandboxDeSo.Secao, erro);
        }

        configurar?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
