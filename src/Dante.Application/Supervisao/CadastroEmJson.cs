using System.Text.Json;
using System.Text.Json.Serialization;
using Dante.Application.Agentes;
using Dante.Application.Grupos;

namespace Dante.Application.Supervisao;

// JSON de criação de agente e de grupo, o mesmo em "dante cadastro" (#373) e na supervisão local (#369): espelha os DTOs da
// Application e é lido de forma estrita. Membro desconhecido (inclusive autor, banco ou credencial), nulo fora do contrato e enum por
// número são recusados com JsonException; "null", com InvalidDataException. Propriedade repetida, em qualquer nível, é recusada
// antes de materializar (o último valor não vence em silêncio), e enum só aceita exatamente um nome declarado: nomes
// combinados por vírgula, caixa diferente, espaços ou números em texto são recusados. Nenhuma regra de domínio é aplicada aqui: a validação é a do AppService.
public static class CadastroEmJson
{
    private static readonly JsonSerializerOptions Opcoes = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        AllowDuplicateProperties = false,
        MaxDepth = 16,
        Converters = { new EnumPorNomeUnico() }
    };

    public sealed record AgenteInformado(string Handle, ConfiguracaoDoAgenteDto Configuracao, string? Nome = null,
        string? Descricao = null);

    public sealed record GrupoInformado(string Nome, ConfiguracaoDoGrupoDto Configuracao, string? Descricao = null);

    public static NovoAgenteDto Agente(ReadOnlySpan<byte> json, long idDoAutor)
    {
        var lido = Ler<AgenteInformado>(json);
        return new NovoAgenteDto(lido.Handle, lido.Configuracao, idDoAutor, lido.Nome, lido.Descricao);
    }

    public static NovoGrupoDto Grupo(ReadOnlySpan<byte> json, long idDoAutor)
    {
        var lido = Ler<GrupoInformado>(json);
        return new NovoGrupoDto(lido.Nome, lido.Configuracao, idDoAutor, lido.Descricao);
    }

    private static T Ler<T>(ReadOnlySpan<byte> json) where T : class =>
        JsonSerializer.Deserialize<T>(json, Opcoes) ?? throw new InvalidDataException("Esperado um objeto JSON.");

    // JsonStringEnumConverter aceita "A, B" (combina os valores mesmo sem [Flags]), ignora a caixa e aceita número em texto.
    // Aqui o texto precisa ser, byte a byte, o nome de um único valor declarado do enum.
    private sealed class EnumPorNomeUnico : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(Conversor<>).MakeGenericType(typeToConvert))!;

        private sealed class Conversor<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
        {
            private static readonly Dictionary<string, TEnum> PorNome =
                Enum.GetNames<TEnum>().ToDictionary(nome => nome, Enum.Parse<TEnum>, StringComparer.Ordinal);

            public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType != JsonTokenType.String)
                    throw new JsonException($"{typeof(TEnum).Name}: esperado o nome de um valor.");
                var nome = reader.GetString()!;
                return PorNome.TryGetValue(nome, out var valor)
                    ? valor
                    : throw new JsonException($"{typeof(TEnum).Name}: valor desconhecido \"{nome}\".");
            }

            public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
                writer.WriteStringValue(Enum.IsDefined(value) ? value.ToString()
                    : throw new JsonException($"{typeof(TEnum).Name}: valor não declarado."));
        }
    }
}
