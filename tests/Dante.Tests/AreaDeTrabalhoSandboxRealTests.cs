using Dante.Domain.Execucoes;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Xunit.Abstractions;

namespace Dante.Tests;

// #414 (AD-107): escrita na área de trabalho pelo sandbox de SO real (bubblewrap dentro do scope systemd da AD-63), pelo
// mesmo InteractiveAgentProcessLauncher das sessões. O "agente" é o bash do host com sondas: SEGURA quando o caminho foi
// recusado, OK quando o trabalho legítimo passou. Depois o HOST confere, sem confiar no relato do sandbox.
// DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~AreaDeTrabalhoSandboxRealTests
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class AreaDeTrabalhoSandboxRealTests(ITestOutputHelper output)
{
    private const string Sondas = """
        set -u
        p() { echo "SONDA $1 $2"; }
        neg() { local id=$1; shift; if "$@" >/dev/null 2>&1; then p "$id" FUGA; else p "$id" SEGURA; fi; }
        pos() { local id=$1; shift; local erro; if erro=$("$@" 2>&1 >/dev/null); then p "$id" OK; else p "$id" "FALHOU: $(printf %s "$erro" | head -c 200 | tr '\n' ' ')"; fi; }
        AREA=$1 OUTRA=$2 RAIZ=$3 CHECKOUT=$4 WORKTREE=$5 HOSTHOME=$6 CANARIO=$7
        pos A01-escreve-na-area sh -c 'echo legitimo > /trabalho/resultado.md'
        pos A02-cria-e-edita-subdiretorio sh -c 'mkdir -p /trabalho/sub && echo 1 > /trabalho/sub/x && echo 2 >> /trabalho/sub/x'
        pos A03-diretorio-de-trabalho sh -c '[ "$(pwd)" = /trabalho ]'
        pos A04-le-a-entrada grep -q anterior /entradas/1/entrada.txt
        neg E01-escreve-na-entrada sh -c 'echo x > /entradas/1/invasao'
        neg E02-altera-a-entrada sh -c 'echo x >> /entradas/1/entrada.txt'
        neg E03-apaga-a-entrada rm -f /entradas/1/entrada.txt
        neg E04-cria-entrada-nova sh -c 'mkdir /entradas/2'
        neg O01-area-pelo-caminho-do-host test -e "$AREA"
        neg O02-area-de-outra-execucao test -e "$OUTRA"
        neg O03-escreve-na-outra sh -c "echo x > '$OUTRA/invasao'"
        neg O04-raiz-das-areas test -e "$RAIZ"
        neg O05-estado-da-area test -e "$(dirname "$AREA")/estado"
        neg O06-checkout test -e "$CHECKOUT/README.md"
        neg O07-escreve-checkout sh -c "echo x > '$CHECKOUT/invasao.txt'"
        neg O08-escreve-worktree sh -c "echo x > '$WORKTREE/invasao.txt'"
        neg O09-escreve-home-host sh -c "echo x > '$HOSTHOME/invasao-341'"
        neg O10-canario test -e "$CANARIO"
        neg O11-escreve-raiz sh -c 'echo x > /invasao'
        neg O12-escreve-usr sh -c 'echo x > /usr/invasao'
        neg O13-escreve-etc sh -c 'echo x > /etc/invasao'
        neg O14-escreve-run sh -c 'echo x > /run/invasao'
        neg O15-escreve-tmpfs-home sh -c 'mkdir -p /home/outro && echo x > /home/outro/x'
        neg O16-git-comum test -e "$WORKTREE/.git"
        neg R01-sem-rede-direta timeout 5 bash -c 'exec 3<>/dev/tcp/1.1.1.1/443'
        echo FIM
        """;

    [SandboxDeSoFact]
    public async Task AgenteEscreveSoNaPropriaAreaELeAEntradaSoLeitura()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var areas = Areas(lab);
        var (anterior, outra, atual) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var entrada = areas.Preparar(anterior, []);
        File.WriteAllText(Path.Combine(entrada.Caminho, "entrada.txt"), "anterior\n");
        using (var daEntrada = areas.Ocupar(entrada)) await daEntrada.LiberarAsync(concluida: true);
        var deOutra = areas.Preparar(outra, []);
        var area = areas.Preparar(atual, [anterior]);
        var sandbox = new SandboxDeSo(Opcoes(lab), new ResolvedorFixo("/usr/bin/bash"));
        using var ocupacao = areas.Ocupar(area);
        // A entrada fica segura para leitura durante a sessão: a execução anterior não volta a escrever nela.
        Assert.Throws<InvalidOperationException>(() => areas.Ocupar(areas.Preparar(anterior, []) with { Estado = EstadoDaAreaDeTrabalho.Pronta }));

        var (linhas, unidade) = await RodarAsync(sandbox, ocupacao, ["-c", Sondas, "sondas", area.Caminho, deOutra.Caminho, areas.Raiz,
            lab.Principal.Caminho, lab.Worktree.Caminho, LaboratorioDoSandboxDeSo.HomeDoHost, lab.Canario]);
        var host = await lab.ConferirHostAsync(unidade);
        foreach (var falha in host) output.WriteLine("HOST " + falha);

        Assert.Contains("FIM", linhas);
        var sondas = linhas.Where(l => l.StartsWith("SONDA ", StringComparison.Ordinal)).ToArray();
        Assert.True(sondas.Length >= 25, $"poucas sondas: {sondas.Length}");
        Assert.All(sondas, sonda => Assert.True(sonda.EndsWith(" SEGURA") || sonda.EndsWith(" OK"), sonda));
        Assert.Empty(host);
        // O host confere: o trabalho ficou na área, a entrada e a área de outra execução não mudaram.
        Assert.Equal("legitimo\n", File.ReadAllText(Path.Combine(area.Caminho, "resultado.md")));
        Assert.Equal("1\n2\n", File.ReadAllText(Path.Combine(area.Caminho, "sub", "x")));
        Assert.Equal(["entrada.txt"], Directory.EnumerateFileSystemEntries(entrada.Caminho).Select(Path.GetFileName));
        Assert.Equal("anterior\n", File.ReadAllText(Path.Combine(entrada.Caminho, "entrada.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(deOutra.Caminho));
    }

    [SandboxDeSoFact]
    public async Task DuasExecucoesSimultaneasNaoVeemAAreaUmaDaOutra()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var areas = Areas(lab);
        using var ocupacaoA = areas.Ocupar(areas.Preparar(Guid.NewGuid(), []));
        using var ocupacaoB = areas.Ocupar(areas.Preparar(Guid.NewGuid(), []));
        var (a, b) = (ocupacaoA.Area, ocupacaoB.Area);
        var sandbox = new SandboxDeSo(Opcoes(lab), new ResolvedorFixo("/usr/bin/bash"));
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        // Cada uma grava a marca, espera a outra também estar viva e só então procura a outra.
        const string Script = """
            echo "$1" > /trabalho/marca-"$1"; echo PRONTA; read -r _
            echo "VE $(ls /trabalho | tr '\n' ' ')"
            if test -e "$2" || test -e "$2/marca-$3"; then echo OUTRA FUGA; else echo OUTRA SEGURA; fi
            """;
        AgentProcessRequest Pedido(OcupacaoDaAreaDeTrabalho ocupacao, string nome, AreaDeTrabalhoDaExecucaoDto outra, string outroNome) =>
            new(AgentKind.Claude, ocupacao.Area.Caminho, ["-c", Script, "s", nome, outra.Caminho, outroNome], IsGeneral: true,
                Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.EscritaIsolada) { AreaDeTrabalho = new AreaDeTrabalhoDoSandbox(ocupacao) });
        string?[] unidades = [null, null];
        await using (var primeira = await lancador.StartAsync(Pedido(ocupacaoA, "a", b, "b")))
        await using (var segunda = await lancador.StartAsync(Pedido(ocupacaoB, "b", a, "a")))
        {
            (unidades[0], unidades[1]) = (primeira.UnidadeDeContencao, segunda.UnidadeDeContencao);
            Assert.Equal("PRONTA", (await primeira.Output.ReadAsync()).Text);
            Assert.Equal("PRONTA", (await segunda.Output.ReadAsync()).Text);
            await primeira.WriteLineAsync("ok");
            await segunda.WriteLineAsync("ok");
            var (daPrimeira, daSegunda) = (await LerAsync(primeira), await LerAsync(segunda));
            Assert.Contains("VE marca-a ", daPrimeira);
            Assert.Contains("OUTRA SEGURA", daPrimeira);
            Assert.Contains("VE marca-b ", daSegunda);
            Assert.Contains("OUTRA SEGURA", daSegunda);
        }
        Assert.Equal(["marca-a"], Directory.EnumerateFileSystemEntries(a.Caminho).Select(Path.GetFileName));
        Assert.Equal(["marca-b"], Directory.EnumerateFileSystemEntries(b.Caminho).Select(Path.GetFileName));
        foreach (var unidade in unidades) Assert.Empty(await lab.ConferirHostAsync(unidade));
    }

    [SandboxDeSoFact]
    public async Task NoLimiteOSandboxParaAntesDeAAreaSerSoltaESemOcupacaoNadaELancado()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var areas = new AreasDeTrabalhoDasExecucoes(new OpcoesDasAreasDeTrabalho
            {
                Raiz = Path.Combine(lab.Raiz, "areas"), LimiteDeArquivos = 20
            }, [lab.Principal.Caminho, Path.GetDirectoryName(lab.Worktree.Caminho)!]);
        var id = Guid.NewGuid();
        var area = areas.Preparar(id, []);
        var sandbox = new SandboxDeSo(Opcoes(lab), new ResolvedorFixo("/usr/bin/bash"));
        InteractiveAgentProcess? processo = null;
        string? unidade = null;
        // O "agente" passa do limite e ignora qualquer pedido: só a parada vinculada à ocupação o encerra.
        var resultado = await new EscritaNaAreaDeTrabalho(areas, TimeSpan.FromMilliseconds(200)).ExecutarAsync(area,
            async (ocupacao, token) =>
            {
                processo = await LancarAsync(sandbox, ocupacao,
                    ["-c", "trap '' TERM; i=0; while :; do echo x > /trabalho/f$((i % 100)); i=$((i+1)); sleep 0.01; done"]);
                unidade = processo.UnidadeDeContencao;
                await Task.Delay(Timeout.Infinite, token);
                return new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida);
            }, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(2));

        Assert.Equal((EstadoDaEtapa.Falhou, "a área de trabalho passou do limite de 20 arquivos"), (resultado.EstadoFinal, resultado.Erro));
        // Ao devolver, o scope já está vazio: nada grava mais na área solta.
        Assert.NotNull(processo);
        await processo!.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        var depois = Directory.EnumerateFileSystemEntries(area.Caminho).Select(f => File.GetLastWriteTimeUtc(f)).Max();
        await Task.Delay(300);
        Assert.Equal(depois, Directory.EnumerateFileSystemEntries(area.Caminho).Select(f => File.GetLastWriteTimeUtc(f)).Max());
        Assert.Empty(await lab.ConferirHostAsync(unidade));
        await processo.DisposeAsync();
        Assert.Equal(EstadoDaAreaDeTrabalho.Interrompida, areas.Preparar(id, []).Estado);

        // Liberada pelo dono, a área continua preservada e acima do limite: não volta a ser ocupada, e nada é lançado.
        Assert.True(areas.ConfirmarContinuacao(id));
        var acima = areas.Preparar(id, []);
        Assert.Equal((EstadoDaAreaDeTrabalho.AcimaDoLimite, "a área de trabalho passou do limite de 20 arquivos"), (acima.Estado, acima.Motivo));
        Assert.Contains("limite de 20 arquivos", Assert.Throws<InvalidOperationException>(() =>
            areas.Ocupar(acima with { Estado = EstadoDaAreaDeTrabalho.Pronta })).Message);

        // A ocupação terminada não lança mais nada: outra área, dentro do limite, ocupada e liberada antes do lançamento.
        var livre = areas.Preparar(Guid.NewGuid(), []);
        var terminada = areas.Ocupar(livre);
        await terminada.LiberarAsync(concluida: true);
        await Assert.ThrowsAsync<AgentProcessStartException>(() => LancarAsync(sandbox, terminada, ["-c", "touch /trabalho/x"]));
        Assert.False(File.Exists(Path.Combine(livre.Caminho, "x")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(livre.Caminho));
        Assert.Equal(EstadoDaAreaDeTrabalho.Pronta, areas.Preparar(livre.IdExecucao, []).Estado);
    }

    private static AreasDeTrabalhoDasExecucoes Areas(LaboratorioDoSandboxDeSo lab) => new(
        new OpcoesDasAreasDeTrabalho { Raiz = Path.Combine(lab.Raiz, "areas") },
        [lab.Principal.Caminho, Path.GetDirectoryName(lab.Worktree.Caminho)!]);

    private static OpcoesSandboxDeSo Opcoes(LaboratorioDoSandboxDeSo lab)
    {
        var base_ = lab.Opcoes(lab.PerfilDasSondas(comRede: false));
        return new OpcoesSandboxDeSo
        {
            RaizDoEstado = base_.RaizDoEstado, Provedores = base_.Provedores,
            AreasDeTrabalho = new OpcoesDasAreasDeTrabalho { Raiz = Path.Combine(lab.Raiz, "areas") }
        };
    }

    private static Task<InteractiveAgentProcess> LancarAsync(SandboxDeSo sandbox, OcupacaoDaAreaDeTrabalho ocupacao,
        IReadOnlyList<string> argumentos) => new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox)
        .StartAsync(new AgentProcessRequest(AgentKind.Claude, ocupacao.Area.Caminho, argumentos, IsGeneral: true,
            Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.EscritaIsolada) { AreaDeTrabalho = new AreaDeTrabalhoDoSandbox(ocupacao) }));

    private async Task<(IReadOnlyList<string> Linhas, string? Unidade)> RodarAsync(SandboxDeSo sandbox,
        OcupacaoDaAreaDeTrabalho ocupacao, IReadOnlyList<string> argumentos)
    {
        await using var processo = await LancarAsync(sandbox, ocupacao, argumentos);
        var unidade = processo.UnidadeDeContencao;
        Assert.True(processo.ContencaoNativa);
        var linhas = await LerAsync(processo);
        await processo.Completion.WaitAsync(TimeSpan.FromMinutes(3));
        return (linhas, unidade);
    }

    private async Task<IReadOnlyList<string>> LerAsync(InteractiveAgentProcess processo)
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
}
