using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dante.Infrastructure.Supervisao;

[SupportedOSPlatform("linux")]
public static class IdentidadeDoSocketLocal
{
    private const int AtFdcwd = -100;
    private const int AtSymlinkNofollow = 0x100;
    private const uint StatxIdentidade = 0x0b;
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;

    public const ushort Diretorio = 0x4000;
    public const ushort SocketUnix = 0xc000;
    public const ushort ArquivoRegular = 0x8000;
    public const ushort ModoPrivadoDiretorio = 0x1c0; // 0700
    public const ushort ModoPrivadoArquivo = 0x180; // 0600

    public static uint UidAtual => geteuid();
    public static string DiretorioDoRuntime(uint uid) => "/run/user/" + uid.ToString(CultureInfo.InvariantCulture);
    public const string Subdiretorio = "dante-supervisao";
    public const string NomeDoSocket = "worker.sock";

    public static (uint Uid, ushort Tipo, ushort Modo)? Inspecionar(string caminho)
    {
        if (statx(AtFdcwd, caminho, AtSymlinkNofollow, StatxIdentidade, out var dados) != 0)
        {
            var erro = Marshal.GetLastPInvokeError();
            if (erro == 2) return null; // ENOENT
            throw new IOException("Falha ao inspecionar o socket local.", new Win32Exception(erro));
        }

        if ((dados.Mask & StatxIdentidade) != StatxIdentidade)
            throw new IOException("O sistema não informa a identidade do socket local.");
        return (dados.Uid, (ushort)(dados.Mode & 0xf000), (ushort)(dados.Mode & 0x0fff));
    }

    public static void Exigir(string caminho, uint uid, ushort tipo, ushort modo)
    {
        if (Inspecionar(caminho) != (uid, tipo, modo))
            throw new IOException("Proprietário, tipo ou permissões inesperados no caminho do socket local.");
    }

    public static bool PeerAutorizado(Socket socket, uint uid)
    {
        var peer = CredencialDoPeer(socket);
        if (peer.Uid != uid) return false;

        // Em produção o cliente opera no namespace de montagem do Worker no host.
        // Mesmo se o caminho fosse montado por engano, uma sessão confinada continuaria recusada.
        var namespaceDoWorker = new FileInfo("/proc/self/ns/mnt").LinkTarget;
        return namespaceDoWorker is not null &&
            new FileInfo($"/proc/{peer.Pid.ToString(CultureInfo.InvariantCulture)}/ns/mnt").LinkTarget == namespaceDoWorker;
    }

    private static Ucred CredencialDoPeer(Socket socket)
    {
        uint tamanho = (uint)Marshal.SizeOf<Ucred>();
        if (getsockopt(socket.SafeHandle, SolSocket, SoPeerCred, out var credencial, ref tamanho) != 0 ||
            tamanho != Marshal.SizeOf<Ucred>() || credencial.Pid <= 0)
            throw new IOException("O kernel não informou a identidade do peer local.");
        return credencial;
    }

    public static void TravarInstancia(FileStream arquivo)
    {
        if (flock(arquivo.SafeFileHandle, 2 | 4) != 0) // LOCK_EX | LOCK_NB
            throw new IOException("Já existe um Worker supervisionando neste diretório.");
    }

    // Campos iniciais da ABI statx do Linux. O kernel escreve a estrutura completa de 256 bytes.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Ucred
    {
        public int Pid;
        public uint Uid;
        public uint Gid;
    }

    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] private static extern int statx(int fd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string caminho, int flags, uint mask, out Statx dados);
    [DllImport("libc", SetLastError = true)] private static extern int getsockopt(SafeHandle socket, int nivel,
        int opcao, out Ucred credencial, ref uint tamanho);
    [DllImport("libc", SetLastError = true)] private static extern int flock(SafeHandle fd, int operacao);
}
