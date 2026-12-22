using System.Reflection;
using Dante.Infrastructure.Agentes.Sandbox;

namespace Dante.Worker.Sessions;

// O processo servidor de uma ferramenta na leitura isolada (#401, AD-105): este mesmo executável no modo stdio do
// servidor (--mcp-brain, --mcp-coordenacao, --mcp-planilhas ou --mcp-conectores com --pipe), que só encaminha tools/call ao Worker pelo
// pipe exclusivo da sessão (AD-56). O sandbox de SO o roda num bubblewrap próprio; aqui só se diz o que ele precisa ver:
// - o executável e os diretórios do runtime e da aplicação, só leitura, com a configuração do host (appsettings) oculta;
// - o socket do pipe da sessão, no /tmp privado dele, onde o NamedPipeClientStream o procura;
// - no ambiente, só o que a sessão já entregava ao processo stdio (o token do canal) e o DOTNET_ROOT do host, quando há.
public static class ServidorConfinadoDoWorker
{
    public static ServidorDeFerramentaDoSandbox Para((string Command, IReadOnlyList<string> Prefix)? comando,
        IReadOnlyList<string> argumentos, IReadOnlyList<string> pipes, IReadOnlyDictionary<string, string>? ambiente = null)
    {
        var (executavel, prefixo) = comando ?? DoProcesso();
        var real = Real(executavel);
        var variaveis = new Dictionary<string, string>(ambiente ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        var diretorios = new List<string>();
        if (!real.StartsWith("/usr/", StringComparison.Ordinal)) diretorios.Add(Path.GetDirectoryName(real)!);
        foreach (var argumento in prefixo.Where(argumento => argumento.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            diretorios.Add(Path.GetDirectoryName(Real(argumento))!);
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } raiz && Path.IsPathFullyQualified(raiz))
        {
            var dotnet = Real(raiz).TrimEnd('/');
            variaveis["DOTNET_ROOT"] = dotnet;
            if (!dotnet.StartsWith("/usr/", StringComparison.Ordinal)) diretorios.Add(dotnet);
        }
        // Só os mais externos: um diretório dentro de outro já está montado.
        var unicos = diretorios.Distinct(StringComparer.Ordinal).ToArray();
        unicos = unicos.Where(d => !unicos.Any(outro => outro != d && d.StartsWith(outro + "/", StringComparison.Ordinal))).ToArray();
        var ocultos = unicos.SelectMany(d => Directory.EnumerateFiles(d, "appsettings*.json", SearchOption.TopDirectoryOnly))
            .Where(arquivo => new FileInfo(arquivo).LinkTarget is null).Order(StringComparer.Ordinal).ToArray();
        return new ServidorDeFerramentaDoSandbox(real, [.. prefixo.Select(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? Real(p) : p), .. argumentos])
        {
            Ambiente = variaveis,
            Diretorios = unicos,
            Ocultos = ocultos,
            Sockets = pipes.Select(pipe => new SocketDaSessao(Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipe),
                "/tmp/CoreFxPipe_" + pipe)).ToArray()
        };
    }

    // O apphost (Dante.Worker) roda direto; sob "dotnet Dante.Worker.dll", a dll vai como primeiro argumento.
    internal static (string Command, IReadOnlyList<string> Prefix) DoProcesso()
    {
        var processo = Environment.ProcessPath ?? throw new InvalidOperationException("Executável do Worker desconhecido.");
        var entrada = Assembly.GetEntryAssembly()?.Location;
        return Path.GetFileNameWithoutExtension(processo).Equals("dotnet", StringComparison.OrdinalIgnoreCase) && entrada is { Length: > 0 }
            ? (processo, [entrada])
            : (processo, []);
    }

    // Caminho final, sem link: o bubblewrap monta o arquivo conferido, nunca o link.
    private static string Real(string caminho)
    {
        var completo = Path.GetFullPath(caminho);
        var info = new FileInfo(completo);
        if (!info.Exists) return Directory.Exists(completo) && new DirectoryInfo(completo).LinkTarget is not null
            ? new DirectoryInfo(completo).ResolveLinkTarget(returnFinalTarget: true)!.FullName : completo;
        return info.LinkTarget is null ? completo : info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? completo;
    }
}
