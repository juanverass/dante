using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Leitura de código e seleção de candidatas da esteira (#346): sempre registrada e sem banco. As portas (provedor,
// identidade de código e políticas) vêm da Infrastructure, que responde NaoConfigurado sem conexão ou política no host.
// Nada chama a seleção nesta etapa: ela prepara a esteira, sem ativá-la.
internal static class ServicosDeIntegracaoDeCodigo
{
    internal static void Registrar(IServiceCollection services)
    {
        services.TryAddScoped<Dante.Application.IntegracaoDeCodigo.ISelecaoDeCandidatasAppService>(provider =>
            ActivatorUtilities.CreateInstance<Dante.Application.IntegracaoDeCodigo.SelecaoDeCandidatasAppService>(provider));
    }
}
