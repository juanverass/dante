using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Fila;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Dante.Infrastructure.Composicao;

internal static class FilaServiceCollectionExtensions
{
    // Fila durável (AD-67): registrada com o ledger, sempre que há banco. Registrar não conecta, não escuta nem migra;
    // o Worker só a usa com Orquestracao:Habilitada.
    internal static void AddFilaDuravel(this IServiceCollection services, string connectionString)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IFilaDeTrabalho, FilaDeTrabalhoPostgreSql>();
        services.AddSingleton<IOuvinteDaFila>(provider => new OuvinteDaFilaPostgreSql(connectionString,
            provider.GetService<ILoggerFactory>()?.CreateLogger<OuvinteDaFilaPostgreSql>()));
        services.AddSingleton<IUnidadesDeContencao, UnidadesDeContencaoSystemd>();
        // Worktrees de execução de escrita (#307, AD-71): o host registra OpcoesDeWorktrees configuradas; sem elas, o
        // padrão (~/.dante/worktrees, limites 1). Registrar não cria diretório nem executa Git.
        services.AddSingleton(provider => new GerenciadorDeWorktreesGit(
            provider.GetService<OpcoesDeWorktrees>() ?? new OpcoesDeWorktrees(),
            provider.GetRequiredService<ICatalogoDeRepositorios>()));
        services.AddSingleton<IGerenciadorDeWorktrees>(provider => provider.GetRequiredService<GerenciadorDeWorktreesGit>());
        // Entrega do artefato aprovado (#311, PR 3): o mesmo Git fechado faz o commit local.
        services.AddSingleton<ICommitDeWorktree>(provider => provider.GetRequiredService<GerenciadorDeWorktreesGit>());
        // Integração da branch principal na worktree (#423, AD-134): o mesmo Git fechado. Registrar não executa nada; só a
        // atualização da PR (AtualizacaoDaPrAppService) a usa, e nenhum host chama esse caso de uso.
        services.AddSingleton<IIntegracaoDaBranchPrincipal>(provider => provider.GetRequiredService<GerenciadorDeWorktreesGit>());
    }
}
