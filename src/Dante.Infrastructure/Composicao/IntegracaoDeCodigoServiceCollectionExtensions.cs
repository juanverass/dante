using System.Threading;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCi;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Infrastructure.Composicao;

internal static class IntegracaoDeCodigoServiceCollectionExtensions
{
    // GitHub é o primeiro provedor da porta de código (#346). Sem conexão em IntegracaoDeCodigo:Conexoes o adapter existe
    // e responde NaoConfigurado sem rede; nada é contatado na inicialização, e nada chama a seleção nesta etapa. O
    // HttpClient não segue redirect e não tem timeout próprio: o tempo limite é o da política, por requisição.
    internal static void AddIntegracaoDeCodigo(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(_ => ConexoesDeCodigoAutorizadas.DaConfiguracao(configuration));
        services.AddSingleton<IProvedorDeCodigo>(provider =>
        {
            var http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            }) { Timeout = Timeout.InfiniteTimeSpan };
            return new ProvedorDeCodigoGitHub(
                provider.GetRequiredService<ConexoesDeCodigoAutorizadas>(),
                provider.GetRequiredService<RepositoryRegistry>(),
                new ClienteDaApiDoGitHub(http, PoliticaDeConsultaDeCi.Padrao, TimeProvider.System),
                new TokensDeInstalacaoDoGitHubApp(http, TimeProvider.System),
                PoliticaDeLeituraDeCodigo.Padrao,
                TimeProvider.System);
        });
        services.AddSingleton<IRepositoriosDeCodigo>(provider => new RepositoriosDeCodigoConfigurados(
            provider.GetRequiredService<ConexoesDeCodigoAutorizadas>(), provider.GetRequiredService<RepositoryRegistry>()));
        services.AddSingleton<IPoliticasDaEsteira>(provider => new PoliticasDaEsteiraEmArquivo(
            configuration[PoliticasDaEsteiraEmArquivo.ChaveDoDiretorio] is { Length: > 0 } diretorio
                ? diretorio
                : PoliticasDaEsteiraEmArquivo.DiretorioPadrao,
            provider.GetRequiredService<RepositoryRegistry>()));
    }
}
