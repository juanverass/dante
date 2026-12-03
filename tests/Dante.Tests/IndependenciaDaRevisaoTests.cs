using Dante.Application.Agentes;
using Dante.Application.Grupos;
using Dante.Domain.Agentes;
using Dante.Domain.Grupos;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #374: o mesmo agente não revisa o que escreve. A identidade é o IdAgente, não o nome do papel nem a escrita do papel
// no grupo: um agente em "dev" (escreve) e em "rev" (só lê) é o mesmo implementador e revisor. A regra é do domínio
// (ConfiguracaoDoGrupo.ConflitoDeIndependencia) e a Application a aplica ao criar, editar, ativar e resolver para
// execução. O construtor continua aceitando a configuração, porque também reconstrói versões gravadas antes da regra:
// elas seguem íntegras e com o mesmo hash, só deixam de ser ativadas ou executadas. Nada gravado é alterado.
public sealed class IndependenciaDaRevisaoTests : IDisposable
{
    private static readonly Guid Ambos = Guid.NewGuid();
    private static readonly Guid Dev = Guid.NewGuid();
    private static readonly Guid Rev = Guid.NewGuid();
    private static readonly Guid Alt = Guid.NewGuid();

    private readonly CadastroDeGruposEmMemoria portas = new(new CadastroDeAgentesEmMemoria());
    private readonly ServiceProvider provider;
    private readonly ICadastroDeGruposAppService cadastro;
    private readonly ICadastroDeAgentesAppService agentes;

    public IndependenciaDaRevisaoTests()
    {
        provider = portas.Provider();
        cadastro = provider.GetRequiredService<ICadastroDeGruposAppService>();
        agentes = provider.GetRequiredService<ICadastroDeAgentesAppService>();
    }

    public void Dispose() => provider.Dispose();

    // ---- domínio ----

    [Fact]
    public void MesmoAgenteEmPapeisDeEscritaERevisaoEConflitoQualquerQueSejaONomeDoPapel()
    {
        foreach (var (escreve, revisa) in new[] { ("dev", "rev"), ("revisor-b", "autor-a"), ("x9", "aa") })
        {
            var configuracao = Roteiro([new(Ambos, escreve, null, true), new(Ambos, revisa, null, false)], escreve, revisa);
            Assert.Equal((revisa, escreve), configuracao.ConflitoDeIndependencia());
        }
    }

    [Fact]
    public void AgentesDistintosNaoTemConflito()
    {
        Assert.Null(Roteiro([new(Dev, "dev", null, true), new(Rev, "rev", null, false)], "dev", "rev").ConflitoDeIndependencia());
        // Sem correção no roteiro, a regra é a mesma.
        Assert.Null(Roteiro([new(Dev, "dev", null, true), new(Rev, "rev", null, false)], "dev", "rev", corrigir: false)
            .ConflitoDeIndependencia());
        Assert.Equal(("rev", "dev"), Roteiro([new(Ambos, "dev", null, true), new(Ambos, "rev", null, false)], "dev", "rev",
            corrigir: false).ConflitoDeIndependencia());
    }

    [Fact]
    public void ImplementadorDaContinuidadeTambemConta()
    {
        var participantes = new ParticipanteDoGrupo[]
        {
            new(Dev, "dev", null, true), new(Alt, "alt", null, true), new(Alt, "rev", null, false)
        };
        var configuracao = new ConfiguracaoDoGrupo(ModoDeCoordenacao.Roteiro, participantes, Passos("dev", "rev", true),
            new PoliticaDoGrupo(2), continuidade: new PoliticaDeContinuidade(["dev", "alt"]));

        Assert.Equal(("rev", "alt"), configuracao.ConflitoDeIndependencia());
    }

    [Fact]
    public void ModoCoordenadorNaoTemRevisaoNemConflito()
    {
        var configuracao = new ConfiguracaoDoGrupo(ModoDeCoordenacao.Coordenador,
            [new(Ambos, "coord", null, false), new(Ambos, "pesquisa", null, false)], [], new PoliticaDoGrupo(0), "coord");

        Assert.Null(configuracao.ConflitoDeIndependencia());
    }

