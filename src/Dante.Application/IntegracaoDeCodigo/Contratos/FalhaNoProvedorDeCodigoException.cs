namespace Dante.Application.IntegracaoDeCodigo;

// Falha da leitura no provedor de código, com mensagem segura: sem credencial, token, cabeçalho, URL de API nem corpo
// de resposta.
public sealed class FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo motivo, string message,
    TimeSpan? repetirApos = null, Exception? innerException = null) : Exception(message, innerException)
{
    public MotivoDaFalhaDeCodigo Motivo { get; } = motivo;
    public TimeSpan? RepetirApos { get; } = repetirApos;
}
