using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Conectores MCP externos (#404, AD-117): a consulta é sempre registrada e não depende de banco; o catálogo e o cliente
// vêm da Infrastructure. Sem arquivos no host, não há conector, e nada é contatado na inicialização.
internal static class ServicosDeConectores
{
    internal static void Registrar(IServiceCollection services)
    {
        services.TryAddScoped<Dante.Application.Conectores.IConectoresAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Conectores.ConectoresAppService>(provider));
        // Ferramentas de leitura dos conectores numa sessão (#420, AD-124): sem estado. O único ponto de entrada é o
        // provedor dante_conectores do Worker, que o host só compõe com banco e Orquestracao:Habilitada; sem ele, a sessão
        // de leitura isolada com conector concedido é recusada e nada é contatado.
        // As de efeito externo (#426, AD-125) só viram pedido com o ledger das aprovações: sem ele (sem banco), elas não existem
        // para a sessão.
        services.TryAddScoped<Dante.Application.Conectores.IFerramentasDeConectoresAppService>(provider =>
            new Dante.Application.Conectores.FerramentasDeConectoresAppService(
                provider.GetRequiredService<Dante.Application.Conectores.ICatalogoDeConectores>(),
                provider.GetRequiredService<Dante.Application.Conectores.IClienteMcpDeConectores>(),
                provider.GetRequiredService<Dante.Application.Execucoes.IGatewayDeFerramentas>(),
                ComLedger(provider) ? provider.GetService<Dante.Application.Execucoes.IAprovacoesDeAcaoAppService>() : null));
        // Execução da chamada de conector aprovada (#426, AD-125), pelo consumidor das ações aprovadas, e a leitura de conferência
        // de um Incerto. Sem o ledger, não há aprovação a executar.
        services.TryAddScoped<Dante.Application.Conectores.IExecucaoDeConectoresAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.Conectores.ExecucaoDeConectoresAppService>(provider));
    }

    // O ledger das aprovações está composto (banco e Orquestracao:Habilitada), sem instanciar nada.
    internal static bool ComLedger(IServiceProvider provider) =>
        provider.GetService<IServiceProviderIsService>()?.IsService(typeof(Dante.Application.Execucoes.IAprovacaoDeAcaoRepository)) == true;
}