    [Fact]
    public void ConstrutorNaoRecusaParaQueVersoesGravadasContinuemIntegras()
    {
        var conflito = Roteiro([new(Ambos, "dev", null, true), new(Ambos, "rev", null, false)], "dev", "rev");
        var igual = Roteiro([new(Ambos, "rev", null, false), new(Ambos, "dev", null, true)], "dev", "rev");
        var grupo = new GrupoDeAgentes("legado", null, 1, DateTimeOffset.UnixEpoch);
        var versao = grupo.NovaVersao(conflito, 1, DateTimeOffset.UnixEpoch);

        Assert.Equal(conflito.Hash(), igual.Hash());
        Assert.True(versao.Integra);
        Assert.Equal(("rev", "dev"), versao.Configuracao!.ConflitoDeIndependencia());
    }

    // ---- Application: criar, editar, ativar e resolver ----

    [Fact]
    public async Task CriarComOMesmoAgenteNosDoisPapeisERecusadoSemGravarNada()
    {
        await AgentesAsync();

        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cadastro.CriarAsync(new NovoGrupoDto("eng", CadastroDeGruposAppServiceTests.Configuracao("codex-ambos", "codex-ambos"), 1)));

        Assert.Equal("O agente codex-ambos revisa (papel rev) e também escreve (papel dev): implementador e revisor precisam " +
                     "ser agentes distintos.", recusa.Message);
        Assert.Empty(portas.Versoes);
        Assert.Empty(await cadastro.ListarAsync());
        // Com agentes distintos o mesmo grupo é aceito, com as regras de sempre.
        Assert.Equal(1, (await cadastro.CriarAsync(new NovoGrupoDto("eng", CadastroDeGruposAppServiceTests.Configuracao(), 1)))
            .NumeroDaVersaoAtual);
    }

    [Fact]
    public async Task EditarParaOMesmoAgenteERecusadoEAVersaoAtualFica()
    {
        await AgentesAsync();
        await cadastro.CriarAsync(new NovoGrupoDto("eng", CadastroDeGruposAppServiceTests.Configuracao(), 1));

        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => cadastro.EditarAsync("eng",
            new AlteracaoDoGrupoDto { Participantes = CadastroDeGruposAppServiceTests.Configuracao("codex-ambos", "codex-ambos").Participantes }, 1));

        Assert.Contains("precisam ser agentes distintos", recusa.Message);
        Assert.Equal(1, (await cadastro.ObterAsync("eng"))!.NumeroDaVersaoAtual);
        Assert.Single(portas.Versoes);
    }

    [Fact]
    public async Task ContinuidadeComORevisorComoImplementadorAlternativoERecusada()
    {
        await AgentesAsync();
        var configuracao = CadastroDeGruposAppServiceTests.Configuracao("codex-dev", "codex-ambos") with
        {
            Participantes = [.. CadastroDeGruposAppServiceTests.Configuracao("codex-dev", "codex-ambos").Participantes,
                new("alt", "codex-ambos", true)],
            Continuidade = new PoliticaDeContinuidade(["dev", "alt"])
        };

        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => cadastro.CriarAsync(new NovoGrupoDto("eng", configuracao, 1)));

        Assert.Contains("revisa (papel rev) e também escreve (papel alt)", recusa.Message);
    }

    // Uma versão gravada antes da regra (aqui posta direto nas portas, como estaria no banco) continua íntegra e
    // legível, mas não é ativada; já ativa, não é resolvida para execução. Nenhum dado é alterado.
    [Fact]
    public async Task VersaoLegadaComOMesmoAgenteNaoEAtivadaNemResolvidaENadaMuda()
    {
        await AgentesAsync();
        var (grupo, versao) = await LegadoAsync(ativar: false);

        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cadastro.AtivarAsync("legado", 1, versao.HashDaConfiguracao, 1));
        Assert.Contains("precisam ser agentes distintos", recusa.Message);
        Assert.Empty(portas.Ativacoes);
        Assert.Null(grupo.IdVersaoAtiva);
        var lido = (await cadastro.ObterAsync("legado"))!;
        Assert.True(lido.VersaoAtual!.Integra);
        Assert.Equal(versao.HashDaConfiguracao, lido.VersaoAtual.HashDaConfiguracao);
    }

    [Fact]
    public async Task GrupoLegadoJaAtivoNaoEResolvidoParaExecucao()
    {
        await AgentesAsync();
        await LegadoAsync(ativar: true);

        var resolucao = await cadastro.ResolverParaExecucaoAsync("legado");

        Assert.False(resolucao.Resolvido);
        Assert.Equal(FalhaNaResolucaoDeGrupo.ParticipanteInvalido, resolucao.Falha);
        Assert.Contains("precisam ser agentes distintos", resolucao.Erro);
        Assert.Single(portas.Ativacoes);
        Assert.Equal(1, (await cadastro.ObterAsync("legado"))!.NumeroDaVersaoAtiva);
    }

    // As outras recusas continuam com as mesmas mensagens e a mesma precedência: revisor com escrita (domínio),
    // capacidade e confinamento (Application) aparecem antes da independência.
    [Fact]
    public async Task RegrasDeCapacidadeConfinamentoERevisaoSomenteLeituraNaoMudam()
    {
        await AgentesAsync();
        await agentes.CriarAsync(new NovoAgenteDto("claude-dev", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Claude, Modelo = "opus", PodeEscrever = true, PerfilPadrao = AgentPermissionProfile.Auto,
            PerfilMaximo = AgentPermissionProfile.Auto, Capacidades = [CapacidadeDoAgente.Implementar, CapacidadeDoAgente.Revisar],
            Repositorios = ["@dante"]
        }, 1));

        var revisorEscreve = CadastroDeGruposAppServiceTests.Configuracao("codex-ambos", "codex-ambos") with
        {
            Participantes = [new("dev", "codex-ambos", true), new("rev", "codex-ambos", true)]
        };
        Assert.Contains("revisa e não pode ter escrita", (await Assert.ThrowsAsync<ArgumentException>(() =>
            cadastro.CriarAsync(new NovoGrupoDto("grupo-a", revisorEscreve, 1)))).Message);
        Assert.Contains("não declara a capacidade revisar", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cadastro.CriarAsync(new NovoGrupoDto("grupo-b", CadastroDeGruposAppServiceTests.Configuracao("codex-dev", "codex-dev"), 1)))).Message);
        Assert.Contains("Escrita via Claude", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cadastro.CriarAsync(new NovoGrupoDto("grupo-c", CadastroDeGruposAppServiceTests.Configuracao("claude-dev", "claude-dev"), 1)))).Message);
        Assert.Contains("revisa: a revisão de um roteiro", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cadastro.CriarAsync(new NovoGrupoDto("grupo-d", CadastroDeGruposAppServiceTests.Configuracao("codex-dev", "claude-dev"), 1)))).Message);
        Assert.Empty(portas.Versoes);
    }

    // ---- apoio ----

    private async Task AgentesAsync()
    {
        await CadastroDeGruposAppServiceTests.CriarAgentesAsync(agentes);
        await agentes.CriarAsync(new NovoAgenteDto("codex-ambos", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Codex, PodeEscrever = true, PerfilPadrao = AgentPermissionProfile.Auto,
            PerfilMaximo = AgentPermissionProfile.Auto, Capacidades = [CapacidadeDoAgente.Implementar, CapacidadeDoAgente.Revisar],
            Repositorios = ["@dante"]
        }, 1));
    }

    private async Task<(GrupoDeAgentes Grupo, VersaoDoGrupo Versao)> LegadoAsync(bool ativar)
    {
        var ambos = (await agentes.ObterAsync("codex-ambos"))!.Id;
        var grupo = new GrupoDeAgentes("legado", null, 1, DateTimeOffset.UtcNow);
        var versao = grupo.NovaVersao(Roteiro([new(ambos, "dev", null, true), new(ambos, "rev", null, false)], "dev", "rev"), 1,
            DateTimeOffset.UtcNow);
        await portas.AdicionarAsync(grupo);
        await portas.AdicionarAsync(versao);
        if (ativar) await portas.AdicionarAsync(grupo.Ativar(versao, versao.HashDaConfiguracao, 1, DateTimeOffset.UtcNow));
        await portas.SalvarAlteracoesAsync();
        return (grupo, versao);
    }

    private static ConfiguracaoDoGrupo Roteiro(ParticipanteDoGrupo[] participantes, string escreve, string revisa,
        bool corrigir = true) =>
        new(ModoDeCoordenacao.Roteiro, participantes, Passos(escreve, revisa, corrigir), new PoliticaDoGrupo(corrigir ? 2 : 0));

    private static PassoDoRoteiro[] Passos(string escreve, string revisa, bool corrigir) => corrigir
        ? [new(TipoDePassoDoRoteiro.Implementar, escreve), new(TipoDePassoDoRoteiro.Revisar, revisa),
            new(TipoDePassoDoRoteiro.Corrigir, escreve), new(TipoDePassoDoRoteiro.AprovacaoHumana)]
        : [new(TipoDePassoDoRoteiro.Implementar, escreve), new(TipoDePassoDoRoteiro.Revisar, revisa),
            new(TipoDePassoDoRoteiro.AprovacaoHumana)];
}
