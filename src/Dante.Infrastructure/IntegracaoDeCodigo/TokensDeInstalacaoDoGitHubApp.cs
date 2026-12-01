using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.IntegracaoDeCi;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Credencial de curta duração da GitHub App (#346, Epic #334 D4). A chave privada da App assina um JWT RS256 de no
// máximo 10 minutos, trocado por um token de instalação. A troca é a única requisição que não é GET em todo o adapter, e
// ela não altera nada no repositório: o corpo é fixo, pede só leitura (metadata, issues, pull_requests, contents) e
// só o repositório consultado, de modo que o token nunca vale mais que isso, mesmo que a App tenha recebido mais
// permissões do que devia. A resposta é conferida: qualquer permissão que não seja leitura, outra seleção de
// repositórios ou outro repositório descartam o token.
//
// O token fica só em memória, por conexão + instalação + repositório, até 5 minutos antes de expirar. Nunca vai para
// log, mensagem, ledger, agente ou disco; a chave privada é lida a cada emissão e descartada logo depois.
//
// Escrita (#350): cada mutação pede um token dedicado (EmitirParaEscritaAsync) com exatamente as permissões da operação
// e só do repositório, nunca guardado no cache e nunca o de leitura; a resposta é conferida contra o pedido (permissão a
// mais, nível acima do pedido ou outro repositório descartam o token) e o token é revogado ao fim da mutação
// (RevogarAsync). O token de leitura continua pedindo só leitura: a escrita não amplia o adaptador de leitura.
internal sealed class TokensDeInstalacaoDoGitHubApp(HttpClient http, TimeProvider relogio, TimeSpan? tempoLimite = null)
{
    internal static readonly IReadOnlyDictionary<string, string> PermissoesDeLeitura = new Dictionary<string, string>
    {
        ["contents"] = "read",
        ["issues"] = "read",
        ["metadata"] = "read",
        ["pull_requests"] = "read"
    };

    private static readonly TimeSpan Margem = TimeSpan.FromMinutes(5);
    private const int TamanhoMaximoDaResposta = 256 * 1024;
    private const int MaximoNoCache = 256;

    private readonly TimeSpan tempoLimite = tempoLimite ?? TimeSpan.FromSeconds(15);
    private readonly ConcurrentDictionary<(string Conexao, long AppId, long Instalacao, string Repositorio), (string Token, DateTimeOffset Expira)> cache = new();

    internal async Task<string> ObterAsync(ConexaoDeAppDoGitHub conexao, Func<string> lerChave, RepositorioDeCodigo repositorio,
        CancellationToken cancellationToken)
    {
        var chave = (conexao.Definicao.Id, conexao.AppId, conexao.Instalacao, repositorio.NomeCompleto.ToLowerInvariant());
        if (cache.TryGetValue(chave, out var guardado) && guardado.Expira - Margem > relogio.GetUtcNow())
            return guardado.Token;

        var jwt = Jwt(conexao.AppId, lerChave(), relogio.GetUtcNow());
        var (token, expira) = await EmitirAsync(conexao.Instalacao, jwt, repositorio, PermissoesDeLeitura, cancellationToken);
        if (cache.Count >= MaximoNoCache) cache.Clear();
        cache[chave] = (token, expira);
        return token;
    }

    // Token dedicado a uma mutação: só as permissões pedidas, só este repositório, fora do cache.
    internal async Task<string> EmitirParaEscritaAsync(ConexaoDeAppDoGitHub conexao, Func<string> lerChave,
        RepositorioDeCodigo repositorio, IReadOnlyDictionary<string, string> permissoes, CancellationToken cancellationToken)
    {
        if (permissoes.Count == 0 || permissoes.Any(p => p.Value is not ("read" or "write")) ||
            !permissoes.Values.Contains("write"))
            throw new ArgumentException("Permissões de escrita inválidas.", nameof(permissoes));
        var jwt = Jwt(conexao.AppId, lerChave(), relogio.GetUtcNow());
        return (await EmitirAsync(conexao.Instalacao, jwt, repositorio, permissoes, cancellationToken)).Token;
    }

    // Revoga o token de instalação (DELETE /installation/token, autenticado por ele mesmo). Melhor esforço: o token
    // expira sozinho em até uma hora; falha aqui não muda o desfecho da mutação. Devolve se o GitHub confirmou.
    internal async Task<bool> RevogarAsync(string token)
    {
        using var prazo = new CancellationTokenSource(tempoLimite);
        using var requisicao = new HttpRequestMessage(HttpMethod.Delete, new Uri(ClienteDaApiDoGitHub.Base, "installation/token"));
        requisicao.Headers.UserAgent.Add(new ProductInfoHeaderValue("dante-codigo", "1"));
        requisicao.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        requisicao.Headers.Add("X-GitHub-Api-Version", ClienteDaApiDoGitHub.VersaoDaApi);
        requisicao.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var resposta = await http.SendAsync(requisicao, prazo.Token);
            return resposta.StatusCode == HttpStatusCode.NoContent;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    // O provedor recusou o token (401): ele sai do cache, e a próxima leitura emite outro.
    internal void Descartar(ConexaoDeAppDoGitHub conexao, RepositorioDeCodigo repositorio) =>
        cache.TryRemove((conexao.Definicao.Id, conexao.AppId, conexao.Instalacao, repositorio.NomeCompleto.ToLowerInvariant()), out _);

    // JWT da App: iat 60 s no passado (relógio do provedor), exp 9 min à frente (o máximo aceito é 10), iss = App ID.
    // Chave aceita em PEM ou em PEM codificado em base64 (uma linha, para caber numa variável de ambiente).
    internal static string Jwt(long appId, string chavePrivada, DateTimeOffset agora)
    {
        using var rsa = RSA.Create();
        try
        {
            var pem = chavePrivada.Contains("-----BEGIN", StringComparison.Ordinal)
                ? chavePrivada
                : Encoding.UTF8.GetString(Convert.FromBase64String(chavePrivada.Trim()));
            rsa.ImportFromPem(pem);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException)
        {
            throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoConfigurado,
                "A chave da GitHub App no host não é uma chave RSA válida.");
        }

        if (rsa.KeySize < 2048)
            throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.NaoConfigurado,
                "A chave da GitHub App no host tem menos de 2048 bits.");
        var cabecalho = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8);
        var corpo = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iat"] = agora.AddSeconds(-60).ToUnixTimeSeconds(),
            ["exp"] = agora.AddMinutes(9).ToUnixTimeSeconds(),
            ["iss"] = appId.ToString(CultureInfo.InvariantCulture)
        }));
        var assinatura = rsa.SignData(Encoding.ASCII.GetBytes($"{cabecalho}.{corpo}"), HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        return $"{cabecalho}.{corpo}.{Base64Url(assinatura)}";
    }

    internal static string CorpoDaEmissao(RepositorioDeCodigo repositorio) => CorpoDaEmissao(repositorio, PermissoesDeLeitura);

    internal static string CorpoDaEmissao(RepositorioDeCodigo repositorio, IReadOnlyDictionary<string, string> permissoes) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["repositories"] = new[] { repositorio.Nome },
            ["permissions"] = permissoes
        });

    private async Task<(string Token, DateTimeOffset Expira)> EmitirAsync(long instalacao, string jwt,
        RepositorioDeCodigo repositorio, IReadOnlyDictionary<string, string> permissoes, CancellationToken cancellationToken)
    {
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        prazo.CancelAfter(tempoLimite);
        using var requisicao = new HttpRequestMessage(HttpMethod.Post,
            new Uri(ClienteDaApiDoGitHub.Base, $"app/installations/{instalacao.ToString(CultureInfo.InvariantCulture)}/access_tokens"))
        {
            Content = new StringContent(CorpoDaEmissao(repositorio, permissoes), Encoding.UTF8, "application/json")
        };
        requisicao.Headers.UserAgent.Add(new ProductInfoHeaderValue("dante-codigo", "1"));
        requisicao.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        requisicao.Headers.Add("X-GitHub-Api-Version", ClienteDaApiDoGitHub.VersaoDaApi);
        requisicao.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        try
        {
            using var resposta = await http.SendAsync(requisicao, HttpCompletionOption.ResponseHeadersRead, prazo.Token);
            if (resposta.StatusCode != HttpStatusCode.Created) throw Falha(resposta, ReferenceEquals(permissoes, PermissoesDeLeitura));
            if (resposta.Content.Headers.ContentLength > TamanhoMaximoDaResposta) throw Inconsistente();
            var bytes = await resposta.Content.ReadAsByteArrayAsync(prazo.Token);
            if (bytes.Length > TamanhoMaximoDaResposta) throw Inconsistente();
            return Conferir(bytes, repositorio, permissoes);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.Indisponivel,
                "O GitHub não emitiu a credencial da App dentro do tempo limite.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.Indisponivel,
                "Não foi possível falar com o GitHub para emitir a credencial da App.");
        }
    }

    private (string Token, DateTimeOffset Expira) Conferir(byte[] bytes, RepositorioDeCodigo repositorio,
        IReadOnlyDictionary<string, string> pedidas)
    {
        try
        {
            using var documento = JsonDocument.Parse(bytes);
            var raiz = documento.RootElement;
            if (raiz.ValueKind != JsonValueKind.Object
                || !raiz.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.String
                || token.GetString() is not { Length: >= 20 and <= 1024 } valor || valor.Any(c => c <= ' ' || c > '~')
                || !raiz.TryGetProperty("expires_at", out var expiraEm) || expiraEm.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(expiraEm.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
                    out var expira) || expira <= relogio.GetUtcNow())
                throw Inconsistente();

            // Nada além do pedido: cada permissão devolvida foi pedida, e no máximo no nível pedido (read < write). Permissão
            // ausente na resposta não é problema (o token vale menos).
            if (!raiz.TryGetProperty("permissions", out var permissoes) || permissoes.ValueKind != JsonValueKind.Object
                || permissoes.EnumerateObject().Any(p => !pedidas.TryGetValue(p.Name, out var nivel)
                                                         || p.Value.ValueKind != JsonValueKind.String
                                                         || !(p.Value.GetString() == nivel || (p.Value.GetString() == "read" && nivel == "write"))))
                throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.Inconsistente,
                    ReferenceEquals(pedidas, PermissoesDeLeitura)
                        ? "O GitHub emitiu uma credencial com permissão além de leitura; ela foi descartada."
                        : "O GitHub emitiu uma credencial com permissão além da pedida para a escrita; ela foi descartada.");

            if (!raiz.TryGetProperty("repository_selection", out var selecao) || selecao.GetString() != "selected"
                || !raiz.TryGetProperty("repositories", out var repositorios) || repositorios.ValueKind != JsonValueKind.Array
                || repositorios.GetArrayLength() != 1
                || repositorios[0].ValueKind != JsonValueKind.Object
                || !repositorios[0].TryGetProperty("full_name", out var nome) || nome.ValueKind != JsonValueKind.String
                || !string.Equals(nome.GetString(), repositorio.NomeCompleto, StringComparison.OrdinalIgnoreCase))
                throw new FalhaNoProvedorDeCodigoException(MotivoDaFalhaDeCodigo.Inconsistente,
                    "O GitHub emitiu uma credencial para outros repositórios; ela foi descartada.");
            return (valor, expira);
        }
        catch (JsonException)
        {
            throw Inconsistente();
        }
    }

    private static FalhaNoProvedorDeCodigoException Falha(HttpResponseMessage resposta, bool leitura) => (int)resposta.StatusCode switch
    {
        401 => new(MotivoDaFalhaDeCodigo.NaoAutorizado, "O GitHub recusou a identidade da App configurada no host."),
        403 when resposta.Headers.RetryAfter is not null || Cabecalho(resposta, "x-ratelimit-remaining") == "0" =>
            new(MotivoDaFalhaDeCodigo.LimiteDeTaxa, "O GitHub limitou a emissão de credenciais; tente mais tarde.",
                resposta.Headers.RetryAfter?.Delta),
        403 => new(MotivoDaFalhaDeCodigo.SemPermissao, "A instalação da App não permite emitir esta credencial."),
        404 => new(MotivoDaFalhaDeCodigo.NaoConfigurado, "A instalação da GitHub App configurada não existe."),
        422 => new(MotivoDaFalhaDeCodigo.SemPermissao, leitura
            ? "A instalação da App não cobre este repositório ou não tem as permissões mínimas de leitura."
            : "A instalação da App não cobre este repositório ou não tem a permissão de escrita desta operação."),
        429 => new(MotivoDaFalhaDeCodigo.LimiteDeTaxa, "O GitHub limitou a emissão de credenciais; tente mais tarde.",
            resposta.Headers.RetryAfter?.Delta),
        >= 500 => new(MotivoDaFalhaDeCodigo.Indisponivel, "O GitHub está indisponível para emitir a credencial da App."),
        _ => new(MotivoDaFalhaDeCodigo.Inconsistente, "O GitHub respondeu de forma inesperada à emissão da credencial.")
    };

    private static FalhaNoProvedorDeCodigoException Inconsistente() =>
        new(MotivoDaFalhaDeCodigo.Inconsistente, "O GitHub devolveu uma credencial de App em formato inesperado; ela foi descartada.");

    private static string? Cabecalho(HttpResponseMessage resposta, string nome) =>
        resposta.Headers.TryGetValues(nome, out var valores) ? valores.FirstOrDefault()?.Trim() : null;

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
