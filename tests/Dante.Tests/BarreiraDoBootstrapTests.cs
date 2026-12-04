using System.Diagnostics;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.ProcessProbe;

namespace Dante.Tests;

// #381: a barreira do bootstrap da contenção estrita é um pipe de liberação explícita, não SIGSTOP/SIGCONT. Sob ptrace
// (strace, depurador) o SIGSTOP aparecia como "t (tracing stop)" e a barreira antiga, que esperava "T", abortava todo
// lançamento contido em 5 s.
//
// Duas camadas:
// * semântica do script do bootstrap, com o pipe real e Bash, sem systemd (roda em qualquer Linux, inclusive no CI):
//   só a linha exata libera; EOF, linha diferente, pipe inacessível e escritor não autorizado saem sem exec, e o alvo
//   nunca vê o fd da barreira;
// * integração nativa (DANTE_TEST_NATIVE_CONTAINMENT=1): ContencaoSystemd com systemd-run --scope, lançamentos
//   concorrentes e a leitura de cota real da composição com o fake codex, com e sem strace.
public sealed class BarreiraDoBootstrapTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly TimeSpan Prazo = TimeSpan.FromSeconds(20);

    [LinuxFact]
    public async Task LiberacaoExplicitaExecutaOAlvoSemODescritorDaBarreira()
    {
        using var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar();
        using var bootstrap = Iniciar(barreira, Token, "/bin/sh", "-c",
            "test -e /proc/self/fd/3 && echo fd3-vazou || echo fd3-fechado; echo \"[$dante_liberacao]\"");
        await AguardarNaBarreira(bootstrap, barreira);
        barreira.Liberar(Token);
        var (codigo, saida) = await Fim(bootstrap);
        Assert.Equal(0, codigo);
        Assert.Equal(["fd3-fechado", "[]"], saida);
    }

    [LinuxFact]
    public async Task AlvoNaoExecutaAntesDaLiberacao()
    {
        var marcador = Marcador();
        using var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar();
        using var bootstrap = Iniciar(barreira, Token, "/bin/sh", "-c", $"echo executou > '{marcador}'");
        await AguardarNaBarreira(bootstrap, barreira);
        await Task.Delay(500);
        Assert.False(File.Exists(marcador));
        Assert.False(bootstrap.HasExited);
        barreira.Liberar(Token);
        Assert.Equal(0, (await Fim(bootstrap)).Codigo);
        Assert.True(File.Exists(marcador));
        File.Delete(marcador);
    }

    // EOF: o lançador morreu ou falhou antes da liberação (o kernel fecha a ponta de escrita, que só ele tem).
    [LinuxFact]
    public async Task EofSemLiberacaoSaiSemExecutar()
    {
        var marcador = Marcador();
        var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar();
        using var bootstrap = Iniciar(barreira, Token, "/bin/sh", "-c", $"echo executou > '{marcador}'");
        await AguardarNaBarreira(bootstrap, barreira);
        barreira.Dispose();
        Assert.Equal(98, (await Fim(bootstrap)).Codigo);
        Assert.False(File.Exists(marcador));
    }

    [LinuxFact]
    public async Task DadosDepoisDaMensagemDeLiberacaoSaoRecusados()
    {
        var marcador = Marcador();
        using var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar();
        using var bootstrap = Iniciar(barreira, Token, "/bin/sh", "-c", $"echo executou > '{marcador}'");
        await AguardarNaBarreira(bootstrap, barreira);
        await Escrever(barreira, "liberar:" + Token + "\nextra");
        barreira.Dispose();
        Assert.Equal(99, (await Fim(bootstrap)).Codigo);
        Assert.False(File.Exists(marcador));
    }

    [LinuxFact]
    public async Task PrazoDoBootstrapExpiraMesmoComEscritorAindaAberto()
    {
        var marcador = Marcador();
        using var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar();
        using var bootstrap = Iniciar(barreira, Token, "/bin/sh", "-c", $"echo executou > '{marcador}'");
        await AguardarNaBarreira(bootstrap, barreira);
        Assert.Equal(98, (await Fim(bootstrap)).Codigo);
        Assert.False(File.Exists(marcador));
    }

    [LinuxTheory]
    [InlineData("liberar:" + Token, 98)]
    [InlineData("liberar:" + Token + "\0\n", 99)]
    [InlineData("liberar:" + Token + "x\n", 99)]
    [InlineData("liberar:" + Token + "\n", 99)] // mensagem de outro lançamento
    public async Task LinhaDiferenteDaLiberacaoSaiSemExecutar(string linha, int esperado)
    {
        var marcador = Marcador();
        var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar();
        using var bootstrap = Iniciar(barreira, new string('a', 64), "/bin/sh", "-c", $"echo executou > '{marcador}'");
        await AguardarNaBarreira(bootstrap, barreira);
        await Escrever(barreira, linha);
        barreira.Dispose();
        Assert.Equal(esperado, (await Fim(bootstrap)).Codigo);
        Assert.False(File.Exists(marcador));
    }

    // O valor exposto no argv serve para verificação, sem conceder a liberação.
    [LinuxFact]
    public async Task EscritorNaoAutorizadoSemOTokenNaoLibera()
    {
        var marcador = Marcador();
        using var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar();
        using var bootstrap = Iniciar(barreira, Token, "/bin/sh", "-c", $"echo executou > '{marcador}'");
        await AguardarNaBarreira(bootstrap, barreira);
        using var intruso = Process.Start(new ProcessStartInfo("/bin/sh",
            ["-c", $"printf 'liberar:%s\\n' {ContencaoSystemd.ResumoDaLiberacao(Token)} > /proc/{Environment.ProcessId}/fd/{barreira.DescritorDeEscrita}"]))!;
        await intruso.WaitForExitAsync().WaitAsync(Prazo);
        Assert.Equal(0, intruso.ExitCode);
        Assert.Equal(99, (await Fim(bootstrap)).Codigo);
        Assert.False(File.Exists(marcador));
    }

    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PipeInacessivelSaiSemExecutar(bool pidInexistente)
    {
        var marcador = Marcador();
        using var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar();
        var start = Comando(barreira, Token, "/bin/sh", "-c", $"echo executou > '{marcador}'");
        start.ArgumentList[pidInexistente ? 4 : 5] = pidInexistente ? int.MaxValue.ToString() : "987654";
        using var bootstrap = Process.Start(start)!;
        Assert.NotNull(await bootstrap.StandardOutput.ReadLineAsync());
        var (codigo, _) = await Fim(bootstrap);
        Assert.NotEqual(0, codigo);
        Assert.False(File.Exists(marcador));
    }

    [Fact]
    public void ScriptFechaOFdAntesDeVerificarARespostaEExecutarOAlvo()
    {
        var script = ContencaoSystemd.ScriptDoBootstrap(true, true);
        Assert.DoesNotContain("kill", script);
        Assert.DoesNotContain("STOP", script);
        var fecha = script.LastIndexOf("exec 3<&-", StringComparison.Ordinal);
        Assert.True(fecha > script.IndexOf("read -u 3", StringComparison.Ordinal));
        Assert.Contains("$(exec 3<&-; exec /usr/bin/sha256sum", script);
        Assert.True(fecha < script.LastIndexOf("exec \"$@\"", StringComparison.Ordinal));
        Assert.EndsWith("unset XDG_RUNTIME_DIR; unset DBUS_SESSION_BUS_ADDRESS; exec \"$@\"", script);
        Assert.EndsWith("shift 4; exec \"$@\"", ContencaoSystemd.ScriptDoBootstrap(false, false));
    }

    // ---- integração nativa ----

    [LinuxNativeFact]
    public async Task CgroupDivergenteNaConferenciaFinalRecusaOAlvoELimpaOScope()
    {
        var marcador = Marcador();
        Assert.True(AgentProcessStartInfo.TryCreate(Pedido("marcar-inicio", marcador), new Resolver(Dotnet), out var start, out _));
        string? unidade = null;
        var erro = await Assert.ThrowsAsync<AgentProcessStartException>(() => ContencaoSystemd.IniciarAsync(
            start, CancellationToken.None,
            (diagnostico, _) =>
            {
                unidade = diagnostico.Unidade;
                return Task.CompletedTask;
            },
            lerCgroups: pid => unidade is null ? File.ReadAllLines($"/proc/{pid}/cgroup") : ["0::/outro.scope"]));
        Assert.Contains("cgroup do bootstrap mudou", erro.InnerException?.Message);
        Assert.False(File.Exists(marcador));
        Assert.NotNull(unidade);
        AssertScopeVazio(unidade);
    }

    [LinuxNativeFact]
    public async Task MorteDoLancadorFechaOCanalSemExecutarOAlvo()
    {
        var marcador = Marcador();
        var comando = new ProcessStartInfo(Dotnet, ["exec", "--runtimeconfig", Runtime, Probe,
            "aguardar-bootstrap-contido", marcador]) { RedirectStandardOutput = true };
        comando.Environment.Clear();
        using var lancador = Process.Start(comando)!;
        try
        {
            var linha = await lancador.StandardOutput.ReadLineAsync().WaitAsync(Prazo);
            Assert.NotNull(linha);
            var campos = linha.Split(' ');
            using var bootstrap = Process.GetProcessById(int.Parse(campos[0]));
            Assert.False(File.Exists(marcador));
            lancador.Kill();
            await lancador.WaitForExitAsync().WaitAsync(Prazo);
            await bootstrap.WaitForExitAsync().WaitAsync(Prazo);
            Assert.False(File.Exists(marcador));
            AssertScopeVazio(campos[1]);
        }
        finally
        {
            if (!lancador.HasExited) lancador.Kill();
        }
    }

    [LinuxNativeFact]
    public async Task TokenInvalidoNaBarreiraRealFalhaSemExecutarCLIELimpaOScope()
    {
        var marcador = Marcador();
        Assert.True(AgentProcessStartInfo.TryCreate(Pedido("marcar-inicio", marcador), new Resolver(Dotnet), out var start, out _));
        string? unidade = null;
        await Assert.ThrowsAsync<AgentProcessStartException>(() => ContencaoSystemd.IniciarAsync(start, CancellationToken.None,
            async (diagnostico, token) =>
            {
                unidade = diagnostico.Unidade;
                Assert.Equal("barreira", diagnostico.Estado);
                Assert.Equal(diagnostico.Barreira, new FileInfo($"/proc/{diagnostico.PidBootstrap}/fd/3").LinkTarget);
                using var intruso = Process.Start(new ProcessStartInfo("/bin/sh",
                    ["-c", $"printf 'liberar:{new string('0', 64)}\\n' > /proc/{Environment.ProcessId}/fd/{diagnostico.DescritorDeEscrita}"]))!;
                await intruso.WaitForExitAsync(token);
                using var bootstrap = Process.GetProcessById(diagnostico.PidBootstrap);
                await bootstrap.WaitForExitAsync(token);
            }));
        Assert.False(File.Exists(marcador));
        Assert.NotNull(unidade);
        AssertScopeVazio(unidade);
    }

    [LinuxNativeFact]
    public async Task LancamentosConcorrentesLiberamCadaUmSoOProprioBootstrapSemVazarDescritor()
    {
        const int quantos = 8;
        var launcher = new InteractiveAgentProcessLauncher(new Resolver("/bin/sh"), new());
        var atores = await Task.WhenAll(Enumerable.Range(0, quantos).Select(_ => launcher.StartAsync(new AgentProcessRequest(
            AgentKind.Codex, AppContext.BaseDirectory,
            ["-c", "test -e /proc/self/fd/3 && echo fd3-vazou || echo fd3-fechado; cat /proc/self/cgroup; read fim"]))));
        try
        {
            var grupos = new HashSet<string>();
            foreach (var ator in atores)
            {
                Assert.Equal("fd3-fechado", await Linha(ator));
                var grupo = await Linha(ator);
                Assert.Matches(@"/dante-agent-[0-9a-f]{32}\.scope$", grupo);
                Assert.True(grupos.Add(grupo), "dois lançamentos no mesmo scope");
            }
        }
        finally
        {
            foreach (var ator in atores)
            {
                await ator.CloseInputAsync();
                await ator.Completion.WaitAsync(Prazo);
                await ator.DisposeAsync();
            }
        }
    }

    // Regressão do B3: a mesma leitura de cota real (fake codex, HOME descartável) sob strace e sem strace. No 53329e1 a
    // variante sob strace termina em "falha Failed" (a barreira esperava "T"); aqui as duas leem a cota.
    [LinuxNativeStraceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeituraDeCotaContidaFuncionaComESemPtrace(bool sobStrace)
    {
        const int repeticoes = 5;
        var raiz = Directory.CreateTempSubdirectory("dante-381-");
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(raiz.FullName, "bin")).FullName;
            var codex = Path.Combine(bin, "codex");
            File.WriteAllText(codex, ScriptDoCodex($"exec {Dotnet} exec --runtimeconfig '{Runtime}' '{Probe}' fake-codex \"$@\""));
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(codex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var start = ComandoDaLeitura(raiz.FullName, sobStrace, repeticoes);
            var relogio = Stopwatch.StartNew();
            var (codigo, saida, stderr) = await ExecutarLeituraAsync(start, raiz.FullName, TimeSpan.FromMinutes(3),
                CancellationToken.None);
            output.WriteLine($"strace={sobStrace} {relogio.Elapsed.TotalSeconds:F1}s\n{saida}");
            Assert.Equal(Enumerable.Repeat("ok 37 62", repeticoes), saida.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.True(codigo == 0, stderr);
            Assert.Equal(256 * 1024, stderr.Length);
            if (sobStrace)
            {
                var traco = File.ReadAllText(Path.Combine(raiz.FullName, "strace.txt"));
                // A cadeia contida chegou ao codex falso (exec real sob ptrace), uma vez por leitura.
                Assert.Equal(repeticoes, traco.Split('\n').Count(l => l.Contains("execve(\"" + codex + "\"") && l.EndsWith("= 0")));
            }
        }
        finally { ExcluirRaizDaLeitura(raiz); }
    }

    [LinuxNativeStraceTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LeituraTravadaExpiraELimpaProcessosEScope(bool sobStrace, bool cancelar)
    {
        var raiz = Directory.CreateTempSubdirectory("dante-381-trava-");
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(raiz.FullName, "bin")).FullName;
            var codex = Path.Combine(bin, "codex");
            File.WriteAllText(codex, ScriptDoCodex("/usr/bin/sleep 60 &\nprintf '%s' \"$!\" > \"$HOME/filho\"\nwait"));
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(codex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var start = ComandoDaLeitura(raiz.FullName, sobStrace, 1);
            var relogio = Stopwatch.StartNew();
            using var cancelamento = new CancellationTokenSource();
            if (cancelar)
            {
                cancelamento.CancelAfter(TimeSpan.FromSeconds(3));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecutarLeituraAsync(start, raiz.FullName,
                    Prazo, cancelamento.Token));
            }
            else
            {
                await Assert.ThrowsAsync<TimeoutException>(() => ExecutarLeituraAsync(start, raiz.FullName,
                    TimeSpan.FromSeconds(3), CancellationToken.None));
            }
            output.WriteLine($"strace={sobStrace} cancelamento={cancelar} tempo com limpeza={relogio.Elapsed.TotalSeconds:F2}s");
            Assert.True(relogio.Elapsed < TimeSpan.FromSeconds(20), $"Tempo de teste e limpeza: {relogio.Elapsed}.");
            var home = Path.Combine(raiz.FullName, "home");
            var scope = Assert.Single(Directory.GetFiles(home, "scope-*"));
            AssertScopeVazio(Path.GetFileName(File.ReadAllText(scope).Trim()));
            var pid = File.ReadAllText(Path.Combine(home, "filho"));
            Assert.Null(new FileInfo($"/proc/{pid}/exe").LinkTarget); // Um zombie pode aguardar coleta pelo init.
        }
        finally { ExcluirRaizDaLeitura(raiz); }
    }

    private static void ExcluirRaizDaLeitura(DirectoryInfo raiz)
    {
        foreach (var arquivo in ArquivosDeScope(raiz.FullName))
            AssertScopeVazio(Path.GetFileName(File.ReadAllText(arquivo).Trim()));
        raiz.Delete(recursive: true);
    }

    private static IEnumerable<string> ArquivosDeScope(string raiz)
    {
        var home = Path.Combine(raiz, "home");
        return Directory.Exists(home) ? Directory.EnumerateFiles(home, "scope-*") : [];
    }

    private static string ScriptDoCodex(string comando) =>
        "#!/bin/sh\nIFS= read -r grupo < /proc/self/cgroup\n" +
        "printf '%s\\n' \"${grupo#0::}\" > \"$HOME/scope-$$\"\n" + comando + "\n";

    private static ProcessStartInfo ComandoDaLeitura(string raiz, bool sobStrace, int repeticoes)
    {
        // A pressão em stderr é externa ao protocolo do agente e supera a capacidade do pipe.
        var probe = new[] { "/bin/sh", "-c", "/usr/bin/head -c 262144 /dev/zero >&2; exec \"$@\"", "probe",
            Dotnet, "exec", "--runtimeconfig", Runtime, Probe, "ler-cota-contida", repeticoes.ToString() };
        // Sem --seccomp-bpf: o strace 6.19 pode abortar com PTRACE_LISTEN EIO ao rastrear SIGRTMIN do .NET.
        var argv = sobStrace
            ? new[] { "/usr/bin/strace", "--kill-on-exit", "-f", "-qq", "-o", Path.Combine(raiz, "strace.txt"),
                "-e", "trace=execve,clone,clone3,vfork", "-e", "signal=none" }.Concat(probe).ToArray()
            : probe;
        var start = new ProcessStartInfo(argv[0]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argumento in argv.Skip(1)) start.ArgumentList.Add(argumento);
        start.Environment.Clear();
        start.Environment["PATH"] = Path.Combine(raiz, "bin") + ":/usr/bin:/bin";
        start.Environment["HOME"] = Directory.CreateDirectory(Path.Combine(raiz, "home")).FullName;
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        return start;
    }

    private static async Task<(int Codigo, string Saida, string Erro)> ExecutarLeituraAsync(
        ProcessStartInfo start, string raiz, TimeSpan limite, CancellationToken cancellationToken)
    {
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        prazo.CancelAfter(limite);
        prazo.Token.ThrowIfCancellationRequested();
        using var processo = Process.Start(start)!;
        var saida = processo.StandardOutput.ReadToEndAsync(prazo.Token);
        var erro = processo.StandardError.ReadToEndAsync(prazo.Token);
        try
        {
            await Task.WhenAll(saida, erro, processo.WaitForExitAsync(prazo.Token)).WaitAsync(prazo.Token);
            return (processo.ExitCode, await saida, await erro);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && prazo.IsCancellationRequested)
        {
            throw new TimeoutException("A leitura simulada excedeu o prazo global.", ex);
        }
        finally
        {
            using var limpeza = new CancellationTokenSource(Prazo);
            if (!processo.HasExited)
            {
                try { processo.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (processo.HasExited) { }
                await processo.WaitForExitAsync(limpeza.Token);
            }
            foreach (var arquivo in ArquivosDeScope(raiz))
            {
                var cgroup = (await File.ReadAllTextAsync(arquivo, limpeza.Token)).Trim();
                var unidade = Path.GetFileName(cgroup);
                if (!cgroup.StartsWith("/user.slice/", StringComparison.Ordinal) || !UnidadesDeContencaoSystemd.NomeValido(unidade))
                    throw new InvalidOperationException("Scope inesperado no registro do fake.");
                using var contencao = new ContencaoSystemd(unidade, "/sys/fs/cgroup" + cgroup);
                await contencao.EncerrarEConfirmarVaziaAsync(limpeza.Token);
            }
        }
    }

    // ---- apoio ----

    private static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "/usr/bin/dotnet";
    private static readonly string Runtime = Path.Combine(AppContext.BaseDirectory, "Dante.Tests.runtimeconfig.json");
    private static readonly string Probe = typeof(ProbeMarker).Assembly.Location;

    private static void AssertScopeVazio(string unidade)
    {
        var grupos = Directory.GetDirectories("/sys/fs/cgroup/user.slice", unidade, SearchOption.AllDirectories);
        Assert.DoesNotContain(grupos, grupo =>
        {
            var eventos = Path.Combine(grupo, "cgroup.events");
            try { return File.ReadLines(eventos).Contains("populated 1"); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        });
    }

    private static string Marcador() => Path.Combine(Path.GetTempPath(), "dante-381-alvo-" + Guid.NewGuid().ToString("N"));

    private static ProcessStartInfo Comando(ContencaoSystemd.BarreiraDeLiberacao barreira, string token, params string[] alvo)
    {
        var start = new ProcessStartInfo("/usr/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-pc", ContencaoSystemd.ScriptDoBootstrap(false, false), "dante-bootstrap", "id",
                     Environment.ProcessId.ToString(), barreira.DescritorDeLeitura.ToString(), ContencaoSystemd.ResumoDaLiberacao(token) }.Concat(alvo))
            start.ArgumentList.Add(a);
        return start;
    }

    private static Process Iniciar(ContencaoSystemd.BarreiraDeLiberacao barreira, string token, params string[] alvo) =>
        Process.Start(Comando(barreira, token, alvo))!;

    private static async Task AguardarNaBarreira(Process bootstrap, ContencaoSystemd.BarreiraDeLiberacao barreira)
    {
        Assert.Equal($"id:{bootstrap.Id}", await bootstrap.StandardOutput.ReadLineAsync().WaitAsync(Prazo));
        var limite = DateTime.UtcNow + Prazo;
        while (!barreira.AbertaPor(bootstrap.Id))
        {
            Assert.False(bootstrap.HasExited, "o bootstrap saiu antes de abrir a barreira");
            Assert.True(DateTime.UtcNow < limite);
            await Task.Delay(10);
        }
    }

    private static async Task Escrever(ContencaoSystemd.BarreiraDeLiberacao barreira, string linha)
    {
        await using var escrita = new FileStream($"/proc/self/fd/{barreira.DescritorDeEscrita}", FileMode.Open, FileAccess.Write);
        await escrita.WriteAsync(System.Text.Encoding.ASCII.GetBytes(linha));
    }

    private static async Task<(int Codigo, string[] Saida)> Fim(Process bootstrap)
    {
        var resto = await bootstrap.StandardOutput.ReadToEndAsync().WaitAsync(Prazo);
        await bootstrap.WaitForExitAsync().WaitAsync(Prazo);
        return (bootstrap.ExitCode, resto.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private static AgentProcessRequest Pedido(params string[] args) => new(AgentKind.Codex, AppContext.BaseDirectory,
        ["exec", "--runtimeconfig", Runtime, Probe, .. args]);

    private static async Task<string> Linha(InteractiveAgentProcess ator)
    {
        using var prazo = new CancellationTokenSource(Prazo);
        while (await ator.Output.WaitToReadAsync(prazo.Token))
            while (ator.Output.TryRead(out var linha)) if (linha.Stream == AgentOutputStream.StandardOutput) return linha.Text;
        throw new InvalidOperationException("sem saída");
    }

    private sealed class Resolver(string executavel) : IAgentExecutableResolver
    {
        public string? Resolve(AgentKind agent) => executavel;
    }
}

internal sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Bootstrap da contenção estrita existe só em Linux.";
    }
}

internal sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Bootstrap da contenção estrita existe só em Linux.";
    }
}

internal sealed class LinuxNativeStraceTheoryAttribute : TheoryAttribute
{
    public LinuxNativeStraceTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Cenário específico de cgroups/systemd Linux.";
        else if (Environment.GetEnvironmentVariable("DANTE_TEST_NATIVE_CONTAINMENT") != "1")
            Skip = "Integração nativa exige laboratório autorizado: DANTE_TEST_NATIVE_CONTAINMENT=1.";
        else if (!File.Exists("/usr/bin/strace")) Skip = "Regressão sob ptrace exige /usr/bin/strace.";
    }
}
