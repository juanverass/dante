using System.Threading;
using Dante.Application.Conectores;
using Dante.Infrastructure.Conectores;
using Dante.Infrastructure.Contextos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dante.Infrastructure.Composicao;

internal static class ConectoresServiceCollectionExtensions
{
    // Conectores MCP externos (#404, AD-117). O catálogo é lido do host só na consulta; sem arquivos, não há conector e
    // nada é contatado. O HttpClient não segue redirect (o destino nunca recebe a credencial de outra URL) e não tem
    // timeout próprio: o prazo é o do arquivo do conector, pela conversa inteira. O stdio só roda no scope systemd e no
    // bubblewrap; sem um deles o conector fica indisponível.
    internal static void AddConectores(this IServiceCollection services, IConfiguration configuration)
    {
        var diretorio = configuration[CatalogoDeConectoresEmArquivo.ChaveDoDiretorio] is { Length: > 0 } configurado
            ? configurado
            : CatalogoDeConectoresEmArquivo.DiretorioPadrao;
        services.AddSingleton<ICatalogoDeConectores>(provider =>
            new CatalogoDeConectoresEmArquivo(diretorio, provider.GetRequiredService<RepositoryRegistry>()));
        services.AddSingleton<IClienteMcpDeConectores>(provider => new ClienteMcpDosConectores(
            new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            }) { Timeout = Timeout.InfiniteTimeSpan },
            new LancamentoContidoDeConectores(diretorio,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                referenciasProtegidas: Dante.Infrastructure.Agentes.Sandbox.OpcoesSandboxDeSo.ReferenciasConfiguradas(configuration)).IniciarAsync,
            logger: provider.GetService<ILogger<ClienteMcpDosConectores>>()));
    }
}
