using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Dante.Infrastructure.Validacao;

namespace Dante.Tests;

// #463 (AD-146): preparar-base-node.sh e validar-node.sh sem rede. A base é local e o npm é um stub que registra o que o
// validar.sh pede; o preparar é conferido até antes do download (um curl falso registra se foi chamado).
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ScriptsDaBaseNodeTests : IDisposable
{
    private static readonly string Raiz = RaizDoRepositorio();
    private readonly string temp = Path.Combine(Path.GetTempPath(), "dnode-" + Guid.NewGuid().ToString("N")[..8]);

    public ScriptsDaBaseNodeTests() => Directory.CreateDirectory(temp);

    public void Dispose()
    {
        if (!Directory.Exists(temp)) return;
        foreach (var caminho in Directory.EnumerateFileSystemEntries(temp, "*", SearchOption.AllDirectories).Append(temp))
            if (!File.GetAttributes(caminho).HasFlag(FileAttributes.ReparsePoint))
                File.SetUnixFileMode(caminho, File.GetUnixFileMode(caminho) | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.Delete(temp, true);
    }

    // ---- validar-node.sh

    [Fact]
    public void TudoInstalaODependenciasCongeladasERodaOsScriptsNaOrdem()
    {
        if (!PodeRodar()) return;
        var (base_, projeto, log) = Preparar(["lint", "test:ci", "build"]);

        var (codigo, saida) = Rodar(projeto, Path.Combine(base_, "validar.sh"), ["tudo"], log);

        Assert.True(codigo == 0, saida);
        // node_modules veio da base congelada, gravável na worktree, sem nada baixado.
        Assert.Equal("congelado", File.ReadAllText(Path.Combine(projeto, "node_modules", "pacote", "index.js")));
        Assert.True(File.GetUnixFileMode(Path.Combine(projeto, "node_modules", "pacote", "index.js")).HasFlag(UnixFileMode.UserWrite));
        Assert.Equal(["run --silent lint offline=true pacote", "run --silent test:ci offline=true pacote", "run --silent build offline=true pacote"],
            File.ReadAllLines(log));
    }

    [Fact]
    public void ScriptAvulsoSoSeCongeladoNaBase()
    {
        if (!PodeRodar()) return;
        var (base_, projeto, log) = Preparar(["lint", "build"]);
        var validar = Path.Combine(base_, "validar.sh");

        Assert.Equal(0, Rodar(projeto, validar, ["instalar"], log).Codigo);
        Assert.False(File.Exists(log));
        Assert.Equal(0, Rodar(projeto, validar, ["build"], log).Codigo);
        Assert.Equal(["run --silent build offline=true pacote"], File.ReadAllLines(log));

        var (codigo, saida) = Rodar(projeto, validar, ["deploy"], log);
        Assert.Equal(2, codigo);
        Assert.Contains("não foi congelado", saida);
        Assert.Single(File.ReadAllLines(log));
    }

    [Theory]
    [InlineData("tudo")]
    [InlineData("instalar")]
    [InlineData("lint")]
    public void TravaAlteradaRecusaComCodigo3AntesDeQualquerScript(string etapa)
    {
        if (!PodeRodar()) return;
        var (base_, projeto, log) = Preparar(["lint", "build"]);
        File.WriteAllText(Path.Combine(projeto, "package-lock.json"), "{\"lockfileVersion\":3,\"novo\":true}\n");

        var (codigo, saida) = Rodar(projeto, Path.Combine(base_, "validar.sh"), [etapa], log);

        Assert.Equal(3, codigo);
        Assert.Contains("o package-lock.json mudou em relação à base congelada", saida);
        Assert.Contains("preparar-base-node.sh", saida);
        Assert.False(File.Exists(log));
        Assert.False(Directory.Exists(Path.Combine(projeto, "node_modules")));
    }

    // ---- preparar-base-node.sh

    [Fact]
    public void PrepararRecusaMaisDeNoveScriptsAntesDeBaixar()
    {
        if (!PodeRodar()) return;
        var (codigo, saida, destino, politica, curl) = Preparar_(Enumerable.Range(0, 10).Select(i => "s" + i).ToArray());

        Assert.Equal(2, codigo);
        Assert.Contains("No máximo 9 scripts", saida);
        Assert.False(File.Exists(curl));
        Assert.False(Directory.Exists(destino));
        Assert.False(File.Exists(politica));
    }

    [Theory]
    [InlineData("test:ci", "test-ci")]
    [InlineData("a:b:c", "a-b:c")]
    public void PrepararRecusaScriptsQueViramAMesmaEtapa(string primeiro, string segundo)
    {
        if (!PodeRodar()) return;
        var (codigo, saida, destino, politica, curl) = Preparar_(["lint", primeiro, segundo]);

        Assert.Equal(2, codigo);
        Assert.Contains("viram a mesma etapa", saida);
        Assert.False(File.Exists(curl));
        Assert.False(Directory.Exists(destino));
        Assert.False(File.Exists(politica));
    }

    [Fact]
    public void NoveScriptsPassamDaConferenciaEAPoliticaGeradaEAceita()
    {
        if (!PodeRodar()) return;
        string[] scripts = ["typecheck", "lint", "test:ci", "test:e2e", "build", "a", "b", "c", "d"];
        var (codigo, _, destino, politica, curl) = Preparar_(scripts);

        // Passou da conferência: chegou ao download (o curl falso falha) e nada foi publicado.
        Assert.NotEqual(2, codigo);
        if (RuntimeInformation.OSArchitecture is Architecture.X64 or Architecture.Arm64) Assert.True(File.Exists(curl));
        Assert.False(Directory.Exists(destino));
        Assert.False(File.Exists(politica));

        // A política que o script escreve para esses scripts é a que o Worker aceita.
        var json = PoliticaDoScript("/srv/esteira/fitnessapp/node", scripts);
        var configuracao = ConfiguracaoDaValidacao.Ler(System.Text.Encoding.UTF8.GetBytes(json), "/home/u");
        Assert.Equal(["instalar", .. scripts.Select(s => s.Replace(':', '-'))], configuracao.Etapas.Select(e => e.Nome));
        Assert.Equal(["/usr/bin/bash", "/base/node/validar.sh", "test:ci"], configuracao.Etapas[3].Comando);
    }

    // ---- apoio

    private (string Base, string Projeto, string Log) Preparar(string[] scripts)
    {
        var base_ = Path.Combine(temp, "base");
        var projeto = Path.Combine(temp, "projeto");
        Directory.CreateDirectory(Path.Combine(base_, "node", "bin"));
        Directory.CreateDirectory(Path.Combine(base_, "node_modules", "pacote"));
        Directory.CreateDirectory(projeto);
        var trava = "{\"lockfileVersion\":3}\n";
        File.WriteAllText(Path.Combine(projeto, "package.json"), "{\"name\":\"p\"}\n");
        File.WriteAllText(Path.Combine(projeto, "package-lock.json"), trava);
        File.WriteAllText(Path.Combine(base_, "node_modules", "pacote", "index.js"), "congelado");
        File.WriteAllText(Path.Combine(base_, "package-lock.sha256"),
            Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(trava))) + "\n");
        File.WriteAllText(Path.Combine(base_, "scripts"), string.Join("\n", scripts) + "\n");
        File.Copy(Path.Combine(Raiz, "deploy", "esteira", "validar-node.sh"), Path.Combine(base_, "validar.sh"));
        // O npm da base: registra o pedido, se o modo offline veio do validar.sh e se o node_modules está na worktree.
        Executavel(Path.Combine(base_, "node", "bin", "npm"),
            "#!/bin/sh\nm=sem; [ -f node_modules/pacote/index.js ] && m=pacote\necho \"$* offline=$npm_config_offline $m\" >> \"$LOG_DO_NPM\"\n");
        // Base congelada só leitura, como a que o preparar publica.
        foreach (var caminho in Directory.EnumerateFileSystemEntries(base_, "*", SearchOption.AllDirectories).Append(base_))
            File.SetUnixFileMode(caminho, File.GetUnixFileMode(caminho) & ~(UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
        return (base_, projeto, Path.Combine(temp, "npm.log"));
    }

    private (int Codigo, string Saida, string Destino, string Politica, string Curl) Preparar_(string[] scripts)
    {
        var repo = Path.Combine(temp, "repo");
        var politicas = Path.Combine(temp, "politicas");
        var bin = Path.Combine(temp, "bin");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(politicas);
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(repo, "package.json"), "{}\n");
        File.WriteAllText(Path.Combine(repo, "package-lock.json"), "{}\n");
        var curl = Path.Combine(temp, "curl.log");
        Executavel(Path.Combine(bin, "curl"), $"#!/bin/sh\necho \"$*\" >> '{curl}'\nexit 22\n");
        var destino = Path.Combine(temp, "bases", "node-1");
        var (codigo, saida) = Executar(temp, ["/usr/bin/bash", Path.Combine(Raiz, "deploy", "esteira", "preparar-base-node.sh"),
            "@fitnessapp", repo, "24.11.1", destino, politicas, .. scripts], new() { ["PATH"] = bin + ":/usr/bin:/bin" });
        return (codigo, saida, destino, Path.Combine(politicas, "fitnessapp.validacao.json"), curl);
    }

    // O mesmo gerador de política que o preparar-base-node.sh roda depois de publicar a base.
    private string PoliticaDoScript(string base_, string[] scripts)
    {
        var texto = File.ReadAllText(Path.Combine(Raiz, "deploy", "esteira", "preparar-base-node.sh"));
        var inicio = texto.IndexOf("<<'P'\n", StringComparison.Ordinal) + "<<'P'\n".Length;
        var gerador = Path.Combine(temp, "gerador.py");
        File.WriteAllText(gerador, texto[inicio..texto.IndexOf("\nP\n", inicio, StringComparison.Ordinal)] + "\n");
        var (codigo, saida) = Executar(temp, ["/usr/bin/python3", "-I", gerador, base_, .. scripts], []);
        Assert.Equal(0, codigo);
        return saida;
    }

    private static (int Codigo, string Saida) Rodar(string projeto, string validar, string[] argumentos, string log) =>
        Executar(projeto, ["/usr/bin/bash", validar, .. argumentos], new() { ["PATH"] = "/usr/bin:/bin", ["LOG_DO_NPM"] = log });

    private static (int Codigo, string Saida) Executar(string diretorio, string[] comando, Dictionary<string, string> ambiente)
    {
        var inicio = new ProcessStartInfo(comando[0])
        {
            WorkingDirectory = diretorio, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argumento in comando.Skip(1)) inicio.ArgumentList.Add(argumento);
        inicio.Environment.Remove("npm_config_offline");
        foreach (var (chave, valor) in ambiente) inicio.Environment[chave] = valor;
        using var processo = Process.Start(inicio)!;
        var saida = processo.StandardOutput.ReadToEndAsync();
        var erro = processo.StandardError.ReadToEndAsync();
        processo.WaitForExit();
        return (processo.ExitCode, saida.Result + erro.Result);
    }

    private static void Executavel(string caminho, string conteudo)
    {
        File.WriteAllText(caminho, conteudo);
        File.SetUnixFileMode(caminho, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // Os scripts são de Linux, recusam root (o preparar) e precisam de bash e python3 do sistema.
    private static bool PodeRodar() =>
        OperatingSystem.IsLinux() && Environment.UserName != "root" && File.Exists("/usr/bin/bash") && File.Exists("/usr/bin/python3");

    private static string RaizDoRepositorio()
    {
        for (var diretorio = new DirectoryInfo(AppContext.BaseDirectory); diretorio is not null; diretorio = diretorio.Parent)
            if (File.Exists(Path.Combine(diretorio.FullName, "Dante.sln"))) return diretorio.FullName;
        throw new InvalidOperationException("Raiz do repositório não encontrada.");
    }
}
