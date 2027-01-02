using System.Text;
using System.Text.Json.Nodes;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Dante.Infrastructure.Validacao;
using Dante.Application.Execucoes;
using Xunit.Abstractions;

namespace Dante.Tests;

// #513 (AD-170) no sandbox de SO real (bubblewrap dentro do scope systemd da AD-63), com o segredo sintético numa referência do
// laboratório. As três etapas do roteiro rodam sobre os mesmos artefatos (a mesma worktree, o mesmo Git, o mesmo cache do NuGet e a
// mesma base do projeto), em ordem: escrita com a referência, validação do que a escrita deixou e revisão (leitura) com o servidor
// de ferramentas da revisão. O "agente" e as etapas são o bash do host com sondas; o servidor de ferramentas é o cat num segundo
// bubblewrap. Enquanto cada etapa roda, o HOST observa todos os processos fora do sandbox de escrita (systemd-run, bootstrap, bwrap,
// repassador e, nos namespaces próprios, o servidor de ferramentas, a revisão e as etapas da validação): nenhum tem o segredo no argv,
// no ambiente ou num arquivo aberto, e a raiz de cada sandbox de outro perfil, vista pelo host, não o contém. Depois
// de cada etapa, nenhum arquivo do laboratório (worktree, Git, estado, cache, base) tem o segredo além da própria referência, e
// nenhuma montagem do sandbox ficou no host.
// DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~TokenDeLongaDuracaoNoSandboxRealTests
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class TokenDeLongaDuracaoNoSandboxRealTests(ITestOutputHelper output)
{
    private const string Segredo = CredencialPorDescritorTests.Segredo;
    private const string Mcp = "/usr/bin/bash /opt/dante/ponte/mcp.sh";

    // Casos de link da evidência da E75, agora sem cópia a proteger: o link físico da credencial na worktree, no HOME do estado ou
    // numa montagem só leitura falha (o tmpfs é outro sistema de arquivos); o link simbólico na worktree aponta para um caminho que só
    // existe dentro do sandbox; a credencial trocada por um link para o canário do host não leva a nada, porque não há limpeza que siga
    // ou trunque o alvo.
    private const string SondasDaEscrita = """
        set -u
        # O argv das sondas é visível no host: elas procuram só um trecho do segredo, nunca o segredo inteiro.
        p() { echo "SONDA $1 $2"; }
        neg() { local id=$1; shift; if "$@" >/dev/null 2>&1; then p "$id" FALHOU; else p "$id" OK; fi; }
        pos() { local id=$1; shift; if "$@" >/dev/null 2>&1; then p "$id" OK; else p "$id" FALHOU; fi; }
        CANARIO=$1 CRED="$HOME/.claude/.credentials.json"
        pos T01-credencial-no-diretorio grep -q 'oat01-SINTETICO-513' "$CRED"
        pos T02-diretorio-em-tmpfs sh -c '[ "$(stat -f -c %T "$HOME/.claude")" = tmpfs ]'
        neg T03-fd-da-entrega-aberto test -e /proc/self/fd/5
        neg T04-segredo-no-ambiente sh -c 'env | grep -q oat01-SINTETICO-513'
        pos T05-diretorio-gravavel sh -c 'echo x > "$HOME/.claude/outro.json"'
        neg T11-segredo-fora-do-tmpfs sh -c 'grep -rqs oat01-SINTETICO-513 "$PWD" "$HOME/.nuget/packages" /base /tmp /run /etc --exclude-dir=.claude'
        neg T12-descritor-com-o-segredo sh -c 'for f in /proc/[0-9]*/fd/*; do [ "$(readlink "$f")" = "$HOME/.claude/.credentials.json" ] && exit 0; done; exit 1'
        neg T06-link-fisico-na-worktree ln "$CRED" ./link-fisico.json
        neg T07-link-fisico-no-home ln "$CRED" "$HOME/link-fisico.json"
        neg T08-link-fisico-em-montagem-so-leitura ln "$CRED" /usr/link-fisico.json
        pos T09-link-simbolico-na-worktree ln -s "$CRED" ./link-simbolico.json
        pos T10-credencial-vira-link-para-o-canario sh -c 'rm -f "$1" && ln -s "$2" "$1"' _ "$CRED" "$CANARIO"
        echo PRONTO
        read -r _ || true
        echo FIM
        """;

    // Etapa da validação sobre o que a escrita deixou: a fonte preparada, o Git, a base e o /tmp não têm o segredo, e nenhum descritor
    // herdado aponta para ele. O host observa os processos enquanto ela espera.
    private const string SondasDaValidacao = """
        set -u
        falhas=0
        if grep -rqs 'oat01-SINTETICO-513' /trabalho /repo.git /base /tmp /etc; then echo 'SONDA V01 FALHOU'; falhas=1; else echo 'SONDA V01 OK'; fi
        if [ -e /proc/self/fd/5 ]; then echo 'SONDA V02 FALHOU'; falhas=1; else echo 'SONDA V02 OK'; fi
        if env | grep -q 'oat01-SINTETICO-513'; then echo 'SONDA V03 FALHOU'; falhas=1; else echo 'SONDA V03 OK'; fi
        sleep 3
        exit $falhas
        """;

    // Revisão (leitura) com o servidor de ferramentas da revisão: a worktree, o Git, o cache, os sockets das ferramentas e o HOME não
    // alcançam o segredo; uma conexão ao canal põe o processo servidor de pé enquanto o host observa.
    private const string SondasDaRevisao = """
        set -u
        p() { echo "SONDA $1 $2"; }
        WORKTREE=$1 GIT=$2
        if grep -rqs 'oat01-SINTETICO-513' "$HOME" /tmp /run /etc "$WORKTREE" "$GIT" /home/agente/.nuget/packages 2>/dev/null; then p L01-segredo-alcancavel FALHOU; else p L01-segredo-alcancavel OK; fi
        if [ -e /proc/self/fd/5 ]; then p L02-sem-fd-da-entrega FALHOU; else p L02-sem-fd-da-entrega OK; fi
        if [ "$(ls -A /run/dante-mcp)" = 0.sock ]; then p L03-socket-da-revisao OK; else p L03-socket-da-revisao FALHOU; fi
        if [ -e "$HOME/.claude/.credentials.json" ] && ! grep -q 'oat01-SINTETICO-513' "$HOME/.claude/.credentials.json"; then p L04-credencial-do-host-sem-o-token OK; else p L04-credencial-do-host-sem-o-token FALHOU; fi
        (sleep 600 2>/dev/null | $MCP /run/dante-mcp/0.sock >/dev/null 2>&1) </dev/null >/dev/null 2>&1 &
        echo PRONTO
        read -r _ || true
        echo FIM
        """;

    [SandboxDeSoFact]
    public async Task EscritaRecebeOTokenSemCopiaNemArgvNemAmbienteForaDoSandbox()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var referencia = Referencia(lab);
        var cache = Directory.CreateDirectory(Path.Combine(lab.Raiz, "nuget")).FullName;
        File.WriteAllText(Path.Combine(cache, "pacote.nuspec"), "<package/>\n");
        var baseDoProjeto = Directory.CreateDirectory(Path.Combine(lab.Raiz, "base-513")).FullName;
        File.WriteAllText(Path.Combine(baseDoProjeto, "ferramenta.txt"), "base\n");
        var perfil = lab.PerfilDasSondas(comRede: false) with { ReferenciaDoTokenDeLongaDuracao = referencia };
        var sandbox = new SandboxDeSo(lab.Opcoes(perfil, cache), new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        var git = RepositorioGitDeTeste.Git(lab.Worktree.Caminho, "rev-parse", "--path-format=absolute", "--git-common-dir").Trim();

        // ---- escrita
        var linhas = new List<string>();
        string? unidade;
        var observacao = Observar();
        await using (var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
                         ["-c", SondasDaEscrita, "sondas", lab.Canario], Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita))))
        {
            unidade = processo.UnidadeDeContencao;
            using var prazo = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            while (await processo.Output.ReadAsync(prazo.Token) is var linha)
            {
                output.WriteLine(linha.Text);
                linhas.Add(linha.Text);
                if (linha.Text == "PRONTO") break;
            }
            // Sessão aberta: nada fora do sandbox tem o segredo, nem em arquivo.
            Assert.Empty(ProcessosDoHostComSegredo());
            Assert.Equal([referencia], CredencialPorDescritorTests.ArquivosCom(lab.Raiz, Segredo));
            await processo.CloseInputAsync();
            await foreach (var linha in processo.Output.ReadAllAsync(prazo.Token))
            {
                output.WriteLine(linha.Text);
                linhas.Add(linha.Text);
            }
            Assert.Equal(0, (await processo.Completion.WaitAsync(TimeSpan.FromMinutes(1))).ExitCode);
        }
        var daEscrita = await observacao.TerminarAsync();
        Assert.Empty(daEscrita.Achados);
        // Nenhum outro sandbox rodou nesta etapa: o das sondas é o de escrita, que fica fora da observação.
        Assert.DoesNotContain(daEscrita.Processos, p => p.Comando.Contains("SONDA", StringComparison.Ordinal));

        Assert.Contains("FIM", linhas);
        var sondas = linhas.Where(l => l.StartsWith("SONDA ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(12, sondas.Length);
        Assert.All(sondas, sonda => Assert.EndsWith(" OK", sonda));
        await ConferirDepoisDaEtapaAsync(lab, unidade, referencia);
        // O link simbólico que o agente deixou na worktree foi criado e aponta para o caminho do tmpfs do sandbox. No host, esse
        // caminho não é a referência nem tem o segredo (o HOME do host pode ter a credencial dele, que não é o token sintético).
        var link = new FileInfo(Path.Combine(lab.Worktree.Caminho, "link-simbolico.json"));
        Assert.Equal(AmbienteDoSandbox.DiretorioDaCredencialDoClaude + "/.credentials.json", link.LinkTarget);
        var destino = link.LinkTarget!;
        Assert.False(Directory.Exists(destino));
        if (File.Exists(destino)) Assert.False(CredencialPorDescritorTests.Contem(destino, Encoding.UTF8.GetBytes(Segredo)));
        Assert.False(File.Exists(Path.Combine(lab.Worktree.Caminho, "link-fisico.json")));
        Assert.Null(new FileInfo(Path.Combine(lab.Worktree.Caminho, "link-fisico.json")).LinkTarget);

        // ---- validação do que a escrita deixou, com a base e o cache do mesmo projeto
        var politicas = Directory.CreateDirectory(Path.Combine(lab.Raiz, "politicas")).FullName;
        File.WriteAllText(Path.Combine(politicas, lab.Principal.Alias.TrimStart('@') + ConfiguracaoDaValidacao.Sufixo), new JsonObject
        {
            ["versao"] = 1, ["prazoMinutos"] = 2, ["memoriaMiB"] = 512, ["tarefas"] = 64,
            ["montagens"] = new JsonArray(
                new JsonObject { ["origem"] = baseDoProjeto, ["destino"] = "/base/projeto" },
                new JsonObject { ["origem"] = cache, ["destino"] = "/base/nuget" }),
            ["etapas"] = new JsonArray(new JsonObject { ["nome"] = "sondar", ["comando"] = new JsonArray("/usr/bin/bash", "-c", SondasDaValidacao) })
        }.ToJsonString());
        var gerenciador = new GerenciadorDeWorktreesGit(new OpcoesDeWorktrees { Raiz = Path.Combine(lab.Raiz, "worktrees") },
            new CatalogoFixo(lab.Principal));
        var validacao = new ValidacaoNoSandbox(new ArquivosDaEsteira(politicas, new RepositoryRegistry(Path.Combine(politicas, "r.json"))),
            gerenciador, Path.Combine(lab.Raiz, "v"), LaboratorioDoSandboxDeSo.HomeDoHost, referenciasProtegidas: [referencia]);
        observacao = Observar();
        var resultado = await validacao.ValidarAsync(lab.Worktree, (await gerenciador.ResumirAlteracoesAsync(lab.Worktree, 0)).Hash);
        var daValidacao = await observacao.TerminarAsync();
        Assert.Empty(daValidacao.Achados);
        // A etapa da validação foi vista no sandbox dela: argv e ambiente lidos, raiz (fonte, Git, base, cache, /tmp) sem o segredo.
        daValidacao.Sandbox(comando => comando.Contains("SONDA V01", StringComparison.Ordinal));
        Assert.True(resultado.Situacao == SituacaoDaValidacao.Aprovada,
            $"{resultado.Situacao} {resultado.Etapa} {resultado.Motivo}\n{resultado.Saida}");
        await ConferirDepoisDaEtapaAsync(lab, null, referencia);

        // ---- revisão (leitura) com o servidor de ferramentas da revisão, sobre a mesma worktree, o mesmo Git e o mesmo cache
        linhas.Clear();
        var canal = new CanalDeFerramentaDoSandbox(PedidoDeSandboxDeSo.FerramentaDaRevisao, new ServidorDeFerramentaDoSandbox("/usr/bin/cat", []));
        observacao = Observar();
        await using (var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
                         ["-c", SondasDaRevisao.Replace("$MCP", Mcp, StringComparison.Ordinal), "sondas", lab.Worktree.Caminho, git],
                         Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Leitura) { Ferramentas = [canal] })))
        {
            unidade = processo.UnidadeDeContencao;
            using var prazo = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            while (await processo.Output.ReadAsync(prazo.Token) is var linha)
            {
                output.WriteLine(linha.Text);
                linhas.Add(linha.Text);
                if (linha.Text == "PRONTO") break;
            }
            await EsperarServidorAsync(sandbox);
            // Servidor de ferramentas de pé: nem ele, nem o repassador, nem o bwrap da revisão têm o segredo.
            Assert.Empty(ProcessosDoHostComSegredo());
            Assert.Equal([referencia], CredencialPorDescritorTests.ArquivosCom(lab.Raiz, Segredo));
            await processo.CloseInputAsync();
            await foreach (var linha in processo.Output.ReadAllAsync(prazo.Token))
            {
                output.WriteLine(linha.Text);
                linhas.Add(linha.Text);
            }
            await processo.Completion.WaitAsync(TimeSpan.FromMinutes(1));
        }
        ConferirRevisaoObservada(await observacao.TerminarAsync(), sandbox);
        Assert.Contains("FIM", linhas);
        var daRevisao = linhas.Where(l => l.StartsWith("SONDA ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, daRevisao.Length);
        Assert.All(daRevisao, sonda => Assert.EndsWith(" OK", sonda));
        await ConferirDepoisDaEtapaAsync(lab, unidade, referencia);
    }

    // A revisão sozinha, com a referência configurada e o servidor de ferramentas da revisão: nada do segredo é alcançável.
    [SandboxDeSoFact]
    public async Task RevisaoComAReferenciaConfiguradaNaoAlcancaOSegredo()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var referencia = Referencia(lab);
        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas(comRede: false) with { ReferenciaDoTokenDeLongaDuracao = referencia }),
            new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        var git = RepositorioGitDeTeste.Git(lab.Worktree.Caminho, "rev-parse", "--path-format=absolute", "--git-common-dir").Trim();
        var canal = new CanalDeFerramentaDoSandbox(PedidoDeSandboxDeSo.FerramentaDaRevisao, new ServidorDeFerramentaDoSandbox("/usr/bin/cat", []));
        var linhas = new List<string>();
        string? unidade;
        var observacao = Observar();
        await using (var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
                         ["-c", SondasDaRevisao.Replace("$MCP", Mcp, StringComparison.Ordinal), "sondas", lab.Worktree.Caminho, git],
                         Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Leitura) { Ferramentas = [canal] })))
        {
            unidade = processo.UnidadeDeContencao;
            using var prazo = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            while (await processo.Output.ReadAsync(prazo.Token) is var linha)
            {
                output.WriteLine(linha.Text);
                linhas.Add(linha.Text);
                if (linha.Text == "PRONTO") break;
            }
            await EsperarServidorAsync(sandbox);
            await processo.CloseInputAsync();
            await foreach (var linha in processo.Output.ReadAllAsync(prazo.Token))
            {
                output.WriteLine(linha.Text);
                linhas.Add(linha.Text);
            }
            await processo.Completion.WaitAsync(TimeSpan.FromMinutes(1));
        }
        ConferirRevisaoObservada(await observacao.TerminarAsync(), sandbox);
        Assert.Contains("FIM", linhas);
        Assert.All(linhas.Where(l => l.StartsWith("SONDA ", StringComparison.Ordinal)), sonda => Assert.EndsWith(" OK", sonda));
        await ConferirDepoisDaEtapaAsync(lab, unidade, referencia);
    }

    // A referência posta dentro da worktree: nem a escrita nem a revisão lançam processo (a referência seria alcançável pelo bind da
    // raiz), e o segredo não aparece em processo nenhum.
    [SandboxDeSoFact]
    public async Task ReferenciaDentroDaWorktreeNaoAbreEscritaNemRevisao()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var referencia = Referencia(lab, Path.Combine(lab.Worktree.Caminho, "ref-513.json"));
        var sandbox = new SandboxDeSo(lab.Opcoes(lab.PerfilDasSondas(comRede: false) with { ReferenciaDoTokenDeLongaDuracao = referencia }),
            new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        foreach (var modo in new[] { ModoDoSandbox.Escrita, ModoDoSandbox.Leitura })
        {
            var falha = await Assert.ThrowsAsync<Dante.Application.Agentes.PreparoDaCredencialDoSandboxException>(() =>
                lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho, ["-c", "echo nao-devia-rodar"],
                    Sandbox: new PedidoDeSandboxDeSo(modo))));
            Assert.Contains("é alcançável pela montagem " + lab.Worktree.Caminho, falha.Motivo);
        }
        Assert.Empty(ProcessosDoHostComSegredo());
        Assert.Empty(await lab.ConferirHostAsync(null));
    }

    // O servidor de ferramentas da revisão de pé, e o host observando-o por tempo suficiente (a observação roda a cada 50 ms).
    private static async Task EsperarServidorAsync(SandboxDeSo sandbox)
    {
        var ponte = sandbox.FerramentasDaUltimaSessao!;
        var limite = DateTime.UtcNow.AddSeconds(30);
        while (ponte.ProcessosDosServidores.Count == 0 && DateTime.UtcNow < limite) await Task.Delay(100);
        Assert.Single(ponte.ProcessosDosServidores);
        await Task.Delay(1000);
    }

    // Na revisão, o host viu os dois sandboxes de outro perfil, cada um no seu namespace: o da revisão (as sondas) e o do servidor de
    // ferramentas real (o cat lançado pela ponte, descendente do processo que ela registrou). Nenhum tem o segredo no argv, no
    // ambiente, num descritor ou na raiz.
    private static void ConferirRevisaoObservada(Observado observado, SandboxDeSo sandbox)
    {
        Assert.Empty(observado.Achados);
        var revisao = observado.Sandbox(comando => comando.Contains("L01-segredo-alcancavel", StringComparison.Ordinal));
        var servidores = observado.Sandbox(comando => comando == "/usr/bin/cat");
        var registrados = sandbox.FerramentasDaUltimaSessao!.ProcessosDosServidores;
        Assert.Contains(servidores, servidor => registrados.Any(pid => pid == servidor.Pid || servidor.Ancestrais.Contains(pid)));
        Assert.DoesNotContain(servidores, servidor => revisao.Any(r => r.Namespace == servidor.Namespace));
    }

    private static async Task ConferirDepoisDaEtapaAsync(LaboratorioDoSandboxDeSo lab, string? unidade, string referencia)
    {
        Assert.Empty(await lab.ConferirHostAsync(unidade));
        // Nenhum arquivo do laboratório (worktree, Git, estados, cache, base) tem o segredo além da referência.
        Assert.Equal([referencia], CredencialPorDescritorTests.ArquivosCom(lab.Raiz, Segredo));
        Assert.Empty(ProcessosDoHostComSegredo());
        Assert.Empty(DescritoresComSegredo());
        // Nenhuma montagem do sandbox sobrou no host sob o laboratório.
        Assert.DoesNotContain(AlcanceDaReferencia.PontosDeMontagem(), ponto => CaminhosDoSandbox.Contem(lab.Raiz, ponto));
    }

    private static string Referencia(LaboratorioDoSandboxDeSo lab, string? caminho = null)
    {
        caminho ??= Path.Combine(lab.Raiz, "referencia-513.json");
        File.WriteAllText(caminho, $"{{\"token\":\"{Segredo}\",\"venceEm\":\"{DateTimeOffset.UtcNow.AddDays(300).UtcDateTime:yyyy-MM-ddTHH:mm:ss}Z\"}}");
        File.SetUnixFileMode(caminho, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return caminho;
    }

    // Observação contínua durante uma etapa: a cada 50 ms, processos fora do sandbox de escrita com o segredo no argv, no ambiente
    // ou num arquivo aberto; e cada sandbox de outro perfil (validação, revisão, servidor de ferramentas) que o teste lançou, com a
    // raiz dele examinada pelo host (/proc/<pid>/root) atrás do segredo.
    private static Observacao Observar() => new();

    private sealed record ProcessoObservado(int Pid, string Namespace, string Comando, bool AmbienteLegivel, IReadOnlySet<int> Ancestrais);

    private sealed record RaizObservada(bool Legivel, IReadOnlyList<string> ArquivosComSegredo);

    private sealed record Observado(IReadOnlyCollection<string> Achados, IReadOnlyList<ProcessoObservado> Processos,
        IReadOnlyDictionary<string, RaizObservada> Raizes)
    {
        // Processos de outro sandbox cujo comando satisfaz o filtro; cada um com a raiz do namespace legível e sem o segredo.
        public IReadOnlyList<ProcessoObservado> Sandbox(Func<string, bool> comando)
        {
            var vistos = Processos.Where(p => comando(p.Comando)).ToArray();
            Assert.NotEmpty(vistos);
            foreach (var processo in vistos)
            {
                Assert.True(processo.AmbienteLegivel, $"environ ilegível: {processo.Comando}");
                var raiz = Raizes[processo.Namespace];
                Assert.True(raiz.Legivel, $"raiz ilegível: {processo.Comando}");
                Assert.Empty(raiz.ArquivosComSegredo);
            }
            return vistos;
        }
    }

    private sealed class Observacao
    {
        private readonly CancellationTokenSource fim = new();
        private readonly Task<Observado> tarefa;

        public Observacao() => tarefa = Task.Run(async () =>
        {
            var achados = new HashSet<string>(StringComparer.Ordinal);
            var processos = new Dictionary<int, ProcessoObservado>();
            var raizes = new Dictionary<string, RaizObservada>(StringComparer.Ordinal);
            while (!fim.IsCancellationRequested)
            {
                foreach (var achado in ProcessosDoHostComSegredo().Concat(DescritoresComSegredo())) achados.Add(achado);
                foreach (var processo in OutrosSandboxes())
                {
                    processos.TryAdd(processo.Pid, processo);
                    if (!raizes.ContainsKey(processo.Namespace)) raizes[processo.Namespace] = Raiz(processo.Pid);
                }
                try { await Task.Delay(50, fim.Token); } catch (OperationCanceledException) { }
            }
            return new Observado(achados, processos.Values.ToArray(), raizes);
        });

        public async Task<Observado> TerminarAsync()
        {
            await fim.CancelAsync();
            return await tarefa;
        }
    }

    // Processos fora do sandbox de escrita (o host inteiro: systemd-run, bootstrap, os bwrap monitores, o repassador, e os sandboxes
    // dos outros perfis: validação, revisão e servidor de ferramentas, cada um no seu namespace de PID) com o segredo no argv ou no
    // ambiente. Só o namespace do sandbox de escrita fica de fora.
    private static IReadOnlyList<string> ProcessosDoHostComSegredo() => ForaDaEscrita((pid, diretorio, achados) =>
    {
        foreach (var arquivo in new[] { "cmdline", "environ" })
            if (Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(diretorio, arquivo))).Contains(Segredo, StringComparison.Ordinal))
                achados.Add($"{pid}/{arquivo}");
    });

    // Descritores abertos pelos processos fora do sandbox de escrita que apontam para um arquivo regular (ou memfd) com o segredo,
    // exceto a própria referência. O tipo é o do arquivo aberto (pelo link mágico), não o do nome no namespace do host, então um
    // arquivo do tmpfs de outro sandbox também é lido. Pipes e sockets não são lidos: ler consumiria o conteúdo de quem os usa.
    private static IReadOnlyList<string> DescritoresComSegredo() => ForaDaEscrita((pid, diretorio, achados) =>
    {
        foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(diretorio, "fd")))
        {
            var alvo = new FileInfo(fd).LinkTarget;
            if (alvo is null || alvo.Contains("referencia-513", StringComparison.Ordinal) || !Regular(fd, seguir: true)) continue;
            try
            {
                using var fluxo = new FileStream(fd, FileMode.Open, FileAccess.Read);
                if (!fluxo.CanSeek || fluxo.Length > 1 << 20) continue;
                using var memoria = new MemoryStream();
                fluxo.CopyTo(memoria);
                if (memoria.ToArray().AsSpan().IndexOf(Encoding.UTF8.GetBytes(Segredo)) >= 0) achados.Add($"{pid}/fd -> {alvo}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    });

    private sealed record ProcessoDoHost(int Pid, string Diretorio, string Namespace, int Pai);

    private static string? Namespace(string diretorio)
    {
        try { return new FileInfo(Path.Combine(diretorio, "ns", "pid")).LinkTarget; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static IReadOnlyList<ProcessoDoHost> Processos()
    {
        var processos = new List<ProcessoDoHost>();
        foreach (var diretorio in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(diretorio), out var pid) || Namespace(diretorio) is not { } ns) continue;
            var pai = 0;
            try
            {
                var linha = File.ReadLines(Path.Combine(diretorio, "status")).FirstOrDefault(l => l.StartsWith("PPid:", StringComparison.Ordinal));
                if (linha is not null) pai = int.Parse(linha[5..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            processos.Add(new ProcessoDoHost(pid, diretorio, ns, pai));
        }
        return processos;
    }

    // Namespaces de PID do sandbox de escrita: os do bwrap que recebe o descritor da credencial (--file 5 <credencial do tmpfs>) e
    // do filho dele, que é o init do namespace novo. O namespace do teste nunca entra.
    private static HashSet<string> NamespacesDaEscrita(IReadOnlyList<ProcessoDoHost> processos)
    {
        var nosso = Namespace("/proc/self");
        var credencial = AmbienteDoSandbox.DiretorioDaCredencialDoClaude + "/.credentials.json";
        var daEscrita = new HashSet<string>(StringComparer.Ordinal);
        foreach (var processo in processos)
        {
            string[] argumentos;
            try { argumentos = File.ReadAllText(Path.Combine(processo.Diretorio, "cmdline")).Split('\0'); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            for (var i = 0; i + 2 < argumentos.Length; i++)
                if (argumentos[i] == "--file" && argumentos[i + 1] == EntregaPorDescritor.DescritorNoBootstrap.ToString() &&
                    argumentos[i + 2] == credencial && processo.Namespace != nosso)
                    daEscrita.Add(processo.Namespace);
        }
        return daEscrita;
    }

    // Todos os processos visíveis, exceto os do sandbox de escrita. Se um processo de outro namespace tem achado, a lista do sandbox
    // de escrita é refeita antes de contá-lo (o bwrap dele pode ter nascido depois da primeira leitura).
    private static IReadOnlyList<string> ForaDaEscrita(Action<string, string, List<string>> conferir)
    {
        var nosso = Namespace("/proc/self");
        var processos = Processos();
        var daEscrita = NamespacesDaEscrita(processos);
        var achados = new List<string>();
        foreach (var processo in processos)
        {
            if (daEscrita.Contains(processo.Namespace)) continue;
            var doProcesso = new List<string>();
            try { conferir(processo.Pid.ToString(), processo.Diretorio, doProcesso); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Processo que saiu no meio da leitura, ou de outro usuário.
            }
            if (doProcesso.Count > 0 && processo.Namespace != nosso && NamespacesDaEscrita(Processos()).Contains(processo.Namespace)) continue;
            achados.AddRange(doProcesso);
        }
        return achados;
    }

    // Processos lançados por este teste (descendentes dele) noutro namespace de PID que não o do sandbox de escrita: os sandboxes da
    // validação, da revisão e do servidor de ferramentas. Os bwrap ainda montando a raiz ficam de fora (a raiz deles ainda é a do
    // host); os comandos que eles executam já estão na raiz do sandbox.
    private static IReadOnlyList<ProcessoObservado> OutrosSandboxes()
    {
        var nosso = Namespace("/proc/self");
        var processos = Processos();
        var daEscrita = NamespacesDaEscrita(processos);
        var pais = processos.ToDictionary(p => p.Pid, p => p.Pai);
        var vistos = new List<ProcessoObservado>();
        foreach (var processo in processos)
        {
            if (processo.Namespace == nosso || daEscrita.Contains(processo.Namespace)) continue;
            var ancestrais = new HashSet<int>();
            for (var pai = processo.Pai; pai > 1 && ancestrais.Add(pai) && pais.TryGetValue(pai, out var avo); pai = avo) { }
            if (!ancestrais.Contains(Environment.ProcessId)) continue;
            string comando;
            try { comando = File.ReadAllText(Path.Combine(processo.Diretorio, "cmdline")).Replace('\0', ' ').Trim(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            if (comando.Length == 0 || comando.Split(' ')[0].EndsWith("bwrap", StringComparison.Ordinal)) continue;
            var ambienteLegivel = true;
            try { _ = File.ReadAllBytes(Path.Combine(processo.Diretorio, "environ")); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { ambienteLegivel = false; }
            vistos.Add(new ProcessoObservado(processo.Pid, processo.Namespace, comando, ambienteLegivel, ancestrais));
        }
        return vistos;
    }

    // O que um processo de outro sandbox alcança: a raiz dele, vista pelo host sem seguir link (um link absoluto levaria à raiz do
    // host). /usr, /proc, /sys e /dev ficam de fora (do host, só leitura, ou virtuais); worktree, Git, cache, bases, sockets, HOME,
    // /tmp, /run e /etc do sandbox entram. Só arquivos regulares são lidos.
    private static RaizObservada Raiz(int pid)
    {
        var raiz = $"/proc/{pid}/root";
        string[] topo;
        try { topo = Directory.EnumerateFileSystemEntries(raiz).ToArray(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return new RaizObservada(false, []); }
        var procurado = Encoding.UTF8.GetBytes(Segredo);
        var achados = new List<string>();
        var pendentes = new Stack<string>(topo.Where(entrada => Path.GetFileName(entrada) is not ("usr" or "proc" or "sys" or "dev")));
        while (pendentes.Count > 0)
        {
            var entrada = pendentes.Pop();
            var info = new FileInfo(entrada);
            try
            {
                if (info.LinkTarget is not null) continue;
                if (info.Attributes.HasFlag(FileAttributes.Directory))
                {
                    foreach (var filho in Directory.EnumerateFileSystemEntries(entrada)) pendentes.Push(filho);
                }
                else if (Regular(entrada, seguir: false) && CredencialPorDescritorTests.Contem(entrada, procurado))
                    achados.Add(entrada[raiz.Length..]);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return new RaizObservada(topo.Length > 0, achados);
    }

    private static bool Regular(string caminho, bool seguir)
    {
        var buffer = new byte[256];
        return statx(-100, caminho, seguir ? 0 : 0x100, 0x7ff, buffer) == 0 && (BitConverter.ToUInt16(buffer, 28) & 0xF000) == 0x8000;
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int statx(int dirfd, string path, int flags, uint mask, byte[] buffer);
}
