using Dante.Worker.Sessions;

namespace Dante.Worker.Conversas;

// Ponto de registro do módulo conversas no Worker (AD-102): adaptadores e serviços hospedados do módulo entram só aqui.
// Chamado apenas com banco e Orquestracao:Habilitada. O runtime das conversas persistentes (AD-122) é composto, mas nenhum
// adaptador (Telegram, CLI, web) o expõe ainda e nenhum serviço hospedado o inicia: a conversa atual do Telegram não muda.
internal static class ComposicaoDeConversas
{
    internal static IServiceCollection AddModuloDeConversas(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<ConversasAoVivo>(provider,
            (Func<SessionRegistry>)provider.GetRequiredService<SessionRegistry>));
        return services;
    }
}
