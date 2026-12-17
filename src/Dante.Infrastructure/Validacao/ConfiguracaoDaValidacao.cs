using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;

namespace Dante.Infrastructure.Validacao;

public sealed record EtapaDaValidacao(string Nome, IReadOnlyList<string> Comando);

public sealed record MontagemDaValidacao(string Origem, string Destino);

// Validação de um projeto, escrita pelo dono do host em <diretório das políticas>/<alias sem @>.validacao.json (#369, AD-98):
//
//   { "versao": 1, "prazoMinutos": 30, "memoriaMiB": 8192, "tarefas": 2048,
//     "montagens": [{ "origem": "/srv/validacao/dante/nuget", "destino": "/base/nuget" }],
//     "ambiente": { "NUGET_PACKAGES": "/base/nuget" },
//     "etapas": [{ "nome": "compilar", "comando": ["/usr/bin/dotnet", "build", "Dante.sln", "-m:1"] }] }
//
// Comandos são listas de argumentos com executável absoluto, sem shell. Montagens são só leitura e sob /base. Campo
// desconhecido, valor fora da faixa ou caminho abrangente demais recusam o arquivo inteiro.
public sealed record ConfiguracaoDaValidacao
{
    internal const string Sufixo = ".validacao.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, MaxDepth = 6, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public required int Versao { get; init; }
    public int PrazoMinutos { get; init; } = 30;
    public int MemoriaMiB { get; init; } = 8192;
    public int Tarefas { get; init; } = 2048;
    public IReadOnlyList<MontagemDaValidacao> Montagens { get; init; } = [];
    public IReadOnlyDictionary<string, string> Ambiente { get; init; } = new Dictionary<string, string>();
    public required IReadOnlyList<EtapaDaValidacao> Etapas { get; init; }

    [JsonIgnore] public string Hash { get; private set; } = "";

    internal static ConfiguracaoDaValidacao Ler(byte[] bytes, string homeDoHost)
    {
        ConfiguracaoDaValidacao lida;
        try
        {
            lida = JsonSerializer.Deserialize<ConfiguracaoDaValidacao>(bytes, Json) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new InvalidDataException("A validação do projeto não é um JSON válido no formato esperado.");
        }
        lida.Validar(homeDoHost);
        lida.Hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return lida;
    }

    private void Validar(string homeDoHost)
    {
        Exigir(Versao == 1, "versão desconhecida");
        Exigir(PrazoMinutos is >= 1 and <= 120, "prazoMinutos vai de 1 a 120");
        Exigir(MemoriaMiB is >= 256 and <= 65536, "memoriaMiB vai de 256 a 65536");
        Exigir(Tarefas is >= 64 and <= 16384, "tarefas vai de 64 a 16384");
        Exigir(Etapas is { Count: >= 1 and <= 10 } && Montagens is { Count: <= 20 } && Ambiente is { Count: <= 50 },
            "quantidade de etapas, montagens ou variáveis fora do limite");
        Exigir(Etapas.Select(e => e?.Nome).Distinct().Count() == Etapas.Count, "etapas com nome repetido");
        foreach (var etapa in Etapas)
        {
            Exigir(etapa?.Nome is { Length: >= 1 and <= 40 } nome && nome.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
                "nome de etapa inválido");
            Exigir(etapa!.Comando is { Count: >= 1 and <= 50 } comando && comando[0] is { Length: > 1 } executavel &&
                executavel.StartsWith('/') && comando.All(a => a is not null && !a.Contains('\0')), $"comando inválido na etapa {etapa.Nome}");
        }
        foreach (var montagem in Montagens)
        {
            Exigir(montagem is { Origem: not null, Destino: not null } && montagem.Destino.StartsWith("/base/", StringComparison.Ordinal) &&
                Path.GetFullPath(montagem.Destino) == montagem.Destino, "o destino de uma montagem fica sob /base");
            Exigir(Path.IsPathFullyQualified(montagem.Origem) && Path.GetFullPath(montagem.Origem).TrimEnd('/') == montagem.Origem &&
                montagem.Origem.Count(c => c == '/') >= 2 && !CaminhosDoSandbox.Contem(montagem.Origem, homeDoHost),
                "a origem de uma montagem precisa ser um diretório próprio, nunca a home ou um ancestral dela");
        }
        Exigir(Montagens.Select(m => m.Destino).Distinct().Count() == Montagens.Count, "montagens com destino repetido");
        foreach (var (nome, valor) in Ambiente)
            Exigir(valor is not null && !valor.Contains('\0') && VariavelPermitida(nome) &&
                PoliticaDeAmbienteDosAgentes.BindingPermitido(nome, valor), $"variável {nome} não permitida");
    }

    // As que o host fixa e as que mudariam o carregador ou o Git ficam de fora.
    private static bool VariavelPermitida(string nome) =>
        System.Text.RegularExpressions.Regex.IsMatch(nome, "^[A-Za-z_][A-Za-z0-9_]{0,127}$") && !ValidacaoNoSandbox.Fixas.ContainsKey(nome) &&
        !nome.StartsWith("LD_", StringComparison.Ordinal) && !nome.StartsWith("GIT_", StringComparison.Ordinal);

    private static void Exigir(bool condicao, string motivo)
    {
        if (!condicao) throw new InvalidDataException($"Validação do projeto inválida: {motivo}.");
    }
}
