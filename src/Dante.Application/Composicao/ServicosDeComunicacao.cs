using Microsoft.Extensions.DependencyInjection;

namespace Dante.Application;

// Ponto de registro do módulo comunicacao (AD-102): os casos de uso do módulo entram só aqui. Como no ledger, são sempre
// registrados; as portas só existem com banco e
// Orquestracao:Habilitada=true.
internal static class ServicosDeComunicacao
{
    internal static void Registrar(IServiceCollection services) => ArgumentNullException.ThrowIfNull(services);
}
