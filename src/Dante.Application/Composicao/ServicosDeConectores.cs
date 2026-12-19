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
    }
}
