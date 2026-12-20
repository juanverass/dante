using System.Diagnostics;
using System.Text;

namespace Dante.Tests;

// Ponto único para os testes criarem um script que executam em seguida (Git falso, CLI falsa, stub, hook) (#458).
// Escrever o arquivo no próprio processo de teste abre uma janela: enquanto o descritor de escrita está aberto, outro
// teste em paralelo faz fork e o filho herda esse descritor até o exec; se o script for executado nessa janela, o
// kernel recusa com ETXTBSY ("Text file busy"). Aqui o arquivo é criado por um processo filho (sh + cat): o descritor
// de escrita só existe nele e se fecha antes de Criar retornar, e nenhum fork do processo de teste o herda.
internal static class ScriptExecutavelDeTeste
{
    public const UnixFileMode Modo0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static void Criar(string caminho, string conteudo, UnixFileMode modo = Modo0700)
    {
        var bytes = new UTF8Encoding(false).GetBytes(conteudo);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(caminho, bytes);
            return;
        }

        // Um inode novo: um descritor herdado de um arquivo anterior no mesmo caminho não alcança o script.
        File.Delete(caminho);
        var inicio = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        // noclobber: falha em vez de truncar um arquivo que apareça no caminho entre a exclusão e a criação.
        foreach (var argumento in (string[])["-c", "set -C && umask 077 && cat > \"$1\" && chmod \"$2\" \"$1\"", "sh",
                     caminho, Convert.ToString((int)modo, 8)])
            inicio.ArgumentList.Add(argumento);
        using var processo = Process.Start(inicio) ?? throw new IOException("Não foi possível iniciar /bin/sh.");
        var erro = processo.StandardError.ReadToEndAsync();
        processo.StandardInput.BaseStream.Write(bytes);
        processo.StandardInput.Close();
        processo.WaitForExit();
        if (processo.ExitCode != 0)
            throw new IOException($"Não foi possível criar o script {caminho}: {erro.Result.Trim()}");
    }
}
