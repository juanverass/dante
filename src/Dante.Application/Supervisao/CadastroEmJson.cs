using System.Text.Json;
using System.Text.Json.Serialization;
using Dante.Application.Agentes;
using Dante.Application.Grupos;

namespace Dante.Application.Supervisao;

// JSON de criação de agente e de grupo, o mesmo em "dante cadastro" (#373) e na supervisão local (#369): espelha os DTOs da
// Application e é lido de forma estrita. Membro desconhecido (inclusive autor, banco ou credencial), nulo fora do contrato e enum por
// número são recusados com JsonException; "null", com InvalidDataException. Nenhuma regra de domínio é aplicada aqui: a validação é a do AppService.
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
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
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
}
