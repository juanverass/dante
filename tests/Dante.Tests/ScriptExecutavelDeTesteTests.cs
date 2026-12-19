using System.Diagnostics;
using System.Text;

namespace Dante.Tests;

// #458: o script criado pelos testes pode ser executado logo em seguida, mesmo com outros testes fazendo fork ao lado.
public sealed class ScriptExecutavelDeTesteTests : IDisposable
{
    private readonly string raiz = Directory.CreateTempSubdirectory("dante-458-").FullName;

    public void Dispose() => Directory.Delete(raiz, recursive: true);

    [LinuxFact]
    public void CriaConteudoExatoComOModoPedidoNumInodeNovo()
    {
        var caminho = Path.Combine(raiz, "script");
        File.WriteAllText(caminho, "anterior, mais longo que o novo conteúdo\n");
        using var herdado = File.OpenRead(caminho);

        ScriptExecutavelDeTeste.Criar(caminho, "#!/bin/sh\necho 'ação'\n");

        Assert.Equal(new UTF8Encoding(false).GetBytes("#!/bin/sh\necho 'ação'\n"), File.ReadAllBytes(caminho));
        Assert.Equal(ScriptExecutavelDeTeste.Modo0700, File.GetUnixFileMode(caminho));
        // O descritor aberto antes continua no conteúdo antigo: o script é outro inode, não o antigo truncado.
        Assert.Equal("anterior, mais longo que o novo conteúdo\n", new StreamReader(herdado).ReadToEnd());

        ScriptExecutavelDeTeste.Criar(caminho, "#!/bin/sh\n", UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute, File.GetUnixFileMode(caminho));
    }

    // Antes, File.WriteAllText + SetUnixFileMode falhava aqui com "Text file busy" em poucas centenas de voltas: um fork
    // concorrente herdava o descritor de escrita do processo de teste até o exec.
    [LinuxFact]
    public async Task ScriptCriadoExecutaLogoEmSeguidaComForksConcorrentes()
    {
        using var parar = new CancellationTokenSource();
        var forks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!parar.IsCancellationRequested)
            {
                using var filho = Process.Start(new ProcessStartInfo("/bin/true") { UseShellExecute = false })!;
                filho.WaitForExit();
            }
        })).ToArray();
        try
        {
            for (var volta = 0; volta < 300; volta++)
            {
                var caminho = Path.Combine(raiz, $"script-{volta}");
                ScriptExecutavelDeTeste.Criar(caminho, $"#!/bin/sh\necho {volta}\n");
                using var script = Process.Start(new ProcessStartInfo(caminho)
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false
                })!;
                Assert.Equal(volta.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    (await script.StandardOutput.ReadToEndAsync()).Trim());
                await script.WaitForExitAsync();
                Assert.Equal(0, script.ExitCode);
            }
        }
        finally
        {
            await parar.CancelAsync();
            await Task.WhenAll(forks);
        }
    }
}
