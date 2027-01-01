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

    // Preferido saturado: o gate passa com a reserva. Leitura indeterminada do preferido não passa, e os dois saturados bloqueiam.
    [PostgreSqlTheory]
    [InlineData(10, 10, SituacaoDoGateDaEsteira.Satisfeito, "rev")]
    [InlineData(99, 10, SituacaoDoGateDaEsteira.Satisfeito, "reserva")]
    [InlineData(null, 10, SituacaoDoGateDaEsteira.Indeterminado, null)]
    [InlineData(99, 99, SituacaoDoGateDaEsteira.Bloqueado, null)]
    public async Task RevisorReservaSatisfazOGateSoNaFaltaDeCotaDoPreferido(int? codex, int claude, SituacaoDoGateDaEsteira esperado,
        string? revisor)
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        cotas.Definir(AgentKind.Claude, claude);
        if (codex is { } valor) cotas.Definir(AgentKind.Codex, valor); else cotas.Falhar(AgentKind.Codex);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using var provider = Provider(banco, new ConfinamentoDeEscrita([AgentKind.Claude], [AgentKind.Claude]));
        await GrupoAsync(provider, "eng", "dev=claude-dev");
        await using (var escopo = provider.CreateAsyncScope())
        {
            await escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>().CriarAsync(new NovoAgenteDto("claude-rev",
                new ConfiguracaoDoAgenteDto { Driver = AgentKind.Claude, Capacidades = [CapacidadeDoAgente.Revisar], Repositorios = ["@app"] }, 1));
            var grupos = escopo.ServiceProvider.GetRequiredService<ICadastroDeGruposAppService>();
            ConfiguracaoDoGrupoDto Configuracao(string reserva) => new()
            {
                Participantes = [new("dev", "claude-dev", true, "Implementa."), new("rev", "codex-rev", false, "Revisa."),
                    new("reserva", reserva, false, "Revisa na falta do Codex.")],
                Roteiro = [new(TipoDePassoDoRoteiro.Implementar, "dev"), new(TipoDePassoDoRoteiro.Revisar, "rev"),
                    new(TipoDePassoDoRoteiro.AprovacaoHumana)],
                Repositorios = ["@app"],
                Continuidade = new PoliticaDeContinuidade(["dev"], Revisores: ["rev", "reserva"])
            };
            // A reserva não pode ser o agente que implementa.
            await Assert.ThrowsAnyAsync<Exception>(() => grupos.CriarAsync(new NovoGrupoDto("invalido", Configuracao("claude-dev"), 1)));
            var criado = await grupos.CriarAsync(new NovoGrupoDto("com-reserva", Configuracao("claude-rev"), 1));
            await grupos.AtivarAsync("com-reserva", 1, criado.VersaoAtual!.HashDaConfiguracao, 1);
        }

        var plano = await PlanejarAsync(provider, new("@app", "com-reserva"));
        var gate = plano.Gate(GateDaEsteira.RevisorIndependente);
        Assert.Equal((esperado, revisor), (gate.Situacao, plano.Revisor));
        if (revisor == "reserva") Assert.Contains("revisor reserva reserva (claude-rev, Claude", gate.Motivo);
    }
}
