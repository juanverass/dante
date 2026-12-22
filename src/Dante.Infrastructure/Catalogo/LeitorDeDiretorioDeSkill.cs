using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Dante.Application.Catalogo;
using Dante.Domain.Catalogo;

namespace Dante.Infrastructure.Catalogo;

// Lê uma pasta local de skill (AD-115), confinada pelo kernel, no modelo da LeituraConfinadaDaWorktree. Conferir um nome e
// depois abri-lo de novo deixa uma janela para trocar a entrada por um link; aqui nada é aberto pelo nome completo depois
// da raiz. A raiz é aberta uma vez como handle, sem link em nenhum componente do caminho (nem acima dela). Cada entrada é
// resolvida pelo kernel a partir desse handle numa só operação (openat2 com RESOLVE_BENEATH, RESOLVE_NO_SYMLINKS,
// RESOLVE_NO_MAGICLINKS e RESOLVE_NO_XDEV), e o tipo, o modo, o tamanho e o número de links físicos são lidos pelo próprio
// handle (statx). Só arquivo comum com um único link físico é aceito: link simbólico, hard link (que pode ser de um
// arquivo de fora), FIFO, socket e dispositivo recusam a pasta sem abrir a entrada para leitura, então nada bloqueia. O
// conteúdo vem de uma segunda abertura, não bloqueante e com as mesmas restrições, que precisa ser o mesmo inode, ainda
// arquivo comum e com um único link. Script, binário, arquivo com permissão de execução ou com "#!" no início, extensão
// fora da lista, nome com credencial e excesso de arquivos ou de níveis recusam a pasta inteira: nada é ignorado. Nada é
// executado; o conteúdo segue para as validações do domínio (cabeçalho, caminhos e credencial). Só Linux (5.6+), x86_64
// ou arm64: em outro sistema a importação é recusada, sem leitura alternativa.
public sealed class LeitorDeDiretorioDeSkill : ILeitorDeDiretorioDeSkill
{
    private const int AtFdCwd = -100;
    private static readonly bool Arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    private const ulong OPath = 0x200000, OCloExec = 0x80000, ONonBlock = 0x800, ONoCtty = 0x100;
    private static readonly ulong ONoFollow = Arm64 ? 0x8000UL : 0x20000UL, ODirectory = Arm64 ? 0x4000UL : 0x10000UL;
    private const ulong SemLinks = 0x02 | 0x04; // NO_MAGICLINKS | NO_SYMLINKS
    private const ulong Restricao = 0x01 | SemLinks | 0x08; // NO_XDEV | NO_MAGICLINKS | NO_SYMLINKS | BENEATH
    private const int AtEmptyPath = 0x1000, AtSymlinkNoFollow = 0x100, StatxBasico = 0x7ff;
    private const int Enoent = 2, Exdev = 18, Enotdir = 20, Eloop = 40;
    private const int Tipo = 0xF000, Regular = 0x8000, Diretorio = 0x4000, Link = 0xA000;
    private const int Execucao = 0x49; // S_IXUSR | S_IXGRP | S_IXOTH
    private const long Openat2 = 437; // mesmo número em x86_64 e arm64 (tabela genérica)

