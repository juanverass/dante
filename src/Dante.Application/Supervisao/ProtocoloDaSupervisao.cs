using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dante.Application.Supervisao;

public sealed record PedidoDaSupervisao(int Versao, string[] Argumentos);
public sealed record RespostaDaSupervisao(int Codigo, JsonElement? Dados = null, string? Erro = null);

public static class ProtocoloDaSupervisao
{
    public const int Versao = 1;
    public const int MaximoPedido = 32 * 1024;
    public const int MaximoResposta = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 24,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public static JsonElement Dados<T>(T dados) => JsonSerializer.SerializeToElement(dados, Json);

    public static async Task<T> LerAsync<T>(Stream canal, int limite, CancellationToken cancellationToken)
    {
        var cabecalho = new byte[sizeof(int)];
        await canal.ReadExactlyAsync(cabecalho, cancellationToken);
        var tamanho = BinaryPrimitives.ReadInt32BigEndian(cabecalho);
        if (tamanho <= 0 || tamanho > limite)
            throw new InvalidDataException("Tamanho de mensagem inválido.");
        var bytes = new byte[tamanho];
        await canal.ReadExactlyAsync(bytes, cancellationToken);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Mensagem ausente.");
    }

    public static async Task EscreverAsync<T>(Stream canal, T mensagem, int limite, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(mensagem, Json);
        if (bytes.Length > limite)
            throw new InvalidDataException("Mensagem acima do limite.");
        var cabecalho = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(cabecalho, bytes.Length);
        await canal.WriteAsync(cabecalho, cancellationToken);
        await canal.WriteAsync(bytes, cancellationToken);
    }
}
