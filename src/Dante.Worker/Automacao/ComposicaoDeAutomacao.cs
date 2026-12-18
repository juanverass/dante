namespace Dante.Worker.Automacao;

// Ponto de registro do módulo automacao no Worker (AD-102): adaptadores e serviços hospedados do módulo entram só aqui.
// Chamado apenas com banco e Orquestracao:Habilitada; hoje não registra nada.
internal static class ComposicaoDeAutomacao
{
    internal static IServiceCollection AddModuloDeAutomacao(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return services;
    }
}
