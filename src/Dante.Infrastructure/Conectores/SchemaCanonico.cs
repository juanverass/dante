using System.Security.Cryptography;
using System.Text.Json;

namespace Dante.Infrastructure.Conectores;

// Forma canônica de um inputSchema (#404): JSON compacto com as propriedades de todo objeto em ordem ordinal, arrays na
// ordem original, números com o texto original e strings reescritas pelo mesmo escritor. O hash é o SHA-256 dessa forma:
// declarar o schema no arquivo do host e recebê-lo do servidor com outra ordem de chaves ou outro espaçamento dá o mesmo
// hash; qualquer mudança de conteúdo dá outro. Objeto com chave repetida não tem forma canônica.
internal static class SchemaCanonico
{
    internal static string Hash(JsonElement schema) => Convert.ToHexStringLower(SHA256.HashData(Bytes(schema)));

    // A forma canônica em texto (#420): o hash dela é Hash(schema).
    internal static string Forma(JsonElement schema) => System.Text.Encoding.UTF8.GetString(Bytes(schema));

    private static byte[] Bytes(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) throw new FormatException("O schema de uma ferramenta precisa ser um objeto JSON.");
        using var memoria = new MemoryStream();
        using (var escritor = new Utf8JsonWriter(memoria, new JsonWriterOptions { Indented = false, SkipValidation = false }))
            Escrever(escritor, schema);
        return memoria.ToArray();
    }

    private static void Escrever(Utf8JsonWriter escritor, JsonElement valor)
    {
        switch (valor.ValueKind)
        {
            case JsonValueKind.Object:
                var propriedades = valor.EnumerateObject().ToArray();
                if (propriedades.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != propriedades.Length)
                    throw new FormatException("O schema tem uma chave repetida.");
                escritor.WriteStartObject();
                foreach (var propriedade in propriedades.OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    escritor.WritePropertyName(propriedade.Name);
                    Escrever(escritor, propriedade.Value);
                }
                escritor.WriteEndObject();
                break;
            case JsonValueKind.Array:
                escritor.WriteStartArray();
                foreach (var item in valor.EnumerateArray()) Escrever(escritor, item);
                escritor.WriteEndArray();
                break;
            case JsonValueKind.String:
                escritor.WriteStringValue(valor.GetString());
                break;
            case JsonValueKind.Number:
                escritor.WriteRawValue(valor.GetRawText(), skipInputValidation: false);
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
                escritor.WriteBooleanValue(valor.GetBoolean());
                break;
            default:
                escritor.WriteNullValue();
                break;
        }
    }
}
