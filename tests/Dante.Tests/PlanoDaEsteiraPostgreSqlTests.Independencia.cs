using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Agentes;
using Dante.Domain.Grupos;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #374: independência da revisão com PostgreSQL 17 descartável e o plano Sombra. O cadastro recusa o mesmo agente como
// implementador e revisor (nada gravado), e um grupo gravado antes da regra e já ativo (posto direto nos repositórios,
// como estaria no banco) não é resolvido para execução: o plano bloqueia os gates (c) e (d) com o motivo, sem alterar
// nenhuma linha e sem processo de agente. Com agentes distintos, (c) e (d) seguem satisfeitos.
public sealed partial class PlanoDaEsteiraPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task MesmoAgenteComoImplementadorERevisorNaoECadastradoEOPlanoSegueComAgentesDistintos()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using var provider = Provider(banco);
        await GrupoAsync(provider, "eng", "dev=codex-dev");
        await AmbosAsync(provider);
        var retrato = await RetratoAsync(banco);

        await using (var escopo = provider.CreateAsyncScope())
        {
            var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => escopo.ServiceProvider
                .GetRequiredService<ICadastroDeGruposAppService>().CriarAsync(new NovoGrupoDto("mesmo", Roteiro("codex-ambos", "codex-ambos"), 1)));
            Assert.Contains("implementador e revisor precisam ser agentes distintos", recusa.Message);
        }
        Assert.Equal(retrato, await RetratoAsync(banco));

        var plano = await PlanejarAsync(provider, new("@app", "eng", 7));
        Assert.Equal(SituacaoDoGateDaEsteira.Satisfeito, plano.Gate(GateDaEsteira.AgenteEscritor).Situacao);
        Assert.Equal(SituacaoDoGateDaEsteira.Satisfeito, plano.Gate(GateDaEsteira.RevisorIndependente).Situacao);
        Assert.Equal(0, lancador.Chamadas);
    }

    [PostgreSqlFact]
    public async Task GrupoLegadoAtivoComOMesmoAgenteBloqueiaCeDNoPlanoSemAlterarDados()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using var provider = Provider(banco);
        await GrupoAsync(provider, "outro", "dev=codex-dev");
        var ambos = await AmbosAsync(provider);
        await using (var escopo = provider.CreateAsyncScope())
        {
            var servicos = escopo.ServiceProvider;
            var grupo = new GrupoDeAgentes("eng", null, 1, DateTimeOffset.UtcNow);
            var versao = grupo.NovaVersao(new ConfiguracaoDoGrupo(ModoDeCoordenacao.Roteiro,
                [new ParticipanteDoGrupo(ambos, "dev", null, true), new ParticipanteDoGrupo(ambos, "rev", null, false)],
                [new(TipoDePassoDoRoteiro.Implementar, "dev"), new(TipoDePassoDoRoteiro.Revisar, "rev"),
                    new(TipoDePassoDoRoteiro.Corrigir, "dev"), new(TipoDePassoDoRoteiro.AprovacaoHumana)],
                new PoliticaDoGrupo(1, 1, ["@app"])), 1, DateTimeOffset.UtcNow);
            await servicos.GetRequiredService<IGrupoDeAgentesRepository>().AdicionarAsync(grupo);
            await servicos.GetRequiredService<IVersaoDoGrupoRepository>().AdicionarAsync(versao);
            await servicos.GetRequiredService<IAtivacaoDeVersaoDoGrupoRepository>()
                .AdicionarAsync(grupo.Ativar(versao, versao.HashDaConfiguracao, 1, DateTimeOffset.UtcNow));
            await servicos.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        }
        var retrato = await RetratoAsync(banco);

        var plano = await PlanejarAsync(provider, new("@app", "eng", 7));

        foreach (var gate in new[] { GateDaEsteira.AgenteEscritor, GateDaEsteira.RevisorIndependente })
        {
            Assert.Equal(SituacaoDoGateDaEsteira.Bloqueado, plano.Gate(gate).Situacao);
            Assert.Contains("O agente codex-ambos revisa (papel rev) e também escreve (papel dev)", plano.Gate(gate).Motivo);
        }
        Assert.Equal(SituacaoDoPlanoDaEsteira.Bloqueado, plano.Situacao);
        await using (var escopo = provider.CreateAsyncScope())
        {
            var lido = (await escopo.ServiceProvider.GetRequiredService<ICadastroDeGruposAppService>().ObterAsync("eng"))!;
            Assert.Equal((1, (int?)1, true), (lido.NumeroDaVersaoAtual, lido.NumeroDaVersaoAtiva, lido.VersaoAtiva!.Integra));
        }
        Assert.Equal(retrato, await RetratoAsync(banco));
        Assert.Equal(0, lancador.Chamadas);
    }

    private static async Task<Guid> AmbosAsync(IServiceProvider provider)
    {
        await using var escopo = provider.CreateAsyncScope();
        var agentes = escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>();
        return (await agentes.CriarAsync(new NovoAgenteDto("codex-ambos", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Codex, PodeEscrever = true, PerfilPadrao = AgentPermissionProfile.Auto,
            PerfilMaximo = AgentPermissionProfile.Auto, Capacidades = [CapacidadeDoAgente.Implementar, CapacidadeDoAgente.Revisar],
            Repositorios = ["@app"]
        }, 1))).Id;
    }

    private static ConfiguracaoDoGrupoDto Roteiro(string implementador, string revisor) => new()
    {
        Participantes = [new("dev", implementador, true), new("rev", revisor, false)],
        Roteiro =
        [
            new(TipoDePassoDoRoteiro.Implementar, "dev"), new(TipoDePassoDoRoteiro.Revisar, "rev"),
            new(TipoDePassoDoRoteiro.Corrigir, "dev"), new(TipoDePassoDoRoteiro.AprovacaoHumana)
        ],
        RodadasDeRevisaoMaximas = 1,
        Repositorios = ["@app"]
    };
}
