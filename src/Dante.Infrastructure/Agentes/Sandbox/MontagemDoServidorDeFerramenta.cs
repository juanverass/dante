using System.Diagnostics;
using System.Text.RegularExpressions;
using Dante.Application.Agentes;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Segundo sandbox da leitura isolada (#401, AD-105): o processo que interpreta o MCP de um servidor concedido roda fora
// do Worker e fora do sandbox do agente, num bubblewrap próprio:
// - todos os namespaces, sem rede, nova sessão, sem namespace de usuário aninhado;
// - ambiente vazio, exceto os valores desta sessão (o token do canal) e HOME/TMPDIR no /tmp privado;
// - /usr do host só leitura; /etc só com o necessário ao runtime .NET; /tmp privado;
// - só leitura, no mesmo caminho do host, apenas os diretórios do runtime e do executável, com a configuração do host
//   (appsettings) trocada por arquivo vazio; nada da home além deles, nenhum banco, nenhum socket da supervisão;
// - os sockets da sessão (o pipe exclusivo da AD-56) no /tmp privado, onde o processo os procura;
// - --remount-ro de / no fim: nada gravável além do /tmp privado.
// Sem --die-with-parent pelo mesmo motivo do sandbox do agente (o .NET lança de uma thread do pool). O processo termina
// quando a ponte o mata ao encerrar a sessão, quando perde o stdio (o Worker morreu) ou quando o pipe da sessão some.
internal static partial class MontagemDoServidorDeFerramenta
{
    private static readonly string[] EtcDoRuntime = ["/etc/dotnet", "/etc/alternatives", "/etc/ld.so.cache", "/etc/localtime"];

    internal static IReadOnlyList<string> Argumentos(ServidorDeFerramentaDoSandbox servidor)
    {
        var a = new List<string>
        {
            "--unshare-all", "--unshare-user", "--disable-userns", "--new-session",
            "--ro-bind", "/usr", "/usr",
            "--symlink", "usr/bin", "/bin", "--symlink", "usr/sbin", "/sbin",
            "--symlink", "usr/lib", "/lib", "--symlink", "usr/lib64", "/lib64",
            "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp", "--dir", "/etc"
        };
        foreach (var caminho in EtcDoRuntime) a.AddRange(["--ro-bind-try", caminho, caminho]);
        foreach (var diretorio in servidor.Diretorios) a.AddRange(["--ro-bind", diretorio, diretorio]);
        foreach (var oculto in servidor.Ocultos) a.AddRange(["--ro-bind", "/dev/null", oculto]);
        foreach (var socket in servidor.Sockets) a.AddRange(["--ro-bind", socket.Origem, socket.Destino]);
        a.AddRange(["--remount-ro", "/", "--chdir", "/tmp", "--hostname", "dante-mcp", "--", servidor.Executavel]);
        a.AddRange(servidor.Argumentos);
        return a;
    }

    internal static ProcessStartInfo Inicio(string bubblewrap, ServidorDeFerramentaDoSandbox servidor)
    {
        var inicio = new ProcessStartInfo(bubblewrap)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = "/",
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        inicio.Environment.Clear();
        foreach (var (nome, valor) in servidor.Ambiente) inicio.Environment[nome] = valor;
        inicio.Environment["HOME"] = "/tmp";
        inicio.Environment["TMPDIR"] = "/tmp";
        inicio.Environment["DOTNET_EnableDiagnostics"] = "0";
        foreach (var argumento in Argumentos(servidor)) inicio.ArgumentList.Add(argumento);
        return inicio;
    }

    // Conferido no host antes de qualquer estado: caminhos absolutos, reais e existentes; nenhum diretório que exponha a
    // home inteira, o estado dos sandboxes, o /run (supervisão, runtime do usuário) ou a raiz; ambiente só com nomes
    // simples, sem os reservados pelo sandbox nem credencial do host.
    internal static void Conferir(ServidorDeFerramentaDoSandbox? servidor, string homeDoHost, string raizDoEstado)
    {
        if (servidor is null || servidor.Argumentos is null || servidor.Argumentos.Any(argumento => argumento is null) ||
            servidor.Ambiente is null || servidor.Diretorios is null || servidor.Ocultos is null || servidor.Sockets is null)
            throw Recusa("descrição incompleta");
        var diretorios = servidor.Diretorios.ToArray();
        foreach (var diretorio in diretorios)
        {
            if (!Real(diretorio) || !Directory.Exists(diretorio)) throw Recusa("diretório inexistente ou com link");
            if (diretorio == "/" || diretorio.StartsWith("/usr/", StringComparison.Ordinal) || diretorio == "/usr" ||
                new[] { homeDoHost, raizDoEstado, "/run", "/tmp", "/home", "/etc", "/var/run" }.Any(protegido =>
                    CaminhosDoSandbox.Contem(diretorio, Path.GetFullPath(protegido))) ||
                CaminhosDoSandbox.Contem(Path.GetFullPath(raizDoEstado), diretorio))
                throw Recusa("diretório fora do permitido");
        }
        if (diretorios.Distinct(StringComparer.Ordinal).Count() != diretorios.Length ||
            diretorios.Any(a => diretorios.Any(b => a != b && CaminhosDoSandbox.Contem(a, b))))
            throw Recusa("diretórios repetidos ou aninhados");
        if (!Path.IsPathFullyQualified(servidor.Executavel) || !File.Exists(servidor.Executavel) ||
            !(servidor.Executavel.StartsWith("/usr/", StringComparison.Ordinal) ||
              (Real(servidor.Executavel) && diretorios.Any(d => CaminhosDoSandbox.Contem(d, servidor.Executavel)))))
            throw Recusa("executável fora do /usr e dos diretórios do servidor");
        foreach (var oculto in servidor.Ocultos)
            if (!Real(oculto) || !File.Exists(oculto) || !diretorios.Any(d => CaminhosDoSandbox.Contem(d, oculto)))
                throw Recusa("arquivo oculto fora dos diretórios do servidor");
        foreach (var socket in servidor.Sockets)
            if (socket is null || !Real(socket.Origem) || !File.Exists(socket.Origem) || !DestinoDoSocket().IsMatch(socket.Destino))
                throw Recusa("socket da sessão inválido");
        if (servidor.Sockets.Select(socket => socket.Destino).Distinct(StringComparer.Ordinal).Count() != servidor.Sockets.Count)
            throw Recusa("sockets da sessão repetidos");
        if (servidor.Ambiente.Keys.Any(nome => !NomeDeVariavel().IsMatch(nome) ||
                nome is "HOME" or "TMPDIR" or "PATH" or "DOTNET_EnableDiagnostics" || nome.StartsWith("LD_", StringComparison.Ordinal)) ||
            servidor.Ambiente.Values.Any(valor => valor is null) ||
            PoliticaDeAmbienteDosAgentes.ConferirBindings(servidor.Ambiente) is not null)
            throw Recusa("ambiente do servidor inválido");
    }

    private static bool Real(string caminho)
    {
        if (string.IsNullOrWhiteSpace(caminho) || !Path.IsPathFullyQualified(caminho) || Path.GetFullPath(caminho) != caminho ||
            (caminho.EndsWith('/') && caminho != "/"))
            return false;
        try { CaminhosDoSandbox.SemLinks(caminho, "Servidor de ferramentas"); return true; }
        catch (AgentProcessStartException) { return false; }
    }

    private static AgentProcessStartException Recusa(string motivo) =>
        new($"Servidor de ferramentas do sandbox recusado ({motivo}); sessão recusada.");

    [GeneratedRegex(@"^/tmp/(?!\.\.?$)[A-Za-z0-9._-]{1,200}$")]
    private static partial Regex DestinoDoSocket();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex NomeDeVariavel();
}
