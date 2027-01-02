using System.Text.Json;
using Dante.Domain.Comum;

namespace Dante.Domain.Comunicacao;

// Conteúdo congelado de um modelo de mensagem (#429, AD-127): imutável, e o banco recusa UPDATE e DELETE. Guarda a forma
// canônica e o hash dela (DefinicaoDoModeloDeMensagem.Hash); o mesmo conteúdo nunca vira duas versões do mesmo modelo.
public sealed class VersaoDoModeloDeMensagem : EntidadeBase
{
    public const int TamanhoDoHash = 64;

    private VersaoDoModeloDeMensagem()
    {
    }

    internal VersaoDoModeloDeMensagem(ModeloDeMensagem modelo, int numero, DefinicaoDoModeloDeMensagem definicao, long idDoAutor,
        DateTimeOffset criadaEm)
    {
        if (numero < 1) throw new ArgumentOutOfRangeException(nameof(numero), "Número da versão deve ser positivo.");
        IdModelo = modelo.Id;
        Numero = numero;
        Definicao = definicao.JsonCanonico();
        Hash = definicao.Hash();
        IdDoAutor = idDoAutor;
        CriadaEm = criadaEm.ToUniversalTime();
        // Nada é gravado sem passar na mesma conferência da ativação e do envio.
        if (LerIntegra() is null)
            throw new ArgumentException("O conteúdo do modelo não se mantém igual ao ser relido; nada foi gravado.");
    }

    public Guid IdModelo { get; private set; }
    public int Numero { get; private set; }
    // Forma canônica gravada (DefinicaoDoModeloDeMensagem.JsonCanonico), em text: jsonb reordenaria e mudaria o hash.
    public string Definicao { get; private set; } = "";
    public string Hash { get; private set; } = "";
    public long IdDoAutor { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }

    // A definição gravada, se ainda passa nas validações atuais, é exatamente a canônica e tem o hash gravado; nula senão.
    public DefinicaoDoModeloDeMensagem? LerIntegra()
    {
        DefinicaoDoModeloDeMensagem definicao;
        try
        {
            definicao = DefinicaoDoModeloDeMensagem.Ler(Definicao);
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidOperationException or
                                              KeyNotFoundException or FormatException)
        {
            return null;
        }
        return definicao.JsonCanonico() == Definicao && definicao.Hash() == Hash ? definicao : null;
    }
}
