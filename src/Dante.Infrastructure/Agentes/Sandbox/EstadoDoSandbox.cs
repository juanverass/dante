using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Estado efêmero de uma sessão em <raiz>/<id> (0700): home/ (HOME do agente, com a credencial mínima), etc/ (/etc
// sintético), ponte/ (scripts da ponte de rede e do repassador de ferramentas), egress/ (socket do proxy), mcp/ (sockets da
// ponte de ferramentas, #401) e trabalho/ (o diretório vazio próprio da leitura isolada). O mesmo id nomeia o scope
// dante-agent-<id>.scope, então a limpeza de órfãos sabe se a sessão ainda existe. Enquanto a sessão vive, o Worker
// mantém <raiz>/<id>.trava aberta com exclusividade.
// A remoção nunca segue link: o agente pode ter trocado qualquer coisa do HOME por um link para fora (spike #335,
// c8d720a); um link é apagado como link, e diretórios reais recebem permissão do dono antes de serem esvaziados.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed partial class EstadoDoSandbox : IDisposable
{
    private const UnixFileMode SoDono = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private FileStream? trava;

    private EstadoDoSandbox(string raiz, string id, FileStream trava)
    {
        Raiz = raiz;
        Id = id;
        Caminho = Path.Combine(raiz, id);
        this.trava = trava;
    }

    public string Raiz { get; }
    public string Id { get; }
    public string Caminho { get; }
    public string Home => Path.Combine(Caminho, "home");
    public string Socket => Path.Combine(Caminho, "egress", "egress.sock");
    public string Ferramentas => Path.Combine(Caminho, "mcp");
    public string Trabalho => Path.Combine(Caminho, "trabalho");
    public string Unidade => "dante-agent-" + Id + ".scope";

    internal static EstadoDoSandbox Criar(string raiz, uint uid, uint gid)
    {
        CriarRaiz(raiz);
        var id = Guid.NewGuid().ToString("N");
        // A trava nasce com outro nome e só aparece como <id>.trava já segura (o flock acompanha o inode no rename): nenhuma
        // sondagem vê a trava de uma sessão que está nascendo livre entre a criação do arquivo e o flock.
        var nova = Path.Combine(raiz, id + Nova);
        var trava = new FileStream(nova, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        try { File.Move(nova, Path.Combine(raiz, id + ".trava"), overwrite: false); }
        catch
        {
            trava.Dispose();
            File.Delete(nova);
            throw;
        }
        var estado = new EstadoDoSandbox(raiz, id, trava);
        try
        {
            Directory.CreateDirectory(estado.Caminho, SoDono);
            foreach (var sub in new[] { "home", "etc", "ponte", "egress", "mcp", "trabalho" })
                Directory.CreateDirectory(Path.Combine(estado.Caminho, sub), SoDono);
            Escrever(Path.Combine(estado.Caminho, "etc", "passwd"),
                $"{AmbienteDoSandbox.Usuario}:x:{uid}:{gid}:{AmbienteDoSandbox.Usuario}:{AmbienteDoSandbox.Home}:/usr/bin/bash\n");
            Escrever(Path.Combine(estado.Caminho, "etc", "group"), $"{AmbienteDoSandbox.Usuario}:x:{gid}:\n");
            Escrever(Path.Combine(estado.Caminho, "etc", "hosts"), "127.0.0.1 localhost\n::1 localhost\n");
            Escrever(Path.Combine(estado.Caminho, "etc", "nsswitch.conf"), "passwd: files\ngroup: files\nhosts: files\n");
            Escrever(Path.Combine(estado.Caminho, "ponte", "ponte.py"), PonteDeEgress.Script);
            Escrever(Path.Combine(estado.Caminho, "ponte", "mcp.py"), PonteDeFerramentas.Script);
            return estado;
        }
        catch
        {
            estado.Remover();
            throw;
        }
    }

    // Áreas de trabalho que esta sessão monta (#414, AD-107), gravadas no topo do estado (que o agente não vê) antes de
    // qualquer scope existir: "nenhuma", ou "area <caminho>" e uma linha "entrada <caminho>" por entrada. Depois de uma queda
    // do Worker, as travas das áreas se fecham com o processo, mas o scope pode sobreviver; é este registro que diz qual
    // área um scope sem dono ainda pode estar escrevendo ou lendo.
    internal void RegistrarMontagens(string? area, IReadOnlyList<string> entradas)
    {
        if (area is null && entradas.Count > 0) throw new ArgumentException("Entradas sem área de trabalho.", nameof(entradas));
        if (new[] { area }.Concat(entradas).Any(caminho => caminho is not null && caminho.Contains('\n')))
            throw new AgentProcessStartException("Caminho de área de trabalho com quebra de linha; sessão recusada.");
        Escrever(Path.Combine(Caminho, Montagens), area is null ? "nenhuma\n"
            : string.Concat(new[] { "area " + area }.Concat(entradas.Select(entrada => "entrada " + entrada)).Select(linha => linha + "\n")));
    }

    // Área e entradas registradas por uma sessão; nulo quando o registro falta ou não se lê (sessão anterior a ele, queda
    // entre a criação do estado e o registro, ou arquivo adulterado): quem chama trata como montagem desconhecida.
    internal static (string? Area, IReadOnlyList<string> Entradas)? MontagensDe(string raiz, string id)
    {
        if (!FormatoDoId().IsMatch(id)) return null;
        var caminho = Path.Combine(raiz, id, Montagens);
        try
        {
            var info = new FileInfo(caminho);
            if (!info.Exists || info.LinkTarget is not null) return null;
            var linhas = File.ReadAllText(caminho).Split('\n');
            if (linhas.Length < 2 || linhas[^1] != "") return null;
            linhas = linhas[..^1];
            if (linhas is ["nenhuma"]) return (null, []);
            if (!linhas[0].StartsWith("area ", StringComparison.Ordinal) ||
                linhas.Skip(1).Any(linha => !linha.StartsWith("entrada ", StringComparison.Ordinal))) return null;
            return (linhas[0]["area ".Length..], linhas.Skip(1).Select(linha => linha["entrada ".Length..]).ToArray());
        }
        catch (Exception falha) when (falha is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private const string Montagens = "montagens";
    private const string Nova = ".trava-nova";

    private static void CriarRaiz(string raiz)
    {
        var pai = Path.GetDirectoryName(raiz) ?? throw new AgentProcessStartException("Raiz do estado do sandbox inválida.");
        CaminhosDoSandbox.SemLinks(pai, "Raiz do estado do sandbox");
        Directory.CreateDirectory(raiz, SoDono);
        var info = new DirectoryInfo(raiz);
        if (info.LinkTarget is not null) throw new AgentProcessStartException("Raiz do estado do sandbox é um link.");
        // Nenhum outro usuário lê credenciais nem sockets de sessões.
        if ((info.UnixFileMode & ~SoDono) != 0) File.SetUnixFileMode(raiz, SoDono);
    }

    internal static void Escrever(string caminho, string conteudo)
    {
        using var arquivo = new FileStream(caminho, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        arquivo.Write(System.Text.Encoding.UTF8.GetBytes(conteudo));
    }

    // Remove o diretório da sessão e a trava. Lança se algo ficou: quem chama não declara limpeza que não aconteceu.
    public void Remover()
    {
        RemoverSemSeguirLinks(Caminho);
        trava?.Dispose();
        trava = null;
        File.Delete(Path.Combine(Raiz, Id + ".trava"));
        if (Directory.Exists(Caminho) || new FileInfo(Caminho).Exists)
            throw new IOException("Estado do sandbox não foi removido por completo.");
    }

    public void Dispose()
    {
        trava?.Dispose();
        trava = null;
    }

    internal static void RemoverSemSeguirLinks(string caminho)
    {
        var info = new DirectoryInfo(caminho);
        if (info.LinkTarget is not null) { File.Delete(caminho); return; }
        if (!info.Exists)
        {
            if (new FileInfo(caminho).Exists) File.Delete(caminho);
            return;
        }
        // Diretório real: o agente pode ter tirado a permissão de escrita ou de busca.
        File.SetUnixFileMode(caminho, SoDono);
        foreach (var entrada in info.EnumerateFileSystemInfos())
        {
            if (entrada.LinkTarget is not null || entrada is FileInfo) File.Delete(entrada.FullName);
            else RemoverSemSeguirLinks(entrada.FullName);
        }
        Directory.Delete(caminho, recursive: false);
    }

    // Ids de sessões sem dono vivo: a trava existe e ninguém a segura (o processo que a segurava morreu, ou desistiu da
    // sessão). Enquanto a sessão vive, o Worker segura a trava desde antes de criar o scope até remover o estado; por
    // isso um scope carregado de um id sem dono é de um Worker morto (ou de uma sessão abandonada) e pode ser parado.
    // Trava que é link nunca é aberta; diretório sem trava não tem dono a provar e fica para LimparOrfaos.
    // Toda sondagem das travas (esta, LimparOrfaos e a conferência das montagens) roda sob a trava da varredura: assim, a
    // trava de sessão que uma sondagem encontra ocupada é de uma sessão viva, nunca de outra sondagem concorrente.
    internal static IReadOnlyList<string> SemDono(string raiz, TimeSpan? espera = null)
    {
        using var varredura = TravarVarredura(raiz, espera);
        return SemDonoSobVarredura(raiz, incluirSemTrava: false);
    }

    // Ids sem dono e as montagens que cada um registrou, lidos de uma vez sob a trava da varredura: nenhuma sondagem
    // concorrente segura a trava de uma sessão entre a sondagem e a leitura do registro. Com incluirSemTrava, o diretório de
    // sessão sem trava (remoção que parou no meio) também conta: não há dono a provar.
    internal static IReadOnlyList<(string Id, (string? Area, IReadOnlyList<string> Entradas)? Montagens)> MontagensSemDono(
        string raiz, TimeSpan? espera = null)
    {
        using var varredura = TravarVarredura(raiz, espera);
        return SemDonoSobVarredura(raiz, incluirSemTrava: true).Select(id => (id, MontagensDe(raiz, id))).ToArray();
    }

    // Fotografia dos órfãos tirada antes da listagem dos scopes: SemDono, as sessões cuja trava existe e ninguém segura (o que
    // a passada pode parar), e Removiveis, essas mais os diretórios sem trava (remoção que parou no meio). Só o que já estava
    // comprovadamente sem dono antes da listagem pode ser removido com base nela: uma sessão que nasce depois da listagem e
    // cai antes da limpeza tem o scope fora da lista antiga, e o estado dela fica para uma passada com listagem nova.
    internal static (IReadOnlyList<string> SemDono, IReadOnlySet<string> Removiveis) CandidatosAOrfao(string raiz,
        TimeSpan? espera = null)
    {
        using var varredura = TravarVarredura(raiz, espera);
        var semDono = SemDonoSobVarredura(raiz, incluirSemTrava: false);
        var removiveis = new HashSet<string>(semDono, StringComparer.Ordinal);
        if (Directory.Exists(raiz))
            removiveis.UnionWith(new DirectoryInfo(raiz).EnumerateDirectories()
                .Select(diretorio => diretorio.Name)
                .Where(id => FormatoDoId().IsMatch(id) && new FileInfo(Path.Combine(raiz, id + ".trava")) is var trava &&
                             (!trava.Exists || trava.LinkTarget is not null)));
        return (semDono, removiveis);
    }

    private static IReadOnlyList<string> SemDonoSobVarredura(string raiz, bool incluirSemTrava)
    {
        if (!Directory.Exists(raiz)) return [];
        if (new DirectoryInfo(raiz).LinkTarget is not null) throw new IOException("Raiz do estado do sandbox é um link.");
        var semDono = new List<string>();
        foreach (var entrada in new DirectoryInfo(raiz).EnumerateFiles("*.trava"))
        {
            var id = entrada.Name[..^6];
            if (!FormatoDoId().IsMatch(id) || entrada.LinkTarget is not null) continue;
            try
            {
                using var trava = new FileStream(entrada.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) { continue; } // segura por uma sessão viva, ou removida no meio
            catch (UnauthorizedAccessException)
            {
                // Trava que o Worker não abre não prova dono; a conferência das montagens a conta como sem dono.
                if (!incluirSemTrava) continue;
            }
            semDono.Add(id);
        }
        if (incluirSemTrava)
            semDono.AddRange(new DirectoryInfo(raiz).EnumerateDirectories()
                .Select(diretorio => diretorio.Name)
                .Where(id => FormatoDoId().IsMatch(id) && !semDono.Contains(id) &&
                             new FileInfo(Path.Combine(raiz, id + ".trava")) is var trava &&
                             (!trava.Exists || trava.LinkTarget is not null)));
        return semDono;
    }

    // Trava exclusiva da varredura: flock no próprio diretório raiz (nenhum arquivo novo no estado). Quem não a obtém dentro
    // da espera recebe VarreduraOcupadaException; raiz ausente não tem o que sondar, e raiz que é link é recusada.
    internal static IDisposable? TravarVarredura(string raiz, TimeSpan? espera = null)
    {
        if (!Directory.Exists(raiz)) return null;
        var fd = open(raiz, ORdOnly | ODirectory | ONoFollow | OCloExec);
        if (fd < 0)
        {
            if (new DirectoryInfo(raiz).LinkTarget is not null) throw new IOException("Raiz do estado do sandbox é um link.");
            throw new IOException($"Raiz do estado do sandbox ilegível (errno {Marshal.GetLastPInvokeError()}).");
        }
        var prazo = DateTime.UtcNow + (espera ?? EsperaDaVarredura);
        while (flock(fd, LockEx | LockNb) != 0)
        {
            var erro = Marshal.GetLastPInvokeError();
            if (erro is not (Ewouldblock or Eintr) || DateTime.UtcNow >= prazo)
            {
                close(fd);
                throw new VarreduraOcupadaException(erro);
            }
            Thread.Sleep(20);
        }
        return new TravaDaVarredura(fd);
    }

    internal static readonly TimeSpan EsperaDaVarredura = TimeSpan.FromSeconds(30);

    private sealed class TravaDaVarredura(int fd) : IDisposable
    {
        private int aberto = fd;

        public void Dispose()
        {
            var descritor = Interlocked.Exchange(ref aberto, -1);
            if (descritor >= 0) close(descritor); // fechar o descritor solta o flock
        }
    }

    private static readonly bool Arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    private const int ORdOnly = 0, OCloExec = 0x80000, LockEx = 2, LockNb = 4, Ewouldblock = 11, Eintr = 4;
    private static readonly int ODirectory = Arm64 ? 0x4000 : 0x10000, ONoFollow = Arm64 ? 0x8000 : 0x20000;

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string caminho, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(int fd, int operacao);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    // Sessões que não terminaram pelo caminho normal (Worker morto, reinício, limpeza que falhou): o diretório cuja
    // trava ninguém segura e cujo scope não está ativo é removido. Retorna os ids removidos e os que ficaram.
    // Com candidatos (a fotografia de CandidatosAOrfao tirada antes da listagem que scopeAtivo consulta), só eles podem ser
    // removidos; os demais ficam mantidos para a próxima passada.
    internal static (IReadOnlyList<string> Removidos, IReadOnlyList<string> Mantidos) LimparOrfaos(string raiz,
        Func<string, bool> scopeAtivo, TimeSpan? espera = null, IReadOnlySet<string>? candidatos = null)
    {
        if (!Directory.Exists(raiz)) return ([], []);
        using var varredura = TravarVarredura(raiz, espera);
        if (new DirectoryInfo(raiz).LinkTarget is not null) throw new IOException("Raiz do estado do sandbox é um link.");
        List<string> removidos = [], mantidos = [];
        var ids = new DirectoryInfo(raiz).EnumerateFileSystemInfos()
            .Select(entrada => entrada.Name.EndsWith(".trava", StringComparison.Ordinal) ? entrada.Name[..^6] : entrada.Name)
            .Where(nome => FormatoDoId().IsMatch(nome)).Distinct(StringComparer.Ordinal).ToArray();
        RemoverTravasNovasSemDono(raiz);
        foreach (var id in ids)
        {
            if (candidatos is not null && !candidatos.Contains(id)) { mantidos.Add(id); continue; }
            var caminhoDaTrava = Path.Combine(raiz, id + ".trava");
            FileStream? trava = null;
            try
            {
                if (new FileInfo(caminhoDaTrava).LinkTarget is null)
                    trava = new FileStream(caminhoDaTrava, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                mantidos.Add(id); // outra sessão viva segura a trava
                continue;
            }
            using (trava)
            {
                if (scopeAtivo("dante-agent-" + id + ".scope")) { mantidos.Add(id); continue; }
                RemoverSemSeguirLinks(Path.Combine(raiz, id));
            }
            File.Delete(caminhoDaTrava);
            removidos.Add(id);
        }
        return (removidos, mantidos);
    }

    // Trava que não chegou a ser renomeada (queda entre a criação e o rename): sem diretório nem scope, é removida quando
    // ninguém a segura.
    private static void RemoverTravasNovasSemDono(string raiz)
    {
        foreach (var entrada in new DirectoryInfo(raiz).EnumerateFiles("*" + Nova))
        {
            if (!FormatoDoId().IsMatch(entrada.Name[..^Nova.Length]) || entrada.LinkTarget is not null) continue;
            try
            {
                using var trava = new FileStream(entrada.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                File.Delete(entrada.FullName);
            }
            catch (Exception falha) when (falha is IOException or UnauthorizedAccessException) { }
        }
    }

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex FormatoDoId();
}

// A trava da varredura dos estados do sandbox não veio dentro da espera: outra sondagem demorou ou travou.
internal sealed class VarreduraOcupadaException(int erro)
    : IOException($"Varredura dos estados do sandbox ocupada (errno {erro}); sondagem adiada.");
