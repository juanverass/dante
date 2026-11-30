using System.Diagnostics;
using System.Security.Cryptography;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Xunit.Abstractions;

namespace Dante.Tests;

// #341, item 5: a toolchain .NET do próprio D.A.N.T.E. dentro do sandbox de SO, sem rede: restore offline do cache NuGet
// do host montado só leitura, build e testes com um PostgreSQL 17 descartável (contêiner com --network none) alcançável
// só pelo socket Unix montado no sandbox. O CI externo continua sendo a autoridade dos testes (D2); isto prova que o
// agente consegue validar o próprio trabalho sem afrouxar o sandbox. Cria uma worktree descartável do repositório e um
// contêiner; remove os dois no fim.
// DANTE_TEST_OS_SANDBOX=1 DANTE_TEST_SANDBOX_TOOLCHAIN=1 [DANTE_TEST_SANDBOX_TOOLCHAIN_FILTRO=...] dotnet test --filter FullyQualifiedName~SandboxDeSoToolchainTests
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxDeSoToolchainTests(ITestOutputHelper output)
{
    [SandboxToolchainFact]
    public async Task RestoreBuildETestesOfflineComPostgreSqlSoPorSocket()
    {
        var repositorio = RaizDoRepositorio();
        var raiz = Path.Combine(LaboratorioDoSandboxDeSo.HomeDoHost, ".cache", "dsbt-" + Guid.NewGuid().ToString("N")[..8]);
        var worktree = Path.Combine(raiz, "dante");
        var socket = Path.Combine(raiz, "pg");
        var conteiner = "dsb341-" + Guid.NewGuid().ToString("N")[..8];
        var senha = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var cache = Path.Combine(LaboratorioDoSandboxDeSo.HomeDoHost, ".nuget", "packages");
        Directory.CreateDirectory(socket);
        File.SetUnixFileMode(socket, (UnixFileMode)0b111_111_111);
        try
        {
            await Exigir("git", "-C", repositorio, "worktree", "add", "-q", "--detach", worktree, "HEAD");
            await Exigir("docker", "run", "-d", "--rm", "--name", conteiner, "--network", "none", "-e", "POSTGRES_PASSWORD=" + senha,
                "-v", socket + ":/var/run/postgresql", "--tmpfs", "/var/lib/postgresql/data:rw", "pgvector/pgvector:0.8.7-pg17");
            for (var i = 0; i < 60 && (await Rodar("docker", "exec", conteiner, "pg_isready", "-q")) != 0; i++) await Task.Delay(1000);
            var impressaoDoCache = Impressao(cache);

            var perfil = new PerfilDeSandboxDoProvedor
            {
                NomeDoExecutavel = "bash", Limites = new LimitesDoSandbox(TimeSpan.FromMinutes(40), 12L * 1024 * 1024 * 1024, 4096)
            };
            var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
            {
                RaizDoEstado = Path.Combine(raiz, "e"), CacheNuGet = cache,
                Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = perfil }
            }, new ResolvedorFixo("/usr/bin/bash"));
            var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
                new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
            var filtro = Environment.GetEnvironmentVariable("DANTE_TEST_SANDBOX_TOOLCHAIN_FILTRO");
            var teste = (string.IsNullOrWhiteSpace(filtro) ? "dotnet test Dante.sln --no-build" : "dotnet test Dante.sln --no-build --filter \"$1\"") +
                " --blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none --logger \"console;verbosity=normal\"";
            var relogio = Stopwatch.StartNew();
            await using var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, worktree,
                // O log vai para a worktree (gravável) e o host o lê depois: não depende do pipe de saída da sessão.
                ["-c", "{ getent hosts api.nuget.org >/dev/null && echo REDE-DISPONIVEL; " +
                       "dotnet restore Dante.sln && dotnet build Dante.sln --no-restore -v q -nologo && " + teste + "; echo rc=$?; } " +
                       "> toolchain.log 2>&1 < /dev/null; tail -n 3 toolchain.log",
                    "toolchain", filtro ?? ""],
                Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita)
                {
                    ComCacheNuGet = true, PostgreSqlDeTeste = new PostgreSqlDeTesteDoSandbox(socket, "postgres", senha)
                }));
            var linhas = new List<string>();
            using var prazo = new CancellationTokenSource(TimeSpan.FromMinutes(45));
            await foreach (var linha in processo.Output.ReadAllAsync(prazo.Token)) linhas.Add(linha.Text);
            var saida = await processo.Completion;
            relogio.Stop();
            output.WriteLine($"saída do processo: {saida.ExitCode} (morto pelo D.A.N.T.E.: {saida.Killed})");
            linhas = [.. File.ReadAllLines(Path.Combine(worktree, "toolchain.log"))];
            foreach (var linha in linhas.Where(l => Resumo(l) || l.Contains("Com falha", StringComparison.Ordinal) ||
                         l.StartsWith("rc=", StringComparison.Ordinal) || l.Contains("error", StringComparison.Ordinal) || l.Contains("NU1", StringComparison.Ordinal) ||
                         l.Contains("REDE", StringComparison.Ordinal)).Distinct().Take(40))
                output.WriteLine(linha);
            output.WriteLine($"duração no sandbox: {relogio.Elapsed.TotalMinutes:F1} min; unidade {processo.UnidadeDeContencao}");
            foreach (var linha in linhas.Where(l => l.TrimStart().StartsWith("Total tests", StringComparison.Ordinal) ||
                         System.Text.RegularExpressions.Regex.IsMatch(l, "^\\s+(Passed|Failed|Skipped):\\s+\\d+")))
                output.WriteLine("resumo: " + linha.Trim());
            if (!linhas.Contains("rc=0"))
                foreach (var linha in linhas.TakeLast(60)) output.WriteLine("| " + linha);

            Assert.Contains("rc=0", linhas);
            Assert.DoesNotContain("REDE-DISPONIVEL", linhas);
            // LANG=C.UTF-8 no sandbox: o VSTest resume em inglês.
            Assert.Contains(linhas, Resumo);
            Assert.DoesNotContain(linhas, l => l.Contains("Failed!", StringComparison.Ordinal) || l.Contains("aborted", StringComparison.Ordinal));
            Assert.DoesNotContain(linhas, l => l.Contains("Defina DANTE_TEST_POSTGRES para PostgreSQL de teste", StringComparison.Ordinal));
            // O cache do host foi só lido.
            Assert.Equal(impressaoDoCache, Impressao(cache));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(raiz, "e")));
        }
        finally
        {
            // stop (não rm -f): o PostgreSQL apaga o próprio socket e a trava, que são do uid do contêiner.
            await Rodar("docker", "stop", "-t", "20", conteiner);
            await Rodar("docker", "rm", "-f", conteiner);
            if (Environment.GetEnvironmentVariable("DANTE_TEST_SANDBOX_TOOLCHAIN_MANTER") == "1") output.WriteLine("worktree mantida: " + worktree);
            else await Rodar("git", "-C", repositorio, "worktree", "remove", "--force", worktree);
            // O diretório do socket é do uid do contêiner; vazio depois do stop, sai com rmdir.
            try { Directory.Delete(socket); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (Environment.GetEnvironmentVariable("DANTE_TEST_SANDBOX_TOOLCHAIN_MANTER") != "1")
                try { EstadoDoSandbox.RemoverSemSeguirLinks(raiz); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static bool Resumo(string linha) => linha.Contains("Passed!", StringComparison.Ordinal) ||
        linha.Contains("Aprovado!", StringComparison.Ordinal) || linha.Contains("Test Run Successful", StringComparison.Ordinal);

    // Nomes e datas do primeiro nível do cache: restore que gravasse nele mudaria algo aqui.
    private static string Impressao(string cache) => string.Join("|", new DirectoryInfo(cache).EnumerateDirectories()
        .OrderBy(d => d.Name, StringComparer.Ordinal).Select(d => d.Name + "@" + d.LastWriteTimeUtc.Ticks));

    private static string RaizDoRepositorio()
    {
        var diretorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (diretorio is not null && !File.Exists(Path.Combine(diretorio.FullName, "Dante.sln"))) diretorio = diretorio.Parent;
        return diretorio?.FullName ?? throw new InvalidOperationException("Dante.sln não encontrado acima do diretório dos testes.");
    }

    private static async Task Exigir(params string[] comando)
    {
        if (await Rodar(comando) != 0) throw new InvalidOperationException(string.Join(' ', comando.Take(3)) + " falhou.");
    }

    private static async Task<int> Rodar(params string[] comando)
    {
        var inicio = new ProcessStartInfo(comando[0]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argumento in comando.Skip(1)) inicio.ArgumentList.Add(argumento);
        using var processo = Process.Start(inicio)!;
        await Task.WhenAll(processo.StandardOutput.ReadToEndAsync(), processo.StandardError.ReadToEndAsync());
        await processo.WaitForExitAsync();
        return processo.ExitCode;
    }

    private sealed class SandboxToolchainFactAttribute : FactAttribute
    {
        public SandboxToolchainFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Sandbox de SO disponível somente em Linux.";
            else if (Environment.GetEnvironmentVariable("DANTE_TEST_OS_SANDBOX") != "1" ||
                     Environment.GetEnvironmentVariable("DANTE_TEST_SANDBOX_TOOLCHAIN") != "1")
                Skip = "Toolchain .NET no sandbox (Docker e alguns minutos); rode com DANTE_TEST_OS_SANDBOX=1 DANTE_TEST_SANDBOX_TOOLCHAIN=1.";
        }
    }
}
