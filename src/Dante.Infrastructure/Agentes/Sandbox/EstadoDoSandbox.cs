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
        var trava = new FileStream(Path.Combine(raiz, id + ".trava"), new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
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
    internal static IReadOnlyList<string> SemDono(string raiz)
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
            catch (UnauthorizedAccessException) { continue; }
            semDono.Add(id);
        }
        return semDono;
    }

    // Sessões que não terminaram pelo caminho normal (Worker morto, reinício, limpeza que falhou): o diretório cuja
    // trava ninguém segura e cujo scope não está ativo é removido. Retorna os ids removidos e os que ficaram.
    internal static (IReadOnlyList<string> Removidos, IReadOnlyList<string> Mantidos) LimparOrfaos(string raiz,
        Func<string, bool> scopeAtivo)
    {
        if (!Directory.Exists(raiz)) return ([], []);
        if (new DirectoryInfo(raiz).LinkTarget is not null) throw new IOException("Raiz do estado do sandbox é um link.");
        List<string> removidos = [], mantidos = [];
        var ids = new DirectoryInfo(raiz).EnumerateFileSystemInfos()
            .Select(entrada => entrada.Name.EndsWith(".trava", StringComparison.Ordinal) ? entrada.Name[..^6] : entrada.Name)
            .Where(nome => FormatoDoId().IsMatch(nome)).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in ids)
        {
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

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex FormatoDoId();
}
