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
        services.AddSingleton(_ => TransporteDoGitHubDeCodigo.Criar());
        services.AddSingleton<IProvedorDeCodigo>(provider =>
        {
            var transporte = provider.GetRequiredService<TransporteDoGitHubDeCodigo>();
            return new ProvedorDeCodigoGitHub(
                provider.GetRequiredService<ConexoesDeCodigoAutorizadas>(),
                provider.GetRequiredService<RepositoryRegistry>(),
                transporte.Api,
                transporte.Tokens,
                PoliticaDeLeituraDeCodigo.Padrao,
                TimeProvider.System);
        });
        // Escrita (#350): Git fechado da publicação e o adapter de mutações. O adapter é por escopo porque confere cada
        // comando no ledger (IConferenciaDeMutacaoAutorizada, da Application); sem ledger, recusa tudo. Sem Escrita na
        // conexão, toda mutação responde NaoConfigurado sem rede. Nada chama estas portas nesta etapa.
        services.AddSingleton(provider => new PublicacaoDeBranchesGit(provider.GetRequiredService<RepositoryRegistry>()));
        services.AddSingleton<IInspecaoDePublicacao>(provider => provider.GetRequiredService<PublicacaoDeBranchesGit>());
        services.AddScoped<IMutacoesDeCodigo>(provider =>
        {
            var transporte = provider.GetRequiredService<TransporteDoGitHubDeCodigo>();
            return new MutacoesDeCodigoGitHub(
                provider.GetRequiredService<ConexoesDeCodigoAutorizadas>(),
                provider.GetRequiredService<RepositoryRegistry>(),
                transporte.Api,
                transporte.Http,
                transporte.Tokens,
                provider.GetRequiredService<PublicacaoDeBranchesGit>(),
                provider.GetService<IConferenciaDeMutacaoAutorizada>(),
                disparos: provider.GetService<IDisparosDeCi>());
        });
        services.AddSingleton<IRepositoriosDeCodigo>(provider => new RepositoriosDeCodigoConfigurados(
            provider.GetRequiredService<ConexoesDeCodigoAutorizadas>(), provider.GetRequiredService<RepositoryRegistry>()));
        services.AddSingleton<IBaseDoRepositorio>(provider => new BaseDoRepositorioGitHub(
            provider.GetRequiredService<ConexoesDeCodigoAutorizadas>(), provider.GetRequiredService<IRepositoriosDeCodigo>(),
            provider.GetRequiredService<TransporteDoGitHubDeCodigo>().Tokens, provider.GetRequiredService<PublicacaoDeBranchesGit>()));
        services.AddSingleton(provider => new ArquivosDaEsteira(
            configuration[PoliticasDaEsteiraEmArquivo.ChaveDoDiretorio] is { Length: > 0 } diretorio
                ? diretorio
                : PoliticasDaEsteiraEmArquivo.DiretorioPadrao,
            provider.GetRequiredService<RepositoryRegistry>()));
        services.AddSingleton<IPoliticasDaEsteira>(provider =>
            new PoliticasDaEsteiraEmArquivo(provider.GetRequiredService<ArquivosDaEsteira>()));
        // Build e testes do artefato em sandbox (#369, AD-98): só roda para projeto com validação declarada pelo dono do host.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var raizDaValidacao = configuration["Orquestracao:Validacao:RaizDoEstado"] is { Length: > 0 } raiz ? raiz
            : Path.Combine(home, ".dante", "validacao");
        services.AddSingleton<Dante.Application.Execucoes.IEspacoDoHost>(provider =>
        {
            var opcoes = provider.GetService<Dante.Application.Execucoes.OpcoesDeWorktrees>() ?? new Dante.Application.Execucoes.OpcoesDeWorktrees();
            return new EspacoEmDiscoDoHost([("as worktrees", opcoes.Raiz), ("a validação", raizDaValidacao)], opcoes.EspacoMinimoMiB);
        });
        services.AddSingleton<Dante.Application.Execucoes.IValidacaoDoArtefato>(provider =>
        {
            return new Dante.Infrastructure.Validacao.ValidacaoNoSandbox(provider.GetRequiredService<ArquivosDaEsteira>(),
                provider.GetRequiredService<Dante.Application.Execucoes.IGerenciadorDeWorktrees>(),
                raizDaValidacao, home, configuration["Orquestracao:Validacao:Simultaneas"] is not { Length: > 0 } simultaneas ? 1
                    : int.TryParse(simultaneas, out var vagas) && vagas is >= 1 and <= 16 ? vagas
                    : throw new ArgumentException("Orquestracao:Validacao:Simultaneas vai de 1 a 16."),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<Dante.Infrastructure.Validacao.ValidacaoNoSandbox>>(),
                espaco: provider.GetRequiredService<Dante.Application.Execucoes.IEspacoDoHost>(),
                referenciasProtegidas: Dante.Infrastructure.Agentes.Sandbox.OpcoesSandboxDeSo.ReferenciasConfiguradas(configuration));
        });
    }
}

// Um HttpClient (sem redirect, sem timeout próprio), o transporte de leitura da AD-76 e o emissor de tokens da App,
// compartilhados pela leitura e pela escrita. O cache de tokens só guarda os de leitura.
internal sealed record TransporteDoGitHubDeCodigo(HttpClient Http, ClienteDaApiDoGitHub Api, TokensDeInstalacaoDoGitHubApp Tokens)
{
    internal static TransporteDoGitHubDeCodigo Criar()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        return new TransporteDoGitHubDeCodigo(http, new ClienteDaApiDoGitHub(http, PoliticaDeConsultaDeCi.Padrao, TimeProvider.System),
            new TokensDeInstalacaoDoGitHubApp(http, TimeProvider.System));
    }
}
