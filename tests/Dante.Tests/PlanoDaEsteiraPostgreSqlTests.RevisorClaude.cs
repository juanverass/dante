using Dante.Application.Agentes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Agentes;
using Dante.Domain.Grupos;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #518 (AD-173): o plano da esteira aceita um revisor Claude pela mesma capacidade do host que o cadastro e a sessão conferem.
public sealed partial class PlanoDaEsteiraPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task RevisorClaudeSoSatisfazOGateComARevisaoAutorizadaPeloHost()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        cotas.Definir(AgentKind.Claude, 10);
        cotas.Definir(AgentKind.Codex, 10);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using var autorizado = Provider(banco, new ConfinamentoDeEscrita([], [AgentKind.Claude]));
        await GrupoAsync(autorizado, "eng", "dev=codex-dev");
        await using (var escopo = autorizado.CreateAsyncScope())
        {
            await escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>().CriarAsync(new NovoAgenteDto("claude-rev",
                new ConfiguracaoDoAgenteDto { Driver = AgentKind.Claude, Capacidades = [CapacidadeDoAgente.Revisar], Repositorios = ["@app"] }, 1));
            var grupos = escopo.ServiceProvider.GetRequiredService<ICadastroDeGruposAppService>();
            var criado = await grupos.CriarAsync(new NovoGrupoDto("claude-revisa", new ConfiguracaoDoGrupoDto
            {
                Participantes = [new("dev", "codex-dev", true, "Implementa."), new("rev", "claude-rev", false, "Revisa.")],
                Roteiro = [new(TipoDePassoDoRoteiro.Implementar, "dev"), new(TipoDePassoDoRoteiro.Revisar, "rev"),
                    new(TipoDePassoDoRoteiro.AprovacaoHumana)],
                Repositorios = ["@app"]
            }, 1));
            await grupos.AtivarAsync("claude-revisa", 1, criado.VersaoAtual!.HashDaConfiguracao, 1);
        }

        var plano = await PlanejarAsync(autorizado, new("@app", "claude-revisa"));
        var gate = plano.Gate(GateDaEsteira.RevisorIndependente);
        Assert.Equal((SituacaoDoGateDaEsteira.Satisfeito, "rev"), (gate.Situacao, plano.Revisor));
        Assert.Contains("claude-rev, Claude, revisão confinada somente leitura", gate.Motivo);

        // Só com a escrita autorizada, o mesmo grupo já não resolve.
        await using var soEscrita = Provider(banco, ClaudeAutorizado);
        var recusado = await PlanejarAsync(soEscrita, new("@app", "claude-revisa"));
        Assert.Equal(SituacaoDoPlanoDaEsteira.Bloqueado, recusado.Situacao);
        Assert.NotEqual(SituacaoDoGateDaEsteira.Satisfeito, recusado.Gate(GateDaEsteira.RevisorIndependente).Situacao);
    }
}
