namespace Dante.Worker.Conversas;

// Ponto de registro do módulo conversas no Worker (AD-102): adaptadores e serviços hospedados do módulo entram só aqui.
// Chamado apenas com banco e Orquestracao:Habilitada; hoje não registra nada.
internal static class ComposicaoDeConversas
{
    internal static IServiceCollection AddModuloDeConversas(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return services;
    }
}
