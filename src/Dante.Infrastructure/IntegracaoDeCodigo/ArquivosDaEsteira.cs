using Dante.Infrastructure.Contextos;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Arquivos do dono do host para a esteira (política e validação), num diretório fora de qualquer repositório Git. Ausente: nulo.
// Link simbólico, arquivo grande demais, ilegível ou diretório dentro de um repositório: InvalidDataException com o motivo. Um
// agente que escreve num repositório nunca muda o que o governa.
internal sealed class ArquivosDaEsteira(string diretorio, RepositoryRegistry cadastro)
{
    internal const int TamanhoMaximo = 64 * 1024;

    internal byte[]? Ler(string alias, string sufixo)
    {
        if (!Path.IsPathFullyQualified(diretorio))
            throw new InvalidDataException("O diretório das políticas da esteira precisa ser um caminho absoluto do host.");
        var pasta = new DirectoryInfo(Path.GetFullPath(diretorio));
        if (!pasta.Exists) return null;
        if (pasta.LinkTarget is not null) throw new InvalidDataException("O diretório das políticas da esteira é um link.");
        if (DentroDeRepositorio(pasta, cadastro))
            throw new InvalidDataException("O diretório das políticas da esteira está dentro de um repositório Git; mova-o para fora.");
        var arquivo = new FileInfo(Path.Combine(pasta.FullName, alias[1..] + sufixo));
        if (arquivo.LinkTarget is not null) throw new InvalidDataException($"O arquivo da esteira de {alias} é um link.");
        if (!arquivo.Exists) return null;
        try
        {
            using var fluxo = new FileStream(arquivo.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[TamanhoMaximo + 1];
            var total = fluxo.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return total > TamanhoMaximo ? throw new InvalidDataException($"O arquivo da esteira de {alias} é grande demais.")
                : buffer[..total];
        }
        catch (Exception falha) when (falha is (IOException or UnauthorizedAccessException) and not InvalidDataException)
        {
            throw new InvalidDataException($"O arquivo da esteira de {alias} não pôde ser lido.");
        }
    }

    // Dentro (ou igual) do path de um repositório cadastrado, ou com um .git em algum ancestral. Também usada pelo catálogo
    // de conectores (#404).
    internal static bool DentroDeRepositorio(DirectoryInfo pasta, RepositoryRegistry cadastro)
    {
        var caminho = Path.TrimEndingDirectorySeparator(pasta.FullName) + Path.DirectorySeparatorChar;
        if (cadastro.List().Any(r => caminho.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Path))
                + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            return true;
        for (var atual = pasta; atual is not null; atual = atual.Parent)
            if (Directory.Exists(Path.Combine(atual.FullName, ".git")) || File.Exists(Path.Combine(atual.FullName, ".git")))
                return true;
        return false;
    }
}
