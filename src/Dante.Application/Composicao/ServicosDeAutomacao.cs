using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Ponto de registro do módulo automacao (AD-102): os casos de uso do módulo entram só aqui. Sem banco ou com a
// orquestração desligada nada do módulo é composto, e a Application não lê configuração: AddApplication não registra
// nada do módulo, e a persistência do módulo (AutomacaoServiceCollectionExtensions, só com banco e
// Orquestracao:Habilitada=true) chama AddCasosDeUsoDeAutomacao junto com as portas.
public static class ServicosDeAutomacao
{
    internal static void Registrar(IServiceCollection services) => ArgumentNullException.ThrowIfNull(services);

    public static IServiceCollection AddCasosDeUsoDeAutomacao(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Cadastro de rotinas (AD-118): só cadastro e cálculo; nenhum serviço hospedado dispara rotina.
        services.TryAddScoped<Automacao.ICadastroDeRotinasAppService>(provider =>
            ActivatorUtilities.CreateInstance<Automacao.CadastroDeRotinasAppService>(provider));
        return services;
    }
}
