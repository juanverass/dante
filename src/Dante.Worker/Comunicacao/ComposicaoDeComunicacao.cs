namespace Dante.Worker.Comunicacao;

// Ponto de registro do módulo comunicacao no Worker (AD-102): adaptadores e serviços hospedados do módulo entram só aqui.
// Chamado apenas com banco e Orquestracao:Habilitada; hoje não registra nada.
internal static class ComposicaoDeComunicacao
{
    internal static IServiceCollection AddModuloDeComunicacao(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return services;
    }
}
