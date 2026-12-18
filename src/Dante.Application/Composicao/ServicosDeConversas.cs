using Microsoft.Extensions.DependencyInjection;

namespace Dante.Application;

// Ponto de registro do módulo conversas (AD-102): os casos de uso do módulo entram só aqui. Como no ledger, são sempre
// registrados; as portas só existem com banco e
// Orquestracao:Habilitada=true.
internal static class ServicosDeConversas
{
    internal static void Registrar(IServiceCollection services) => ArgumentNullException.ThrowIfNull(services);
}
