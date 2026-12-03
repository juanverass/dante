using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Dante.Cli.Transporte;

// Credencial do cliente remoto (#362, AD-87): token opaco de 256 bits gerado no próprio cliente ("dcli_" + base64url).
// O host conhece só o hash ("sha256:<hex>"), declarado pelo operador; o token nunca vai para o host fora do cabeçalho
// Authorization de uma requisição TLS, nunca entra por argumento e nunca é impresso.
public static class CredencialRemota
{
    public const string Prefixo = "dcli_";

    private static readonly Regex Formato = new("^dcli_[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public static string Gerar() =>
        Prefixo + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool Valida(string? token) => token is not null && Formato.IsMatch(token);

    public static string Hash(string token) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

// Onde o token do cliente fica guardado. Ler devolve null quando a origem não tem credencial; qualquer outro problema é
// FalhaDoModoRemotoException. Descricao é texto fixo para mensagens (nunca o conteúdo).
public interface ICofreDaCredencialRemota
{
    string Descricao { get; }

    string? Ler();

    // Grava um token novo; recusa (CredencialJaExiste) se já houver um, sem sobrescrever.
    void Gravar(string token);
}

// Arquivo com o token (Linux/macOS por padrão; em qualquer sistema com DANTE_REMOTO_TOKEN_ARQUIVO). Fora do Windows, o
// arquivo é criado com 600 (diretório 700) e recusado na leitura se grupo ou outros tiverem qualquer permissão.
public sealed class CofreEmArquivo(string caminho, string descricao) : ICofreDaCredencialRemota
{
    private const int Limite = 4096;
    private const UnixFileMode Alheio = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    public string Descricao => descricao;

    public string? Ler()
    {
        try
        {
            if (!File.Exists(caminho)) return null;
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(caminho) & Alheio) != 0)
                throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CredencialInsegura, descricao);
            using var arquivo = File.OpenRead(caminho);
            if (arquivo.Length > Limite)
                throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CredencialMalformada, descricao);
            using var leitor = new StreamReader(arquivo, Encoding.UTF8);
            var texto = leitor.ReadToEnd().Trim();
            return texto.Length == 0 ? null : texto;
        }
        catch (Exception erro) when (erro is IOException or UnauthorizedAccessException)
        {
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CofreIndisponivel, descricao, erro);
        }
    }

    public void Gravar(string token)
    {
        if (File.Exists(caminho))
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CredencialJaExiste, descricao);
        try
        {
            var diretorio = Path.GetDirectoryName(caminho)!;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(diretorio);
            else Directory.CreateDirectory(diretorio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var opcoes = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) opcoes.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var arquivo = new FileStream(caminho, opcoes);
            arquivo.Write(Encoding.UTF8.GetBytes(token + "\n"));
        }
        catch (Exception erro) when (erro is IOException or UnauthorizedAccessException)
        {
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CofreIndisponivel, descricao, erro);
        }
    }
}

// Gerenciador de Credenciais do Windows: credencial genérica do usuário (CRED_TYPE_GENERIC), cifrada pela DPAPI do
// perfil, persistência local (sem roaming). O token é o CredentialBlob em UTF-16, como o "cmdkey /generic" grava.
public sealed class GerenciadorDeCredenciaisDoWindows(string alvo) : ICofreDaCredencialRemota
{
    private const int TipoGenerico = 1;
    private const int PersistenciaLocal = 2;
    private const int NaoEncontrada = 1168;

    public string Descricao => $"Gerenciador de Credenciais do Windows (credencial genérica {alvo})";

    public string? Ler()
    {
        if (!OperatingSystem.IsWindows())
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CofreIndisponivel, Descricao);
        return LerNoWindows();
    }

    public void Gravar(string token)
    {
        if (!OperatingSystem.IsWindows())
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CofreIndisponivel, Descricao);
        if (LerNoWindows() is not null)
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CredencialJaExiste, Descricao);
        GravarNoWindows(token);
    }

    [SupportedOSPlatform("windows")]
    private string? LerNoWindows()
    {
        if (!CredRead(alvo, TipoGenerico, 0, out var ponteiro))
        {
            var erro = Marshal.GetLastWin32Error();
            if (erro == NaoEncontrada) return null;
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CofreIndisponivel, Descricao, new Win32Exception(erro));
        }
        try
        {
            var credencial = Marshal.PtrToStructure<Credencial>(ponteiro);
            if (credencial.CredentialBlobSize is <= 0 or > 4096 || credencial.CredentialBlob == IntPtr.Zero) return null;
            var bytes = new byte[credencial.CredentialBlobSize];
            Marshal.Copy(credencial.CredentialBlob, bytes, 0, bytes.Length);
            var texto = Encoding.Unicode.GetString(bytes).Trim();
            CryptographicOperations.ZeroMemory(bytes);
            return texto.Length == 0 ? null : texto;
        }
        finally
        {
            CredFree(ponteiro);
        }
    }

    [SupportedOSPlatform("windows")]
    private void GravarNoWindows(string token)
    {
        var bytes = Encoding.Unicode.GetBytes(token);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credencial = new Credencial
            {
                Type = TipoGenerico,
                TargetName = alvo,
                Comment = "Token do cliente remoto do D.A.N.T.E. (dante remoto credencial gerar)",
                CredentialBlobSize = bytes.Length,
                CredentialBlob = blob,
                Persist = PersistenciaLocal,
                UserName = "dante"
            };
            if (!CredWrite(ref credencial, 0))
                throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CofreIndisponivel, Descricao,
                    new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally
        {
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credencial
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credencial credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);
}
