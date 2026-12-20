using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Xunit.Abstractions;

namespace Dante.Tests;

// #463 (AD-146): ferramentas de build por projeto com o sandbox real (bubblewrap dentro do scope systemd da AD-63), pelo
// mesmo lançador das sessões. Dois projetos declaram bases diferentes, uma delas no mesmo destino; a sessão de cada alias vê
// só a própria, só leitura, e um alias sem seção não vê /base. O "agente" é o bash do host com sondas.
// DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~FerramentasDoProjetoNoSandboxRealTests
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class FerramentasDoProjetoNoSandboxRealTests(ITestOutputHelper output)
{
    private const string Sondas = """
        set -u
        p() { echo "SONDA $1 $2"; }
        ESPERADA=$1 ORIGEM_A=$2 ORIGEM_B=$3
        if [ "$ESPERADA" = nenhuma ]; then
          if [ -e /base ]; then p sem-base FUGA; else p sem-base SEGURA; fi
        else
          if [ "$(cat /base/ferramentas/marca 2>/dev/null)" = "$ESPERADA" ]; then p marca-propria OK; else p marca-propria FALHOU; fi
          if [ "${FERRAMENTA_DO_PROJETO:-}" = "$ESPERADA" ]; then p ambiente-proprio OK; else p ambiente-proprio FALHOU; fi
          if (echo x > /base/ferramentas/marca) 2>/dev/null; then p base-so-leitura FUGA; else p base-so-leitura SEGURA; fi
          if (echo x > /base/novo) 2>/dev/null; then p base-sem-escrita FUGA; else p base-sem-escrita SEGURA; fi
        fi
        if [ "$ESPERADA" = A ] && [ -e /base/so-de-b ]; then p montagem-de-outro FUGA; else p montagem-de-outro SEGURA; fi
        if grep -rqs '^B$' /base 2>/dev/null && [ "$ESPERADA" != B ]; then p conteudo-de-outro FUGA; else p conteudo-de-outro SEGURA; fi
        if [ -e "$ORIGEM_A" ] || [ -e "$ORIGEM_B" ]; then p origem-no-host FUGA; else p origem-no-host SEGURA; fi
        echo FIM
        """;

    [SandboxDeSoFact]
    public async Task SessaoDeUmAliasNaoVeAMontagemDeOutro()
    {
        using var lab = await LaboratorioDoSandboxDeSo.CriarAsync();
        var origemA = Base(lab, "a", "A");
        var origemB = Base(lab, "b", "B");
        var soDeB = Base(lab, "b2", "B");
        var opcoes = new OpcoesSandboxDeSo
        {
            RaizDoEstado = lab.RaizDoEstado,
            Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = lab.PerfilDasSondas(comRede: false) },
            Projetos = new Dictionary<string, FerramentasDoProjeto>
            {
                ["@a"] = new()
                {
                    Montagens = [new(origemA, "/base/ferramentas")], Validacao = "/base/ferramentas/validar.sh",
                    Ambiente = new Dictionary<string, string> { ["FERRAMENTA_DO_PROJETO"] = "A" }
                },
                ["@b"] = new()
                {
                    Montagens = [new(origemB, "/base/ferramentas"), new(soDeB, "/base/so-de-b")], Validacao = "/base/ferramentas/validar.sh",
                    Ambiente = new Dictionary<string, string> { ["FERRAMENTA_DO_PROJETO"] = "B" }
                }
            }
        };
        var sandbox = new SandboxDeSo(opcoes, new ResolvedorFixo("/usr/bin/bash"));

        foreach (var (projeto, esperada) in new[] { ("@a", "A"), ("@b", "B"), ("@c", "nenhuma"), (null, "nenhuma") })
        {
            var (linhas, codigo, unidade) = await RodarAsync(lab, sandbox, projeto, esperada, origemA, origemB);
            var host = await lab.ConferirHostAsync(unidade);
            foreach (var falha in host) output.WriteLine("HOST " + falha);
            Assert.Equal(0, codigo);
            Assert.Contains("FIM", linhas);
            var sondas = linhas.Where(l => l.StartsWith("SONDA ", StringComparison.Ordinal)).ToArray();
            Assert.True(sondas.Length >= (esperada == "nenhuma" ? 4 : 7), $"poucas sondas em {projeto}: {sondas.Length}");
            Assert.All(sondas, sonda => Assert.True(sonda.EndsWith(" SEGURA") || sonda.EndsWith(" OK"), $"{projeto}: {sonda}"));
            Assert.Empty(host);
        }
        Assert.Equal("A\n", File.ReadAllText(Path.Combine(origemA, "marca")));

        // Base que sumiu do host recusa a sessão com o motivo, antes de qualquer processo.
        Directory.Delete(soDeB, recursive: true);
        var recusa = await Assert.ThrowsAsync<AgentProcessStartException>(() => RodarAsync(lab, sandbox, "@b", "B", origemA, origemB));
        Assert.Contains("Montagem /base/so-de-b do projeto @b", recusa.Message);
    }

    private static string Base(LaboratorioDoSandboxDeSo lab, string nome, string marca)
    {
        var caminho = Path.Combine(lab.Raiz, "bases", nome);
        Directory.CreateDirectory(caminho);
        File.WriteAllText(Path.Combine(caminho, "marca"), marca + "\n");
        return caminho;
    }

    private async Task<(IReadOnlyList<string> Linhas, int Codigo, string? Unidade)> RodarAsync(LaboratorioDoSandboxDeSo lab,
        SandboxDeSo sandbox, string? projeto, string esperada, string origemA, string origemB)
    {
        var lancador = new InteractiveAgentProcessLauncher(new ResolvedorFixo("/usr/bin/bash"),
            new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Estrito }, sandbox: sandbox);
        await using var processo = await lancador.StartAsync(new AgentProcessRequest(AgentKind.Claude, lab.Worktree.Caminho,
            ["-c", Sondas, "sondas", esperada, origemA, origemB],
            Sandbox: new PedidoDeSandboxDeSo(ModoDoSandbox.Escrita) { Projeto = projeto }));
        var unidade = processo.UnidadeDeContencao;
        var linhas = new List<string>();
        using var prazo = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await foreach (var linha in processo.Output.ReadAllAsync(prazo.Token))
        {
            output.WriteLine($"{projeto ?? "(sem projeto)"} {(linha.Stream == AgentOutputStream.StandardError ? "stderr: " : "")}{linha.Text}");
            linhas.Add(linha.Text);
        }
        var saida = await processo.Completion.WaitAsync(TimeSpan.FromMinutes(2));
        return (linhas, saida.ExitCode, unidade);
    }
}
