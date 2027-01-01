using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Ponto de registro do módulo conversas (AD-102): os casos de uso do módulo entram só aqui. Sem banco ou com a orquestração
// desligada nada do módulo é composto, e a Application não lê configuração: AddApplication não registra nada do módulo, e a
// persistência do módulo (ConversasServiceCollectionExtensions, só com banco e Orquestracao:Habilitada=true) chama
// AddCasosDeUsoDeConversas junto com as portas.
public static class ServicosDeConversas
{
    internal static void Registrar(IServiceCollection services) => ArgumentNullException.ThrowIfNull(services);

    public static IServiceCollection AddCasosDeUsoDeConversas(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Conversa individual persistente (AD-122): só o caso de uso; nenhum adaptador o expõe ainda.
        services.TryAddScoped<Conversas.IConversasAppService>(provider =>
            ActivatorUtilities.CreateInstance<Conversas.ConversasAppService>(provider));
        return services;
    }
}