    private static readonly UTF8Encoding Utf8Estrito = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly EnumerationOptions SoEstaPasta = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Simple
    };

    // Ponto de intervenção dos testes: (etapa, caminho relativo), chamado antes da abertura para leitura ("ler").
    internal Action<string, string>? IntervencaoNaLeitura { get; init; }

    public async Task<DiretorioDeSkillLidoDto> LerAsync(string diretorio, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(diretorio) || !Path.IsPathFullyQualified(diretorio))
            throw new ArgumentException("Informe o caminho absoluto da pasta da skill.");
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new InvalidOperationException("A importação lê a pasta da skill com confinamento do kernel, disponível só no " +
                "Linux x86_64 ou arm64.");
        var raiz = AbrirRaiz(Path.TrimEndingDirectorySeparator(Path.GetFullPath(diretorio)));
        try
        {
            var encontrados = new List<(string Caminho, ulong Inode, ulong Dispositivo, long Tamanho)>();
            Percorrer(raiz, raiz, "", 1, encontrados);
            var total = encontrados.Sum(item => item.Tamanho);
            if (total > ConteudoDaSkill.MaximoDeBytesNoTotal)
                throw new ArgumentException($"A skill passa de {ConteudoDaSkill.MaximoDeBytesNoTotal / 1024} KiB no total.");

            string? skillMd = null;
            var arquivos = new List<ArquivoDeApoioDaSkill>();
            foreach (var (caminho, inode, dispositivo, _) in encontrados.OrderBy(item => item.Caminho, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                IntervencaoNaLeitura?.Invoke("ler", caminho);
                var texto = Texto(caminho, LerConteudo(raiz, caminho, inode, dispositivo, cancellationToken));
                if (caminho == ConteudoDaSkill.NomeDasInstrucoes) skillMd = texto;
                else arquivos.Add(new ArquivoDeApoioDaSkill(caminho, texto));
            }
            return await Task.FromResult(new DiretorioDeSkillLidoDto(
                skillMd ?? throw new ArgumentException($"A pasta não tem {ConteudoDaSkill.NomeDasInstrucoes} na raiz."),
                arquivos));
        }
        finally
        {
            Fechar(raiz);
        }
    }

    // Nenhum componente do caminho, da raiz do sistema até a pasta, pode ser link.
    private static int AbrirRaiz(string caminho)
    {
        var fd = AbrirSemLinks(AtFdCwd, caminho, OPath | ODirectory | OCloExec, SemLinks);
        switch (fd)
        {
            case -Eloop:
                throw new ArgumentException("A pasta da skill, ou uma pasta acima dela, é um link; informe o caminho real.");
            case -Enoent:
                throw new ArgumentException("A pasta da skill não existe.");
            case -Enotdir:
                throw new ArgumentException("O caminho da skill não é uma pasta.");
            case < 0:
                throw new InvalidOperationException("Não foi possível abrir a pasta da skill sem seguir links; nada foi lido.");
        }
        try
        {
            if ((Estado(fd, "A pasta da skill").Modo & Tipo) != Diretorio)
                throw new ArgumentException("O caminho da skill não é uma pasta.");
            return fd;
        }
        catch
        {
            Fechar(fd);
            throw;
        }
    }

    private static void Percorrer(int raiz, int pasta, string prefixo, int nivel,
        List<(string Caminho, ulong Inode, ulong Dispositivo, long Tamanho)> encontrados)
    {
        // Os nomes vêm do diretório já aberto (o link mágico do handle), nunca do caminho informado.
        foreach (var nome in Directory.EnumerateFileSystemEntries($"/proc/self/fd/{pasta}", "*", SoEstaPasta)
                     .Select(Path.GetFileName).Order(StringComparer.Ordinal))
        {
            // O caminho relativo é montado pelos nomes, com "/": "\" num nome não vira separador. Um nome com credencial
            // é recusado antes de qualquer mensagem que o repetiria.
            var caminho = prefixo + nome;
            ConteudoDaSkill.RecusarCredencialNoCaminho(caminho);
            var fd = AbrirSemLinks(raiz, caminho, OPath | ONoFollow | OCloExec, Restricao);
            if (fd < 0) throw RecusaDaAbertura(caminho, -fd);
            try
            {
                var (modo, links, inode, dispositivo, tamanho) = Estado(fd, caminho);
                switch (modo & Tipo)
                {
                    case Link:
                        throw new ArgumentException($"{caminho} é um link; skills não seguem links.");
                    case Diretorio:
                        if (nivel >= ConteudoDaSkill.MaximoDeNiveis)
                            throw new ArgumentException($"{caminho} passa de {ConteudoDaSkill.MaximoDeNiveis} níveis de pasta.");
                        Percorrer(raiz, fd, caminho + "/", nivel + 1, encontrados);
                        continue;
                    case Regular:
                        break;
                    default:
                        // FIFO, socket ou dispositivo: recusado só pelo statx, sem abrir para leitura.
                        throw new ArgumentException($"{caminho} não é um arquivo comum.");
                }
                if (links != 1)
                    throw new ArgumentException($"{caminho} tem mais de um link físico; skills não seguem links.");
                if ((modo & Execucao) != 0)
                    throw new ArgumentException($"{caminho} tem permissão de execução; scripts não entram em skills.");
                if (caminho != ConteudoDaSkill.NomeDasInstrucoes) ValidarCaminho(caminho);
                if (tamanho > ConteudoDaSkill.MaximoDeBytesPorArquivo)
                    throw new ArgumentException($"{caminho} passa de {ConteudoDaSkill.MaximoDeBytesPorArquivo / 1024} KiB.");
                encontrados.Add((caminho, inode, dispositivo, tamanho));
                if (encontrados.Count > ConteudoDaSkill.MaximoDeArquivos + 1)
                    throw new ArgumentException($"A skill passa de {ConteudoDaSkill.MaximoDeArquivos} arquivos de apoio.");
            }
            finally
            {
                Fechar(fd);
            }
        }
    }

    // Segunda abertura, não bloqueante e confinada: precisa ser o mesmo arquivo comum, com um único link.
    private static byte[] LerConteudo(int raiz, string caminho, ulong inode, ulong dispositivo, CancellationToken cancellationToken)
    {
        var fd = AbrirSemLinks(raiz, caminho, ONonBlock | ONoFollow | ONoCtty | OCloExec, Restricao);
        if (fd < 0) throw RecusaDaAbertura(caminho, -fd);
        try
        {
            var (modo, links, inodeLido, dispositivoLido, _) = Estado(fd, caminho);
            if ((modo & Tipo) != Regular || inodeLido != inode || dispositivoLido != dispositivo)
                throw new ArgumentException($"{caminho} mudou durante a leitura; nada foi importado.");
            if (links != 1) throw new ArgumentException($"{caminho} tem mais de um link físico; skills não seguem links.");
            if ((modo & Execucao) != 0)
                throw new ArgumentException($"{caminho} tem permissão de execução; scripts não entram em skills.");
            // O arquivo pode ter crescido depois da conferência: lê no máximo um byte além do limite.
            var bytes = new byte[ConteudoDaSkill.MaximoDeBytesPorArquivo + 1];
            var lidos = 0;
            nint parte;
            while (lidos < bytes.Length && (parte = read(fd, ref bytes[lidos], (nuint)(bytes.Length - lidos))) != 0)
            {
                if (parte < 0) throw new IOException($"Falha ao ler {caminho}.");
                lidos += (int)parte;
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (lidos > ConteudoDaSkill.MaximoDeBytesPorArquivo)
                throw new ArgumentException($"{caminho} passa de {ConteudoDaSkill.MaximoDeBytesPorArquivo / 1024} KiB.");
            return bytes[..lidos];
        }
        finally
        {
            Fechar(fd);
        }
    }

    private static string Texto(string caminho, byte[] bytes)
    {
        if (Array.IndexOf(bytes, (byte)0) >= 0)
            throw new ArgumentException($"{caminho} é binário; skills só têm texto.");
        string texto;
        try
        {
            texto = Utf8Estrito.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new ArgumentException($"{caminho} não é texto UTF-8; binários não entram em skills.");
        }
        if (texto.TrimStart('\uFEFF').StartsWith("#!", StringComparison.Ordinal))
            throw new ArgumentException($"{caminho} começa com \"#!\"; scripts não entram em skills.");
        return texto;
    }

    private static Exception RecusaDaAbertura(string caminho, int erro) => erro switch
    {
        Eloop => new ArgumentException($"{caminho} é um link ou fica atrás de um; skills não seguem links."),
        Exdev => new ArgumentException($"{caminho} fica em outro sistema de arquivos, fora da pasta da skill."),
        Enoent or Enotdir => new ArgumentException($"{caminho} mudou durante a leitura; nada foi importado."),
        _ => new InvalidOperationException($"Não foi possível abrir {caminho} dentro da pasta da skill; nada foi importado.")
    };

    // A mensagem do domínio é para o usuário; o nome do parâmetro não.
    private static void ValidarCaminho(string caminho)
    {
        try
        {
            ConteudoDaSkill.ValidarNomeDeArquivo(caminho);
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException(exception.Message.Replace(" (Parameter 'caminho')", "", StringComparison.Ordinal));
        }
    }

    // statx pelo próprio handle: tipo e modo, número de links físicos, inode, dispositivo e tamanho.
    private static (int Modo, uint Links, ulong Inode, ulong Dispositivo, long Tamanho) Estado(int fd, string onde)
    {
        var estado = new byte[256];
        if (statx(fd, "", AtEmptyPath | AtSymlinkNoFollow, StatxBasico, estado) != 0)
            throw new InvalidOperationException($"Não foi possível conferir {onde}; nada foi importado.");
        return (BinaryPrimitives.ReadUInt16LittleEndian(estado.AsSpan(28)),
            BinaryPrimitives.ReadUInt32LittleEndian(estado.AsSpan(16)),
            BinaryPrimitives.ReadUInt64LittleEndian(estado.AsSpan(32)),
            ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(estado.AsSpan(136)) << 32) |
            BinaryPrimitives.ReadUInt32LittleEndian(estado.AsSpan(140)),
            (long)BinaryPrimitives.ReadUInt64LittleEndian(estado.AsSpan(40)));
    }

    // Devolve o descritor, ou -errno.
    private static int AbrirSemLinks(int diretorio, string caminho, ulong flags, ulong resolucao)
    {
        var como = new OpenHow { Flags = flags, Mode = 0, Resolve = resolucao };
        var resultado = syscall(Openat2, diretorio, caminho, ref como, (nuint)Marshal.SizeOf<OpenHow>());
        return resultado >= 0 ? (int)resultado : -Marshal.GetLastPInvokeError();
    }

    private static void Fechar(int fd)
    {
        if (fd >= 0) close(fd);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long numero, int diretorio, [MarshalAs(UnmanagedType.LPUTF8Str)] string caminho,
        ref OpenHow como, nuint tamanho);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int diretorio, [MarshalAs(UnmanagedType.LPUTF8Str)] string caminho, int flags, int mascara,
        byte[] estado);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, ref byte buffer, nuint tamanho);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}
