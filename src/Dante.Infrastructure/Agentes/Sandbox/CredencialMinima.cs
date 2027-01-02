using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Credencial insuficiente para abrir a sessão: ausente, malformada ou com validade menor que a sessão precisa. A
// mensagem nunca leva o token.
public sealed class CredencialDoSandboxInsuficienteException(string message, DateTimeOffset? venceEm = null) : Exception(message)
{
    public DateTimeOffset? VenceEm { get; } = venceEm;
}

// Credencial mínima do provider para o HOME efêmero do sandbox (#341, condição 3 do spike #335). O D.A.N.T.E. lê o
// arquivo do host (nunca o monta) e grava só o necessário, 0600, num diretório 0700 criado por ele:
// - Claude: só o access token OAuth e metadados não secretos; o refresh token, o UUID da conta e o da organização
//   ficam no host. O agente não consegue renovar o login nem invalidar a sessão do host ao rotacionar o refresh token.
// A renovação é papel do host, antes da sessão (por exemplo, usando o Claude Code no próprio host): se faltar validade
// para o prazo máximo da sessão mais a margem do perfil, a sessão é recusada em vez de abrir com token prestes a vencer.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class CredencialMinima
{
    private static readonly string[] CamposDoClaude = ["accessToken", "expiresAt", "scopes", "subscriptionType", "rateLimitTier"];

    // Grava a credencial no HOME do sandbox (o diretório home do estado). Retorna o vencimento, sem o token.
    internal static DateTimeOffset? Gravar(PerfilDeSandboxDoProvedor perfil, string homeDoEstado, DateTimeOffset agora)
    {
        switch (perfil.Credencial)
        {
            case TipoDeCredencialDoProvedor.Nenhuma:
                return null;
            case TipoDeCredencialDoProvedor.ClaudeOAuthSemRenovacao:
                var (conteudo, vence) = DoClaude(perfil.OrigemDaCredencial!, agora, perfil.Limites.PrazoMaximo + perfil.MargemDaCredencial);
                var diretorio = Path.Combine(homeDoEstado, ".claude");
                Directory.CreateDirectory(diretorio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (new DirectoryInfo(diretorio).LinkTarget is not null)
                    throw new AgentProcessStartException("Diretório da credencial do sandbox é um link; credencial não gravada.");
                EscreverNovo(Path.Combine(diretorio, ".credentials.json"), conteudo);
                return vence;
            default:
                throw new AgentProcessStartException("Tipo de credencial do sandbox desconhecido.");
        }
    }

    internal static (string Conteudo, DateTimeOffset Vencimento) DoClaude(string origem, DateTimeOffset agora, TimeSpan validadeMinima)
    {
        JsonObject oauth;
        try
        {
            if (new FileInfo(origem).LinkTarget is not null)
                throw new CredencialDoSandboxInsuficienteException("A credencial do Claude no host é um link; sessão recusada.");
            oauth = JsonNode.Parse(File.ReadAllText(origem))?["claudeAiOauth"] as JsonObject
                ?? throw new CredencialDoSandboxInsuficienteException("Credencial do Claude no host sem claudeAiOauth.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new CredencialDoSandboxInsuficienteException("Credencial do Claude no host ausente ou ilegível (" + exception.GetType().Name + ").");
        }
        if (oauth["accessToken"] is not JsonValue token || token.GetValueKind() != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(token.GetValue<string>()))
            throw new CredencialDoSandboxInsuficienteException("Credencial do Claude no host sem access token.");
        if (oauth["expiresAt"] is not JsonValue expira || expira.GetValueKind() != JsonValueKind.Number ||
            !expira.TryGetValue<long>(out var milissegundos))
            throw new CredencialDoSandboxInsuficienteException("Credencial do Claude no host sem vencimento.");
        // Fora do intervalo do DateTimeOffset, a conversão lançaria fora deste tratamento e derrubaria a conferência (#512).
        if (milissegundos < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() || milissegundos > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            throw new CredencialDoSandboxInsuficienteException("Credencial do Claude no host com vencimento fora do intervalo de datas.");
        var vencimento = DateTimeOffset.FromUnixTimeMilliseconds(milissegundos);
        if (vencimento - agora < validadeMinima)
            throw new CredencialDoSandboxInsuficienteException(
                $"O access token do Claude vence em {Math.Max(0, (vencimento - agora).TotalMinutes):F0} min, menos que os " +
                $"{validadeMinima.TotalMinutes:F0} min que a sessão exige. Renove o login no host antes; o sandbox não renova.", vencimento);
        var minima = new JsonObject();
        foreach (var campo in CamposDoClaude)
            if (oauth[campo] is { } valor) minima[campo] = valor.DeepClone();
        return (new JsonObject { ["claudeAiOauth"] = minima }.ToJsonString(), vencimento);
    }

    // Credencial mínima do token de longa duração (#513, AD-170), no formato do arquivo de login da CLI: só o token, o vencimento da
    // referência e o escopo de inferência, sem refresh token. Nunca é gravada em disco: vai ao pipe da entrega por descritor.
    internal static byte[] DoTokenDeLongaDuracao(TokenDeLongaDuracao token) =>
        System.Text.Encoding.UTF8.GetBytes(new JsonObject
        {
            ["claudeAiOauth"] = new JsonObject
            {
                ["accessToken"] = token.Token, ["expiresAt"] = token.VenceEm.ToUnixTimeMilliseconds(),
                ["scopes"] = new JsonArray("user:inference")
            }
        }.ToJsonString());

    // Arquivo novo (nunca sobrescreve nem segue link existente), 0600.
    private static void EscreverNovo(string caminho, string conteudo)
    {
        using var arquivo = new FileStream(caminho, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        arquivo.Write(System.Text.Encoding.UTF8.GetBytes(conteudo));
    }
}
