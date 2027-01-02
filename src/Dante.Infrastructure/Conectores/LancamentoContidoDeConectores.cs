using System.Diagnostics;
using System.Globalization;
using Dante.Application.Conectores;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;

namespace Dante.Infrastructure.Conectores;

// Lançamento do processo de um conector stdio (#404, AD-117). O servidor é de terceiro e não confiável, e roda com o usuário
// do Worker: limpar o ambiente não basta, porque ele ainda leria qualquer arquivo que o Worker lê (credenciais de CLI, chave
// da App, catálogo, estado). Por isso o processo roda sempre:
// * num scope systemd próprio (o mesmo mecanismo dos agentes e da validação), com prazo, memória sem swap e tarefas do
//   arquivo do conector; sem Linux ou sem contenção estrita no processo, recusa;
// * dentro do bubblewrap, com a forma do sandbox da validação (AD-98): todos os namespaces, sem rede, sem namespace de
//   usuário aninhado, sem capacidades, nova sessão. O sistema de arquivos é só /usr (leitura), um /etc mínimo (TLS, .NET,
//   ld.so), /proc, /dev e /tmp privados, o diretório temporário do conector (gravável, HOME e TMPDIR dele), o executável e os
//   diretórios de "leitura" declarados pelo dono, ambos só leitura. /home, o estado do D.A.N.T.E. e o catálogo não existem
//   lá dentro. Sem bubblewrap, recusa: não existe lançamento sem o sandbox.
// Recusas antes de executar qualquer coisa são FalhaNoConectorException com motivo do D.A.N.T.E. (sem caminho do arquivo).
internal sealed class LancamentoContidoDeConectores(string diretorioDoCatalogo, string homeDoHost,
    string bubblewrap = LancamentoContidoDeConectores.BubblewrapPadrao, bool? contencaoEstrita = null,
    IReadOnlyList<string>? referenciasProtegidas = null)
{
    internal const string BubblewrapPadrao = "/usr/bin/bwrap";

    // Folga do scope sobre o prazo da conversa: quem encerra primeiro é o cliente; o RuntimeMaxSec é a rede de segurança.
    private const int FolgaSegundos = 10;

    // Diretórios do host que nunca são "leitura" de um conector: o próprio sistema (já montado ou sensível) e as raízes que
    // conteriam a home inteira.
    private static readonly string[] Reservados = ["/usr", "/bin", "/sbin", "/lib", "/lib64", "/etc", "/proc", "/dev", "/sys",
        "/run", "/boot", "/var", "/root", "/home", "/tmp", "/opt", "/srv", "/mnt", "/media", "/snap"];

    // Sistemas de arquivos sintéticos do host: nenhuma subárvore deles é montada para o conector, nem como leitura nem
    // pelo caminho do executável. Um /proc/<pid> do Worker exporia o environ e os descritores dele (ninguém passa por
    // link ali, então a verificação de links não bastaria); o sandbox já tem /proc e /dev próprios.
    private static readonly string[] Sinteticos = ["/proc", "/sys", "/dev"];

    // Arquivos de /etc do host necessários para TLS, .NET e o carregador; montados só se existirem.
    private static readonly string[] EtcDoHost = ["/etc/ssl", "/etc/ca-certificates", "/etc/dotnet", "/etc/alternatives",
        "/etc/ld.so.cache", "/etc/localtime"];

    internal Task<ProcessoContido> IniciarAsync(ProcessStartInfo inicio, DefinicaoDeConector conector,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inicio);
        ArgumentNullException.ThrowIfNull(conector);
        if (!(contencaoEstrita ?? (OperatingSystem.IsLinux() && OpcoesContencaoAgentes.EstritaNoAmbiente)))
            throw new AgentProcessStartException("Conector stdio exige contenção estrita (Linux com systemd); nada foi executado.");
        if (!File.Exists(bubblewrap))
            throw new FalhaNoConectorException("O conector stdio exige o sandbox de SO (bubblewrap), ausente no host; nada foi executado.");
        var noSandbox = NoSandbox(inicio, Argumentos(inicio, conector, diretorioDoCatalogo, homeDoHost), bubblewrap);
        // Nenhum diretório de leitura do conector alcança a referência do token de longa duração (#513, AD-170).
        if (OperatingSystem.IsLinux() &&
            AlcanceDaReferencia.Conferir(referenciasProtegidas ?? [], noSandbox.ArgumentList.ToArray()) is not null)
            throw new FalhaNoConectorException("O conector stdio montaria a referência do token de longa duração; nada foi executado.");
        return ContencaoSystemd.IniciarAsync(noSandbox, cancellationToken, propriedades: Propriedades(conector.Limites));
    }

    internal static IReadOnlyList<string> Propriedades(LimitesDoConector limites) =>
    [
        "RuntimeMaxSec=" + (limites.PrazoSegundos + FolgaSegundos).ToString(CultureInfo.InvariantCulture) + "s",
        "MemoryMax=" + (limites.MemoriaMiB * 1024L * 1024).ToString(CultureInfo.InvariantCulture),
        "MemorySwapMax=0",
        "TasksMax=" + limites.Tarefas.ToString(CultureInfo.InvariantCulture),
        "CollectMode=inactive-or-failed"
    ];

    // O mesmo início (ambiente fechado, canais, diretório), com o bubblewrap no lugar do executável. O argv do bwrap só tem
    // caminhos e os argumentos fixos do arquivo: a credencial continua só no ambiente.
    private static ProcessStartInfo NoSandbox(ProcessStartInfo inicio, IReadOnlyList<string> argumentos, string bubblewrap)
    {
        var sandbox = new ProcessStartInfo(bubblewrap)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = inicio.WorkingDirectory,
            RedirectStandardInput = inicio.RedirectStandardInput, RedirectStandardOutput = inicio.RedirectStandardOutput,
            RedirectStandardError = inicio.RedirectStandardError, StandardInputEncoding = inicio.StandardInputEncoding,
            StandardOutputEncoding = inicio.StandardOutputEncoding, StandardErrorEncoding = inicio.StandardErrorEncoding
        };
        sandbox.Environment.Clear();
        foreach (var (nome, valor) in inicio.Environment) sandbox.Environment[nome] = valor;
        foreach (var argumento in argumentos) sandbox.ArgumentList.Add(argumento);
        return sandbox;
    }

    // Argumentos do bubblewrap. Recusa (FalhaNoConectorException) leitura ou executável que abriria arquivos do Worker:
    // link em qualquer componente (o bwrap seguiria o link), diretório inexistente, de sistema, a home ou um ancestral dela,
    // algo que contenha o estado do D.A.N.T.E. (~/.dante) ou esteja nele (credenciais das sessões, validação, modelos), com
    // exceção das worktrees, ou que se sobreponha ao catálogo dos conectores.
    internal static IReadOnlyList<string> Argumentos(ProcessStartInfo inicio, DefinicaoDeConector conector,
        string diretorioDoCatalogo, string homeDoHost)
    {
        if (conector.Transporte != TransporteDoConector.Stdio || conector.Executavel is not { } executavel)
            throw new FalhaNoConectorException("Só o conector stdio é lançado; nada foi executado.");
        var temporario = Real(inicio.WorkingDirectory, "O diretório temporário do conector");
        var catalogo = Path.GetFullPath(diretorioDoCatalogo).TrimEnd('/');
        var estado = Path.Combine(homeDoHost, ".dante");
        var worktrees = Path.Combine(estado, "worktrees");
        if (Sintetico(executavel))
            throw new FalhaNoConectorException("O executável do conector está num sistema de arquivos sintético do host; nada foi executado.");
        var leitura = conector.Leitura.Select(d => Real(d, "Um diretório de leitura do conector")).ToArray();
        foreach (var diretorio in leitura.Append(temporario))
            if (Reservados.Contains(diretorio, StringComparer.Ordinal) || Sintetico(diretorio) ||
                CaminhosDoSandbox.Contem(diretorio, homeDoHost) ||
                CaminhosDoSandbox.Contem(diretorio, estado) || CaminhosDoSandbox.Contem(diretorio, catalogo) ||
                CaminhosDoSandbox.Contem(catalogo, diretorio) ||
                (CaminhosDoSandbox.Contem(estado, diretorio) && !CaminhosDoSandbox.Contem(worktrees, diretorio)))
                throw new FalhaNoConectorException(
                    "Um diretório visível ao conector é abrangente demais (sistema, home do host, estado do D.A.N.T.E. ou catálogo); " +
                    "nada foi executado.");
        foreach (var diretorio in leitura)
            if (CaminhosDoSandbox.Contem(diretorio, temporario) || CaminhosDoSandbox.Contem(temporario, diretorio))
                throw new FalhaNoConectorException("Um diretório de leitura do conector se sobrepõe ao temporário; nada foi executado.");

        var a = new List<string>
        {
            "--unshare-all", "--unshare-user", "--disable-userns", "--new-session", "--cap-drop", "ALL",
            "--ro-bind", "/usr", "/usr",
            "--symlink", "usr/bin", "/bin", "--symlink", "usr/sbin", "/sbin", "--symlink", "usr/lib", "/lib",
            "--symlink", "usr/lib64", "/lib64", "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp", "--dir", "/etc"
        };
        foreach (var caminho in EtcDoHost) a.AddRange(["--ro-bind-try", caminho, caminho]);
        foreach (var diretorio in leitura) a.AddRange(["--ro-bind", diretorio, diretorio]);
        // Fora do /usr e da leitura declarada, só o arquivo do executável aparece, nunca o diretório dele.
        if (!CaminhosDoSandbox.Contem("/usr", executavel) && !leitura.Any(d => CaminhosDoSandbox.Contem(d, executavel)))
        {
            ArquivoReal(executavel);
            if (CaminhosDoSandbox.Contem(estado, executavel) || CaminhosDoSandbox.Contem(catalogo, executavel) ||
                CaminhosDoSandbox.Contem(temporario, executavel))
                throw new FalhaNoConectorException("O executável do conector está no estado do D.A.N.T.E.; nada foi executado.");
            a.AddRange(["--ro-bind", executavel, executavel]);
        }
        a.AddRange(["--bind", temporario, temporario, "--remount-ro", "/", "--chdir", temporario, "--hostname", "conector",
            "--", executavel]);
        a.AddRange(inicio.ArgumentList);
        return a;
    }

    private static bool Sintetico(string caminho) =>
        Sinteticos.Any(raiz => CaminhosDoSandbox.Contem(raiz, Path.GetFullPath(caminho)));

    private static string Real(string? diretorio, string papel)
    {
        try { return CaminhosDoSandbox.DiretorioReal(diretorio ?? "", papel); }
        catch (AgentProcessStartException)
        {
            throw new FalhaNoConectorException($"{papel} não existe, não é normalizado ou passa por link; nada foi executado.");
        }
    }

    private static void ArquivoReal(string executavel)
    {
        try { CaminhosDoSandbox.SemLinks(executavel, "Executável do conector"); }
        catch (AgentProcessStartException)
        {
            throw new FalhaNoConectorException("O executável do conector passa por link; nada foi executado.");
        }
        if (!File.Exists(executavel) || Path.GetFullPath(executavel) != executavel)
            throw new FalhaNoConectorException("O executável do conector não existe ou não é normalizado; nada foi executado.");
    }
}
