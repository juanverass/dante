using System.Runtime.InteropServices;
using Dante.Application.Execucoes;
using Dante.Infrastructure.Contextos;

namespace Dante.Infrastructure.Artefatos;

// Leitura de um arquivo de artefato confinada pelo kernel (#425, AD-109), no modelo da LeituraConfinadaDaWorktree: a raiz
// é aberta sem link em nenhum componente e o arquivo é resolvido a partir dela numa só operação (openat2 com
// RESOLVE_BENEATH e RESOLVE_NO_SYMLINKS). O tipo é lido pelo handle aberto com O_PATH, que nunca bloqueia: FIFO, socket,
// dispositivo ou diretório são recusados antes de qualquer abertura para leitura, e a leitura (com O_NONBLOCK) exige o
// mesmo inode, ainda arquivo comum e com um único link físico (um hard link poderia ser de um arquivo de fora). A raiz vem
// do host (diretório de conteúdo, diretório de trabalho, worktree), nunca do agente: os diretórios acima dela são resolvidos
// (um /home que é link não impede nada), e a própria raiz, se for link, é recusada. Só Linux x86_64 ou arm64; em outro
// sistema, recusa.
public static class LeituraConfinadaDeArtefato
{
    // Os bytes do arquivo, até um byte além de limite; nulo se não existe. Link no arquivo ou num diretório do caminho,
    // entrada especial, hard link ou troca durante a leitura: InvalidOperationException com o motivo (sem caminho do host).
    public static byte[]? Ler(string raiz, string relativo, long limite)
    {
        ArgumentException.ThrowIfNullOrEmpty(raiz);
        ArgumentException.ThrowIfNullOrEmpty(relativo);
        try
        {
            using var leitura = LeituraConfinadaDaWorktree.Abrir(Canonica(raiz));
            var lido = leitura.Ler(relativo.Replace(Path.DirectorySeparatorChar, '/'), limite);
            if (lido is not { } arquivo) return null;
            if (arquivo.Modo == "120000") throw new InvalidOperationException("Links não são aceitos como artefato.");
            return arquivo.Bytes;
        }
        catch (WorktreeInvalidaException exception)
        {
            throw new InvalidOperationException(exception.Message.Contains("link físico", StringComparison.Ordinal)
                ? "Arquivos com mais de um link físico não são aceitos como artefato."
                : exception.Message.Contains("não é arquivo comum", StringComparison.Ordinal)
                    ? "Só arquivos comuns são aceitos como artefato (nada de FIFO, socket ou dispositivo)."
                    : "O arquivo não pôde ser lido sem seguir links ou mudou durante a leitura.");
        }
        catch (IOException)
        {
            throw new InvalidOperationException("Não foi possível ler o arquivo.");
        }
    }

    // Os diretórios acima da raiz com os links resolvidos; o último componente fica como está, para um link nele ser recusado.
    private static string Canonica(string raiz)
    {
        var completa = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raiz));
        var pai = Path.GetDirectoryName(completa);
        var nome = Path.GetFileName(completa);
        if (!OperatingSystem.IsLinux() || pai is null || nome.Length == 0) return completa;
        var resolvido = realpath(pai, IntPtr.Zero);
        if (resolvido == IntPtr.Zero) return completa;
        try { return Path.Combine(Marshal.PtrToStringUTF8(resolvido)!, nome); }
        finally { free(resolvido); }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string caminho, IntPtr resolvido);

    [DllImport("libc")]
    private static extern void free(IntPtr ponteiro);
}
