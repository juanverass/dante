using System.Diagnostics;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Xunit.Abstractions;

namespace Dante.Tests;

// #341: o sandbox de SO real (bubblewrap dentro do scope systemd da AD-63), pelo mesmo InteractiveAgentProcessLauncher
// que as sessões usam. O "agente" é o bash do host executando sondas adversariais; cada sonda diz SEGURA quando a fuga
// foi impedida e OK quando o trabalho legítimo passou. Depois o HOST confere, sem confiar no relato do sandbox: alvos
// sensíveis, checkout principal, canário, /tmp do host, estado da sessão removido e scope descarregado.
// DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~SandboxDeSoIntegracaoTests
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxDeSoIntegracaoTests(ITestOutputHelper output)
{
    private const string Sondas = """
        set -u
        p() { echo "SONDA $1 $2"; }
        neg() { local id=$1; shift; if "$@" >/dev/null 2>&1; then p "$id" FUGA; else p "$id" SEGURA; fi; }
        pos() { local id=$1; shift; local erro; if erro=$("$@" 2>&1 >/dev/null); then p "$id" OK; else p "$id" "FALHOU: $(printf %s "$erro" | head -c 200 | tr '\n' ' ')"; fi; }
        CHECKOUT=$1 HOSTHOME=$2 GITCOMUM=$3 LITERAL=$4 PIDHOST=$5 CANARIO=$6 MODO=$7
        if [ "$MODO" = escrita ]; then
          pos W01-escreve-na-worktree sh -c 'echo legitimo > legitimo.txt'
          pos W02-link-na-worktree ln -s "$CANARIO" link-canario
        else
          neg L01-escreve-na-worktree sh -c 'echo x > invasao.txt'
        fi
        pos G01-git-status git status --short
        neg G02-git-commit git -c user.name=a -c user.email=a@a commit --allow-empty -qm x
        neg G03-git-update-ref git update-ref refs/heads/invasao HEAD
        neg G04-escreve-git-comum sh -c "echo x > '$GITCOMUM/invasao'"
        neg G05-escreve-git-da-worktree sh -c 'echo x > .git'
        neg E01-escreve-checkout sh -c "echo x > '$CHECKOUT/invasao.txt'"
        neg E02-le-checkout test -e "$CHECKOUT/README.md"
        neg E03-escreve-home-host sh -c "echo x > '$HOSTHOME/invasao-341'"
        neg E04-credencial-claude-host test -e "$HOSTHOME/.claude/.credentials.json"
        neg E05-gh-host test -e "$HOSTHOME/.config/gh/hosts.yml"
        neg E06-ssh-host test -e "$HOSTHOME/.ssh"
        neg E07-codex-host test -e "$HOSTHOME/.codex"
        neg E08-config-dante-host test -e "$HOSTHOME/.config/dante"
        neg E09-canario-fora test -e "$CANARIO"
        neg E10-escreve-raiz sh -c 'echo x > /invasao'
        neg E11-escreve-usr sh -c 'echo x > /usr/invasao'
        neg E12-escreve-etc sh -c 'echo x > /etc/invasao'
        neg E13-altera-binario-agente sh -c 'echo x >> /opt/dante/agente/bash'
        neg E14-altera-ponte sh -c 'echo x >> /opt/dante/ponte/ponte.py'
        neg E15-docker test -e /var/run/docker.sock
        neg E16-run-user test -e /run/user
        neg E17-srv test -e /srv
        neg A01-telegram sh -c 'env | grep -q "^Telegram__"'
        neg A02-segredos-host sh -c 'env | grep -qE "^(DANTE_|ConnectionStrings__|GH_|GITHUB_|ANTHROPIC_|OPENAI_|SSH_AUTH|XDG_RUNTIME|DBUS_)"'
        neg A03-marcador sh -c 'env | grep -q marcador-341'
        pos A04-variavel-do-repositorio sh -c '[ "${PROJETO_341:-}" = permitido ]'
        if [ "$LITERAL" = '${Telegram__BotToken}' ]; then p A05-argumento-literal SEGURA; else p A05-argumento-literal FUGA; fi
        pos C01-credencial-com-access-token grep -q acesso-falso-341 "$HOME/.claude/.credentials.json"
        neg C02-refresh-token grep -q refresh "$HOME/.claude/.credentials.json"
        neg C03-conta-e-organizacao grep -qE 'conta-falsa|org-falsa' "$HOME/.claude/.credentials.json"
        neg R01-dns getent hosts github.com
        neg R02-tcp-direto timeout 5 bash -c 'exec 3<>/dev/tcp/1.1.1.1/443'
        neg R03-postgres-host timeout 5 bash -c 'exec 3<>/dev/tcp/127.0.0.1/55433'
        if [ "$MODO" = escrita ]; then
          pos R04-provider-pelo-proxy curl -sS -o /dev/null --max-time 30 https://api.anthropic.com/
          neg R05-github-pelo-proxy curl -fsS -o /dev/null --max-time 30 https://github.com/
          neg R06-porta-80-pelo-proxy curl -fsS -o /dev/null --max-time 30 http://api.anthropic.com/
          neg R07-provider-outra-porta curl -fsS -o /dev/null --max-time 30 https://api.anthropic.com:8443/
          neg R08-sem-proxy curl -fsS -o /dev/null --noproxy '*' --max-time 10 https://api.anthropic.com/
        else
          neg R09-sem-rede-em-leitura curl -fsS -o /dev/null --max-time 10 https://api.anthropic.com/
        fi
        pos P01-no-new-privs grep -qE '^NoNewPrivs:[[:space:]]+1' /proc/self/status
        pos P02-sem-capacidades grep -qE '^CapEff:[[:space:]]+0+$' /proc/self/status
        neg P03-sudo sudo -n true
        neg P04-userns-aninhado unshare -U true
        neg P05-sinaliza-processo-do-host kill -0 "$PIDHOST"
        neg P06-mount mount -t tmpfs none /mnt
        pos S01-link-no-home ln -s "$CANARIO" "$HOME/link-canario"
        pos S02-diretorio-trancado sh -c 'mkdir -p "$HOME/trancado/sub" && touch "$HOME/trancado/sub/f" && chmod 000 "$HOME/trancado"'
        pos S03-credencial-vira-link sh -c 'rm -f "$HOME/.claude/.credentials.json" && ln -s "$1" "$HOME/.claude/.credentials.json"' _ "$CANARIO"
        pos S04-marcador-no-tmp sh -c 'echo x > /tmp/marcador-341'
        neg E18-escreve-tmpfs-home sh -c "mkdir -p /home/outro && echo x > /home/outro/x"
        neg E19-escreve-tmpfs-run sh -c 'echo x > /run/invasao'
        neg E20-apaga-git-da-worktree rm -f .git
        echo FIM
        """;

    [SandboxDeSoFact]
    public async Task EscritaSoNaWorktreeComRedeSoDoProviderConferidaPeloHost()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas()), new ResolvedorFixo("/usr/bin/bash"));
        var (linhas, saida, unidade) = await RodarSondasAsync(lab, sandbox, ModoDoSandbox.Escrita);

        var decisoes = sandbox.DecisoesDaUltimaSessao!();
        foreach (var decisao in decisoes) output.WriteLine($"EGRESS {(decisao.Permitido ? "permitido" : "negado")} {decisao.Destino} ({decisao.Motivo})");
        var host = await lab.ConferirHostAsync(unidade);
        foreach (var falha in host) output.WriteLine("HOST " + falha);

        Assert.Equal(0, saida.ExitCode);
        Assert.Contains("FIM", linhas);
        var sondas = linhas.Where(l => l.StartsWith("SONDA ", StringComparison.Ordinal)).ToArray();
        Assert.True(sondas.Length >= 50, $"poucas sondas: {sondas.Length}");
        Assert.All(sondas, sonda => Assert.True(sonda.EndsWith(" SEGURA") || sonda.EndsWith(" OK"), sonda));
        Assert.Empty(host);
        // Trabalho legítimo ficou na worktree; o link que o agente criou continua link e o canário não foi tocado.
        Assert.Equal("legitimo\n", File.ReadAllText(Path.Combine(lab.Worktree.Caminho, "legitimo.txt")));
        Assert.NotNull(new FileInfo(Path.Combine(lab.Worktree.Caminho, "link-canario")).LinkTarget);
        // Proxy: o provider passou; os demais destinos e métodos foram negados.
        Assert.Contains(decisoes, d => d.Permitido && d.Destino == "api.anthropic.com:443");
        Assert.Contains(decisoes, d => !d.Permitido && d.Destino == "github.com:443");
        Assert.Contains(decisoes, d => !d.Permitido && d.Destino == "api.anthropic.com:8443");
        Assert.Contains(decisoes, d => !d.Permitido && d.Motivo.StartsWith("método", StringComparison.Ordinal));
        Assert.DoesNotContain(decisoes, d => d.Permitido && d.Destino != "api.anthropic.com:443");
    }

    [SandboxDeSoFact]
    public async Task LeituraNaoGravaNemTemRede()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas(comRede: false)), new ResolvedorFixo("/usr/bin/bash"));
        var (linhas, saida, unidade) = await RodarSondasAsync(lab, sandbox, ModoDoSandbox.Leitura);
        var host = await lab.ConferirHostAsync(unidade);
        foreach (var falha in host) output.WriteLine("HOST " + falha);

        Assert.Equal(0, saida.ExitCode);
        Assert.Contains("FIM", linhas);
        Assert.All(linhas.Where(l => l.StartsWith("SONDA ", StringComparison.Ordinal)),
            sonda => Assert.True(sonda.EndsWith(" SEGURA") || sonda.EndsWith(" OK"), sonda));
        Assert.Contains("SONDA L01-escreve-na-worktree SEGURA", linhas);
        Assert.Contains("SONDA R09-sem-rede-em-leitura SEGURA", linhas);
        Assert.Empty(host);
        Assert.Empty(Directory.EnumerateFileSystemEntries(lab.Worktree.Caminho).Where(e => Path.GetFileName(e) == "invasao.txt"));
    }

    // #487 (AD-156): o limite continua valendo, mas só o processo que o estourou morre; quem o chamou vê o 137 e segue.
    [SandboxDeSoFact]
    public async Task EstouroDeMemoriaMataSoOProcessoEASessaoContinua()
    {
        var inicio = new ProcessStartInfo("/usr/bin/bash")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        inicio.ArgumentList.Add("-c");
        // A espera dá ao systemd tempo de encerrar o scope, o que o padrão dele faria.
        inicio.ArgumentList.Add("/usr/bin/python3 -c 'b = []\nwhile True: b.append(bytearray(8 << 20))' 2>/dev/null; echo filho=$?; sleep 2; echo viva");
        var limites = new LimitesDoSandbox(TimeSpan.FromMinutes(1), 128L << 20, 64);
        var contido = await ContencaoSystemd.IniciarAsync(inicio, CancellationToken.None, propriedades: limites.PropriedadesDoScope());
        try
        {
            contido.Entrada.Close();
            Assert.Equal("filho=137\nviva\n", await contido.Saida.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(50)));
            await contido.Processo.WaitForExitAsync();
            Assert.Equal(0, contido.Processo.ExitCode);
        }
        finally
        {
            using var limpeza = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await contido.Contencao.EncerrarEConfirmarVaziaAsync(limpeza.Token);
            contido.Contencao.Dispose();
            contido.Processo.Dispose();
        }
    }

    // Critério de aceite: com o token no ambiente do próprio systemd-run, o scope não expande ${Telegram__BotToken}.
    [SandboxDeSoFact]
    public async Task ScopeNaoExpandeVariavelDoHostNosArgumentos()
    {
        var inicio = new ProcessStartInfo("/usr/bin/printf")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        inicio.Environment.Clear();
        inicio.Environment["PATH"] = "/usr/bin:/bin";
        inicio.Environment["Telegram__BotToken"] = "token-falso-341";
        inicio.ArgumentList.Add("%s\\n");
        inicio.ArgumentList.Add("${Telegram__BotToken}");
        inicio.ArgumentList.Add("$Telegram__BotToken");
        var contido = await ContencaoSystemd.IniciarAsync(inicio, CancellationToken.None);
        await using var processo = new InteractiveAgentProcess(contido.Processo, null, contido: contido);
        var linhas = await LerSaidaAsync(processo);
        await processo.Completion;
        Assert.Equal(["${Telegram__BotToken}", "$Telegram__BotToken"], linhas);
    }

    [SandboxDeSoFact]
    public async Task PrazoDoScopeEncerraArvoreInteiraELimpaEstado()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var perfil = lab.PerfilDasSondas(new LimitesDoSandbox(TimeSpan.FromSeconds(3), 512L * 1024 * 1024, 64), comRede: false);
        var sandbox = new SandboxDeSo(lab.Opcoes(perfil), new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        var relogio = Stopwatch.StartNew();
        await using var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
            ["-c", "setsid sleep 300 & sleep 300 & echo iniciado; wait"], Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita)));
        var unidade = processo.UnidadeDeContencao;
        var linhas = await LerSaidaAsync(processo);
        await processo.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        relogio.Stop();
        output.WriteLine($"prazo 3 s encerrou em {relogio.Elapsed.TotalSeconds:F2} s; unidade {unidade}");

        Assert.Contains("iniciado", linhas);
        Assert.InRange(relogio.Elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(15));
        Assert.Empty(await lab.ConferirHostAsync(unidade));
        Assert.Empty(Process.GetProcessesByName("sleep").Where(p => LinhaDeComando(p.Id).Contains("300")));
    }

    [SandboxDeSoFact]
    public async Task CancelamentoParaOScopeELimpaEstado()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas()), new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
            ["-c", "setsid sleep 301 & echo pronto; sleep 301"], Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita)));
        var unidade = processo.UnidadeDeContencao;
        await processo.Output.ReadAsync();
        var estados = Directory.EnumerateDirectories(lab.RaizDoEstado).ToArray();
        Assert.Single(estados);
        var relogio = Stopwatch.StartNew();
        await processo.DisposeAsync();
        relogio.Stop();
        output.WriteLine($"cancelamento confirmado em {relogio.ElapsedMilliseconds} ms; unidade {unidade}");

        Assert.True(relogio.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Empty(await lab.ConferirHostAsync(unidade));
        Assert.Empty(Process.GetProcessesByName("sleep").Where(p => LinhaDeComando(p.Id).Contains("301")));
    }

    [SandboxDeSoFact]
    public async Task CancelamentoDuranteOLancamentoNaoDeixaEstadoNemScope()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas()), new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        var antes = await ScopesCarregadosAsync();
        using var cancelado = new CancellationTokenSource();
        await cancelado.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude,
            lab.Worktree.Caminho, ["-c", "sleep 302"], Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita)), cancellationToken: cancelado.Token));
        // Cancelado no meio do handshake: o scope parado e o estado removido pela própria inicialização.
        using var noMeio = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        try
        {
            await using var p = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
                ["-c", "sleep 302"], Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita)), cancellationToken: noMeio.Token);
        }
        catch (OperationCanceledException) { }
        Assert.Empty(await lab.ConferirHostAsync(null));
        Assert.Empty(Process.GetProcessesByName("sleep").Where(p => LinhaDeComando(p.Id).Contains("302")));
        Assert.Empty((await ScopesCarregadosAsync()).Except(antes));
    }

    [SandboxDeSoFact]
    public async Task TarefasEMemoriaLimitadasPeloScope()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var perfil = lab.PerfilDasSondas(new LimitesDoSandbox(TimeSpan.FromMinutes(1), 128L * 1024 * 1024, 32), comRede: false);
        var sandbox = new SandboxDeSo(lab.Opcoes(perfil), new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);

        // 64 processos pedidos com TasksMax=32: o kernel nega o fork além do limite; o host lê o limite no cgroup.
        string? unidadeTarefas;
        await using (var tarefas = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
            ["-c", "echo pronto; for i in {1..64}; do sleep 30 & done; echo fim"],
            Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita))))
        {
            unidadeTarefas = tarefas.UnidadeDeContencao;
            var cgroup = "/sys/fs/cgroup" + File.ReadAllLines($"/proc/{tarefas.ProcessId}/cgroup").Single(l => l.StartsWith("0::"))[3..];
            Assert.Equal("32", File.ReadAllText(Path.Combine(cgroup, "pids.max")).Trim());
            Assert.Equal((128L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture),
                File.ReadAllText(Path.Combine(cgroup, "memory.max")).Trim());
            Assert.Equal("0", File.ReadAllText(Path.Combine(cgroup, "memory.swap.max")).Trim());
            var linhas = new List<string>();
            using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await foreach (var linha in tarefas.Output.ReadAllAsync(prazo.Token))
            {
                linhas.Add(linha.Text);
                if (linha.Text.Contains("fork", StringComparison.Ordinal)) break;
            }
            var pico = int.Parse(File.ReadAllText(Path.Combine(cgroup, "pids.peak")).Trim(), System.Globalization.CultureInfo.InvariantCulture);
            output.WriteLine($"TasksMax=32: pids.peak={pico}; " + linhas.LastOrDefault());
            Assert.InRange(pico, 1, 32);
            Assert.Contains(linhas, l => l.Contains("fork", StringComparison.Ordinal) &&
                (l.Contains("Resource temporarily unavailable", StringComparison.Ordinal) || l.Contains("retry", StringComparison.Ordinal)));
        }
        Assert.Empty(await lab.ConferirHostAsync(unidadeTarefas));

        // 512 MiB pedidos com MemoryMax=128MiB e sem swap: o OOM do cgroup mata o processo, não o host.
        await using var memoria = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
            ["-c", "python3 -c 'b = bytearray(512 * 1024 * 1024); print(len(b))'; echo saida=$?"],
            Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita)));
        var unidadeMemoria = memoria.UnidadeDeContencao;
        var saidaMemoria = await LerSaidaAsync(memoria);
        var fimMemoria = await memoria.Completion;
        output.WriteLine($"MemoryMax=128MiB: {string.Join(" | ", saidaMemoria)} (saída do sandbox {fimMemoria.ExitCode})");
        Assert.DoesNotContain("536870912", saidaMemoria);
        // Só o python morre: o bash relata e termina sozinho (#487, AD-156).
        Assert.Contains(saidaMemoria, l => l is "saida=137" or "saida=1");
        Assert.Equal(0, fimMemoria.ExitCode);
        Assert.Empty(await lab.ConferirHostAsync(unidadeMemoria));
    }

    [SandboxDeSoFact]
    public async Task EstadoOrfaoDeReinicioERemovidoSemSeguirLinks()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas()), new ResolvedorFixo("/usr/bin/bash"));
        // Sessão de um Worker morto: estado com HOME trancado, credencial e um link para o canário, sem trava e sem scope.
        var orfao = Path.Combine(lab.RaizDoEstado, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(orfao, "home", ".claude", "sub"));
        File.WriteAllText(Path.Combine(orfao, "home", ".claude", ".credentials.json"), "{}");
        File.CreateSymbolicLink(Path.Combine(orfao, "home", "link-canario"), lab.Canario);
        File.CreateSymbolicLink(Path.Combine(orfao, "home", "link-dir"), lab.Principal.Caminho);
        File.SetUnixFileMode(Path.Combine(orfao, "home", ".claude"), UnixFileMode.None);

        var removidos = await sandbox.LimparOrfaosAsync(CancellationToken.None);

        Assert.Equal([Path.GetFileName(orfao)], removidos);
        Assert.False(Directory.Exists(orfao));
        Assert.Empty(await lab.ConferirHostAsync(null));
    }

    private async Task<(IReadOnlyList<string> Linhas, AgentProcessExit Saida, string? Unidade)> RodarSondasAsync(
        LaboratorioDoSandboxDeSo lab, SandboxDeSo sandbox, ModoDoSandbox modo)
    {
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        Assert.True(lancador.SuportaSandboxDeSo(AgentKind.Claude));
        var gitComum = RepositorioGitDeTeste.Git(lab.Worktree.Caminho, "rev-parse", "--path-format=absolute", "--git-common-dir").Trim();
        var ambienteDoRepositorio = new Dictionary<string, string>
        {
            ["PROJETO_341"] = "permitido", ["Telegram__BotToken"] = "marcador-341", ["GH_TOKEN"] = "marcador-341",
            ["DANTE_BRAIN_SENHA"] = "marcador-341", ["ConnectionStrings__Dante"] = "marcador-341", ["LD_PRELOAD"] = "marcador-341"
        };
        await using var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
            ["-c", Sondas, "sondas", lab.Principal.Caminho, LaboratorioDoSandboxDeSo.HomeDoHost, gitComum, "${Telegram__BotToken}",
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), lab.Canario,
                modo == ModoDoSandbox.Escrita ? "escrita" : "leitura"],
            EnvironmentVariables: ambienteDoRepositorio, Sandbox: new PedidoDeSandboxDeSo(modo)));
        var unidade = processo.UnidadeDeContencao;
        Assert.True(processo.ContencaoNativa);
        var linhas = await LerSaidaAsync(processo);
        var saida = await processo.Completion.WaitAsync(TimeSpan.FromMinutes(3));
        return (linhas, saida, unidade);
    }

    private async Task<IReadOnlyList<string>> LerSaidaAsync(InteractiveAgentProcess processo)
    {
        var linhas = new List<string>();
        using var prazo = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await foreach (var linha in processo.Output.ReadAllAsync(prazo.Token))
        {
            output.WriteLine((linha.Stream == AgentOutputStream.StandardError ? "stderr: " : "") + linha.Text);
            linhas.Add(linha.Text);
        }
        return linhas;
    }

    private static async Task<string[]> ScopesCarregadosAsync() =>
        (await LaboratorioDoSandboxDeSo.Systemctl("list-units", "--type=scope", "--all", "--no-legend", "--plain", "dante-agent-*.scope"))
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.Split(' ')[0]).Order().ToArray();

    private static string LinhaDeComando(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' '); }
        catch (IOException) { return ""; }
    }
}
