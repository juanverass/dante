namespace Dante.Application.Planilhas;

// Instantâneos locais dos pedidos de escrita em planilha das execuções automáticas (#430, AD-130), endereçados pelo SHA-256 do próprio
// conteúdo: o hash é o parâmetro valores_anteriores_hash do pedido no gateway, então o instantâneo lido só vale se o conteúdo ainda tem
// esse hash. Guardar o mesmo conteúdo de novo não muda nada.
public interface IInstantaneosDePedidosDePlanilha
{
    Task GuardarAsync(string hash, string conteudo, CancellationToken cancellationToken = default);

    // Nulo quando não existe.
    Task<string?> ObterAsync(string hash, CancellationToken cancellationToken = default);
}
