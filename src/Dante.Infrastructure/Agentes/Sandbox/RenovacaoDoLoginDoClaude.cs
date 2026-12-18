using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Domain.Agentes;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Renovação preventiva do login do Claude no host (AD-141), antes de despachar uma sessão de escrita cuja credencial mínima
// não duraria o prazo da sessão. Usa o fluxo suportado pelo Claude Code: `claude auth login` com
// CLAUDE_CODE_OAUTH_REFRESH_TOKEN e CLAUDE_CODE_OAUTH_SCOPES troca o refresh token sem navegador e grava o login novo no
// diretório de configuração do host. Garantias:
// - o refresh token sai do arquivo do host só para o ambiente deste processo do host, nunca para um sandbox, log ou mensagem;
// - o processo não herda o ambiente do Worker: recebe a allowlist da política de ambiente dos agentes (#348) e o refresh token;
// - uma troca de cada vez: semáforo neste processo e lock exclusivo de arquivo entre processos do D.A.N.T.E. (a própria CLI
//   coordena com as demais instâncias dela); o refresh token só vale uma vez;
// - a troca revoga o access token anterior (medido com o Claude Code 2.1.352): quem chama garante que nenhuma sessão de
//   escrita em andamento usa a cópia dele (ControleDeContas só renova sem escrita reservada ou ativa da conta);
// - sucesso só quando o arquivo do host passa a ter um access token novo com vencimento posterior ao anterior.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class RenovacaoDoLoginDoClaude(TimeSpan? prazo = null,
    Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<int>>? executar = null)
{
    internal const string ArquivoDeLock = ".dante-renovacao.lock";
    private static readonly TimeSpan PrazoPadrao = TimeSpan.FromSeconds(90);
    private readonly SemaphoreSlim uma = new(1, 1);
    private readonly Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<int>> executar = executar ?? ExecutarAsync;
    private readonly TimeSpan prazo = prazo ?? PrazoPadrao;

    // Nulo quando renovou; senão o motivo, sem segredo.
    internal async Task<string?> RenovarAsync(string executavel, string origem, string homeDoHost, CancellationToken cancellationToken)
    {
        await uma.WaitAsync(cancellationToken);
        try
        {
            var diretorio = Path.GetDirectoryName(origem)!;
            FileStream trava;
            try
            {
                var caminhoDaTrava = Path.Combine(diretorio, ArquivoDeLock);
                if (File.Exists(caminhoDaTrava) && new FileInfo(caminhoDaTrava).LinkTarget is not null)
                    return "o lock da renovação é um link";
                trava = new FileStream(caminhoDaTrava, new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            }
            catch (IOException)
            {
                return "outro processo do D.A.N.T.E. está renovando o login";
            }
            catch (UnauthorizedAccessException)
            {
                return "sem permissão para o lock da renovação";
            }
            await using (trava)
            {
                if (Ler(origem) is not { } antes) return "credencial do Claude no host ausente ou ilegível";
                if (antes.RefreshToken is null) return "a credencial do Claude no host não tem refresh token; faça login no host";
                if (antes.Escopos is null) return "a credencial do Claude no host não informa os escopos";

                var inicio = new ProcessStartInfo(executavel)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = homeDoHost
                };
                inicio.ArgumentList.Add("auth");
                inicio.ArgumentList.Add("login");
                // Ambiente do zero (#348): só a allowlist do host, nunca credenciais do Worker (banco, GitHub App, CI, Telegram).
                // Credencial alternativa do Claude mudaria a conta usada pela CLI; o diretório de configuração é o da origem.
                if (!PoliticaDeAmbienteDosAgentes.TryMontar(AgentKind.Claude, inicio.Environment.AsReadOnly(), null, out var ambiente, out _))
                    return "o ambiente da renovação não pôde ser montado";
                inicio.Environment.Clear();
                foreach (var (nome, valor) in ambiente)
                    if (nome is not ("ANTHROPIC_API_KEY" or "CLAUDE_CONFIG_DIR")) inicio.Environment[nome] = valor;
                inicio.Environment["HOME"] = homeDoHost;
                if (!string.Equals(diretorio, Path.Combine(homeDoHost, ".claude"), StringComparison.Ordinal))
                    inicio.Environment["CLAUDE_CONFIG_DIR"] = diretorio;
                inicio.Environment["CLAUDE_CODE_OAUTH_REFRESH_TOKEN"] = antes.RefreshToken;
                inicio.Environment["CLAUDE_CODE_OAUTH_SCOPES"] = antes.Escopos;

                int saida;
                try
                {
                    saida = await executar(inicio, prazo, cancellationToken);
                }
                catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    return "a CLI do Claude não pôde ser iniciada no host";
                }
                catch (TimeoutException)
                {
                    return $"a CLI do Claude não renovou o login em {prazo.TotalSeconds:F0} s";
                }
                var depois = Ler(origem);
                if (depois is not null && depois.AccessToken != antes.AccessToken && depois.VenceEm > antes.VenceEm) return null;
                return saida == 0 ? "a CLI do Claude terminou sem gravar um login novo" : $"a CLI do Claude recusou a renovação (saída {saida})";
            }
        }
        finally
        {
            uma.Release();
        }
    }

    private sealed record Login(string? AccessToken, long VenceEm, string? RefreshToken, string? Escopos);

    private static Login? Ler(string origem)
    {
        try
        {
            if (new FileInfo(origem).LinkTarget is not null) return null;
            if (JsonNode.Parse(File.ReadAllText(origem))?["claudeAiOauth"] is not JsonObject oauth) return null;
            var escopos = oauth["scopes"] is JsonArray lista
                ? string.Join(' ', lista.Select(e => e is JsonValue v && v.TryGetValue<string>(out var t) ? t : null)
                    .Where(t => !string.IsNullOrWhiteSpace(t)))
                : null;
            return new Login(Texto(oauth["accessToken"]), oauth["expiresAt"] is JsonValue e && e.TryGetValue<long>(out var ms) ? ms : 0,
                Texto(oauth["refreshToken"]), string.IsNullOrWhiteSpace(escopos) ? null : escopos);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? Texto(JsonNode? no) =>
        no is JsonValue valor && valor.TryGetValue<string>(out var texto) && !string.IsNullOrWhiteSpace(texto) ? texto : null;

    // Sem shell e sem guardar a saída: a CLI pode escrever dados da conta, que não vão para log.
    private static async Task<int> ExecutarAsync(ProcessStartInfo inicio, TimeSpan prazo, CancellationToken cancellationToken)
    {
        using var processo = Process.Start(inicio) ?? throw new InvalidOperationException("Processo não iniciado.");
        using var limite = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limite.CancelAfter(prazo);
        try
        {
            processo.StandardInput.Close();
            var saida = processo.StandardOutput.BaseStream.CopyToAsync(Stream.Null, limite.Token);
            var erro = processo.StandardError.BaseStream.CopyToAsync(Stream.Null, limite.Token);
            await processo.WaitForExitAsync(limite.Token);
            // Um neto da CLI pode segurar os pipes depois da saída: o resultado é o código de saída e o arquivo.
            await Task.WhenAny(Task.WhenAll(saida, erro), Task.Delay(TimeSpan.FromSeconds(2), limite.Token));
            return processo.ExitCode;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
        finally
        {
            try { if (!processo.HasExited) processo.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
    }
}
