namespace Dante.Worker.Catalogo;

// Ponto de registro do módulo catalogo no Worker (AD-102): adaptadores e serviços hospedados do módulo entram só aqui.
// Chamado apenas com banco e Orquestracao:Habilitada; hoje não registra nada.
internal static class ComposicaoDeCatalogo
{
    internal static IServiceCollection AddModuloDeCatalogo(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return services;
    }
}
