using Dante.Domain.Comum;

namespace Dante.Domain.Conversas;

// Uma mensagem gravada da conversa (#415, AD-122): autor, texto, instante e sequência na conversa. Só a do dono tem chave
// de idempotência; só a do agente aponta a mensagem que respondeu. Imutável depois de gravada; excluir a conversa a apaga.
// Texto parcial nunca é gravado: a resposta só existe quando o turno terminou.
public sealed class MensagemDaConversa : EntidadeBase
{
    public const int TamanhoMaximoDoTexto = 20_000;

    private MensagemDaConversa()
    {
    }

    internal MensagemDaConversa(Guid idConversa, long sequencia, AutorDaMensagem autor, string texto, string? chave,
        Guid? idRespondida, DateTimeOffset instante)
    {
        if (!Enum.IsDefined(autor)) throw new ArgumentException("Autor da mensagem inválido.", nameof(autor));
        if (string.IsNullOrWhiteSpace(texto)) throw new ArgumentException("A mensagem está vazia.", nameof(texto));
        if (texto.Length > TamanhoMaximoDoTexto)
            throw new ArgumentException($"A mensagem passa de {TamanhoMaximoDoTexto} caracteres.", nameof(texto));
        // O PostgreSQL não grava U+0000 em text; a aplicação normaliza antes, e o domínio nunca aceita.
        if (texto.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("A mensagem contém o caractere nulo.", nameof(texto));
        IdConversa = idConversa;
        Sequencia = sequencia;
        Autor = autor;
        Texto = texto;
        ChaveDeIdempotencia = chave;
        IdRespondida = idRespondida;
        Instante = instante.ToUniversalTime();
    }

    public Guid IdConversa { get; private set; }
    public long Sequencia { get; private set; }
    public AutorDaMensagem Autor { get; private set; }
    public string Texto { get; private set; } = "";
    public string? ChaveDeIdempotencia { get; private set; }
    public Guid? IdRespondida { get; private set; }
    public DateTimeOffset Instante { get; private set; }
}
