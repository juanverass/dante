using Dante.Application;
using Dante.Application.Agentes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure;
using Dante.Infrastructure.Agentes.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Cli.Transporte;

// Modo local (#361): o plano montado no próprio host pela mesma composição do Worker e da WebApi
// (AddApplication().AddInfrastructure(configuração)), sem Host, sem hosted service, sem polling e sem Telegram. Nenhum
// serviço é iniciado: o provider existe só durante a consulta e é descartado em seguida.
// * Configuração: appsettings.json ao lado do executável (opcional) e variáveis de ambiente do processo, as mesmas chaves
//   do Worker (ConnectionStrings__Dante, IntegracaoDeCodigo__..., SandboxDeSo__...). Nunca argumentos de linha de comando:
//   credencial não entra por argumento. Quem pode consultar é quem lê essa configuração no host (o dante.env do serviço
//   tem permissão 600); a CLI não eleva nem contorna nada.
// * Confinamento de escrita: o que o host autoriza em SandboxDeSo:EscritaAutorizada, conferido pela mesma
//   ComposicaoDoSandboxDeSo do Worker; sem a seção, o padrão. Só a lista entra: o sandbox não é composto nem reconciliado.
// * Sem banco, conexão de código, política ou grupo, a Application responde não configurado sem rede (AD-85). A leitura
//   de cota dos agentes do grupo pode abrir o processo efêmero da AD-31, sem sessão, turno nem custo de modelo.
public sealed class FonteLocalDoPlanoDaEsteira(IConfiguration configuracao, string homeDoHost,
    Action<IServiceCollection>? configurar = null) : IFonteDoPlanoDaEsteira
{
    // A configuração do usuário que executa, sem argumentos de linha de comando.
    public static IConfiguration ConfiguracaoDoHost() => new ConfigurationBuilder()
        .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true, reloadOnChange: false)
        .AddEnvironmentVariables()
        .Build();

    public static FonteLocalDoPlanoDaEsteira DoHost() =>
        new(ConfiguracaoDoHost(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public async Task<PlanoDaEsteiraJson.PlanoJson> PlanejarAsync(PedidoDoPlanoDaEsteiraDto pedido,
        CancellationToken cancellationToken) => PlanoDaEsteiraJson.Mapear(await PlanejarDtoAsync(pedido, cancellationToken));

    public async Task<PlanoDaEsteiraDto> PlanejarDtoAsync(PedidoDoPlanoDaEsteiraDto pedido, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pedido);
        await using var provider = Compor();
        await using var escopo = provider.CreateAsyncScope();
        IPlanoDaEsteiraAppService plano;
        try
        {
            plano = escopo.ServiceProvider.GetRequiredService<IPlanoDaEsteiraAppService>();
        }
        catch (Exception erro) when (erro is ArgumentException or InvalidOperationException or FormatException)
        {
            throw new ConfiguracaoLocalInvalidaException("composição do plano", erro);
        }
        return await plano.PlanejarAsync(pedido, cancellationToken);
    }

    private ServiceProvider Compor()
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
