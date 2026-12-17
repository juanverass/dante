using System.Security.Cryptography;
using System.Text.Json;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.Contextos;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Políticas da esteira guardadas pelo dono do host (#346, Epic #334 "política por repositório guardada fora de
// worktrees, versionada e com hash"): um arquivo <alias sem @>.json por repositório, num diretório do host
// (IntegracaoDeCodigo:DiretorioDasPoliticas, padrão ~/.dante/esteira). Lido a cada seleção; o hash é o SHA-256 dos bytes
// lidos, então qualquer mudança no arquivo muda o hash registrado.
//
//   { "versao": 1, "repositorio": "dono/app",
//     "labelsExigidas": ["status:ready", "esteira:autorizada"], "labelsBloqueantes": ["type:epic"],
//     "autorizadores": [123456], "maximoDeCandidatasAvaliadas": 20,
//     "prioridades": ["prioridade:alta", "prioridade:media"] }   (opcional: ordem da fila)
//
// Fail closed: diretório ou arquivo ausente, link simbólico, arquivo grande demais, JSON inválido, campo desconhecido ou
// repetido, valor fora da política mínima, ou diretório dentro de um repositório Git (cadastrado ou não, inclusive uma
// worktree) respondem NaoConfigurado. Um agente que escreve num repositório nunca consegue mudar a própria política.
internal sealed class PoliticasDaEsteiraEmArquivo(ArquivosDaEsteira arquivos) : IPoliticasDaEsteira
{
    internal PoliticasDaEsteiraEmArquivo(string diretorio, RepositoryRegistry cadastro) : this(new ArquivosDaEsteira(diretorio, cadastro))
    {
    }

    internal const string ChaveDoDiretorio = "IntegracaoDeCodigo:DiretorioDasPoliticas";
    internal const int TamanhoMaximo = ArquivosDaEsteira.TamanhoMaximo;
    private const int MaximoPadraoDeAvaliadas = 20;
    private static readonly string[] Campos =
        ["versao", "repositorio", "labelsExigidas", "labelsBloqueantes", "autorizadores", "maximoDeCandidatasAvaliadas",
            "prioridades"];

    internal static string DiretorioPadrao =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dante", "esteira");

    public PoliticaDaEsteira Obter(string alias)
    {
        var normalizado = RepositoryRegistry.NormalizeAlias(alias);
        var bytes = Ler(normalizado);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        try
        {
            using var documento = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            var raiz = documento.RootElement;
            if (raiz.ValueKind != JsonValueKind.Object) throw Invalida(normalizado);
            var nomes = raiz.EnumerateObject().Select(p => p.Name).ToArray();
            if (nomes.Distinct(StringComparer.Ordinal).Count() != nomes.Length || nomes.Any(n => !Campos.Contains(n)))
                throw Invalida(normalizado);

            return new PoliticaDaEsteira(normalizado,
                Texto(raiz, "repositorio", normalizado),
                Inteiro(raiz, "versao", normalizado),
                Textos(raiz, "labelsExigidas", normalizado),
                Textos(raiz, "labelsBloqueantes", normalizado),
                Lista(raiz, "autorizadores", normalizado).EnumerateArray().Select(e =>
                    e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var id) ? id : throw Invalida(normalizado)).ToArray(),
                raiz.TryGetProperty("maximoDeCandidatasAvaliadas", out _)
                    ? Inteiro(raiz, "maximoDeCandidatasAvaliadas", normalizado)
                    : MaximoPadraoDeAvaliadas,
                hash,
                raiz.TryGetProperty("prioridades", out _) ? Textos(raiz, "prioridades", normalizado) : null);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw Invalida(normalizado);
        }
    }

    private byte[] Ler(string alias)
    {
        try
        {
            return arquivos.Ler(alias, ".json") ?? throw Falha($"Não há política da esteira para {alias} no host.");
        }
        catch (InvalidDataException falha)
        {
            throw Falha(falha.Message);
        }
    }

    private static JsonElement Lista(JsonElement raiz, string campo, string alias) =>
        raiz.TryGetProperty(campo, out var valor) && valor.ValueKind == JsonValueKind.Array && valor.GetArrayLength() <= 50
            ? valor
            : throw Invalida(alias);

    private static string[] Textos(JsonElement raiz, string campo, string alias) =>
        Lista(raiz, campo, alias).EnumerateArray()
            .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : throw Invalida(alias)).ToArray();

    private static string Texto(JsonElement raiz, string campo, string alias) =>
        raiz.TryGetProperty(campo, out var valor) && valor.ValueKind == JsonValueKind.String ? valor.GetString()! : throw Invalida(alias);

    private static int Inteiro(JsonElement raiz, string campo, string alias) =>
        raiz.TryGetProperty(campo, out var valor) && valor.ValueKind == JsonValueKind.Number && valor.TryGetInt32(out var numero)
            ? numero
            : throw Invalida(alias);

    private static FalhaNoProvedorDeCodigoException Invalida(string alias) =>
        Falha($"A política da esteira de {alias} é inválida; nada foi selecionado.");

    private static FalhaNoProvedorDeCodigoException Falha(string mensagem) => new(MotivoDaFalhaDeCodigo.NaoConfigurado, mensagem);
}
