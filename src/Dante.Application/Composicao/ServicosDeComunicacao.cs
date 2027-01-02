using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Application;

// Ponto de registro do módulo comunicacao (AD-102): os casos de uso do módulo entram só aqui. Como no catálogo, a Application não lê
// configuração: AddApplication não registra nada do módulo, e a persistência do módulo (ComunicacaoServiceCollectionExtensions, só
// com banco e Orquestracao:Habilitada=true) chama AddCasosDeUsoDeComunicacao junto com as portas.
public static class ServicosDeComunicacao
{
    internal static void Registrar(IServiceCollection services) => ArgumentNullException.ThrowIfNull(services);

    public static IServiceCollection AddCasosDeUsoDeComunicacao(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Mensagens externas (#429, AD-127). Nenhum adaptador de canal, comando ou serviço hospedado: sem CanalDeMensagens
        // registrado, todo pedido e toda execução recusam por falta de canal.
        services.TryAddScoped<Comunicacao.IConferenciaDeEnvioAutorizado>(provider =>
            ActivatorUtilities.CreateInstance<Comunicacao.ConferenciaDeEnvioAutorizado>(provider));
        services.TryAddScoped<Comunicacao.IMensagensExternasAppService>(provider =>
            ActivatorUtilities.CreateInstance<Comunicacao.MensagensExternasAppService>(provider));
        return services;
    }
}
