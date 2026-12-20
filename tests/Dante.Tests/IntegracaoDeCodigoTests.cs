using Dante.Application;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #346: gramática de dependências, gates de label, contratos da porta de código, política da esteira e isolamento da
// credencial da GitHub App em relação aos agentes. Sem rede.
public sealed class IntegracaoDeCodigoTests : IDisposable
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly string diretorio = Directory.CreateTempSubdirectory("dante-codigo-unit-").FullName;

    public void Dispose() => Directory.Delete(diretorio, recursive: true);

    // ---- dependências ----

    [Theory]
    [InlineData("## Dependências\n\nNenhuma.", SituacaoDasDependencias.Nenhuma, "")]
    [InlineData("### Dependências\n\nNenhuma", SituacaoDasDependencias.Nenhuma, "")]
    [InlineData("## Dependencias\r\n\r\n- nenhuma.\r\n", SituacaoDasDependencias.Nenhuma, "")]
    [InlineData("## Dependências\n#334 #335 #336.", SituacaoDasDependencias.Declaradas, "334,335,336")]
    [InlineData("## Dependências\n\nDepende de:\n- #301 — cadastro (concluída).\n- #311 — gateway.", SituacaoDasDependencias.Declaradas, "301,311")]
    [InlineData("## Dependências\n\n- Pode avançar em paralelo com #311.", SituacaoDasDependencias.Declaradas, "311")]
    [InlineData("## Dependências\n\n- https://github.com/dono/app/issues/12\n- https://github.com/DONO/APP/pull/13", SituacaoDasDependencias.Declaradas, "12,13")]
    [InlineData("## Dependências\n\n- #7\n- #7", SituacaoDasDependencias.Declaradas, "7")]
    [InlineData("## Dependências\n\n- #7\n\n## Escopo\n\n- #99 não é dependência", SituacaoDasDependencias.Declaradas, "7")]
    [InlineData("Relacionado à #40, sem seção.", SituacaoDasDependencias.NaoDeclaradas, "")]
    [InlineData("## Próximas dependências\n\n- #12", SituacaoDasDependencias.NaoDeclaradas, "")]
    [InlineData("## Dependências\n\n## Escopo", SituacaoDasDependencias.NaoDeclaradas, "")]
    [InlineData("", SituacaoDasDependencias.NaoDeclaradas, "")]
    [InlineData("## Dependências\n\nNenhuma para a análise. A implementação depende das decisões D1–D9.", SituacaoDasDependencias.Ambiguas, "")]
    [InlineData("## Dependências\n\n_No response_", SituacaoDasDependencias.Ambiguas, "")]
    [InlineData("## Dependências\n\nNenhuma.\n\n## Dependências\n\n- #3", SituacaoDasDependencias.Ambiguas, "")]
    [InlineData("## Dependências\n\n- #0", SituacaoDasDependencias.Ambiguas, "")]
    [InlineData("## Dependências\n\n- #99999999999", SituacaoDasDependencias.Ambiguas, "")]
    [InlineData("## Dependências\n\n- &#35;12 é só texto", SituacaoDasDependencias.Ambiguas, "")]
    [InlineData("## Dependências\n\n- outro/repo#3", SituacaoDasDependencias.Externas, "")]
    [InlineData("## Dependências\n\n- #2\n- https://github.com/outro/repo/issues/3", SituacaoDasDependencias.Externas, "")]
    [InlineData("## Dependências\n\n- #5", SituacaoDasDependencias.AutoDependencia, "")]
    public void DependenciasSaoExtraidasPorGramaticaFechada(string corpo, SituacaoDasDependencias situacao, string numeros)
    {
        var declaracao = DependenciasDaIssue.Extrair(corpo, "dono/app", 5);

        Assert.Equal(situacao, declaracao.Situacao);
        Assert.Equal(numeros.Length == 0 ? [] : numeros.Split(',').Select(int.Parse).ToArray(), declaracao.Numeros);
    }

    [Fact]
    public void DependenciasDemaisOuCorpoNuloNaoDeixamSeguir()
    {
        var muitas = "## Dependências\n\n" + string.Join('\n', Enumerable.Range(100, DependenciasDaIssue.MaximoDeDependencias + 1).Select(n => $"- #{n}"));
        Assert.Equal(SituacaoDasDependencias.Demais, DependenciasDaIssue.Extrair(muitas, "dono/app", 1).Situacao);
        Assert.Equal(SituacaoDasDependencias.NaoDeclaradas, DependenciasDaIssue.Extrair(null, "dono/app", 1).Situacao);

        // Corpo no limite do provedor, sem estrutura útil: termina rápido e sem dependência inventada.
        var enorme = "## Dependências\n" + string.Concat(Enumerable.Repeat("#a/", IssueDeCodigoDto.TamanhoMaximoDoCorpo / 3));
        Assert.Equal(SituacaoDasDependencias.Ambiguas, DependenciasDaIssue.Extrair(enorme, "dono/app", 1).Situacao);
    }

    // ---- gates de label ----

    [Theory]
    [InlineData("status:ready,esteira:autorizada", null)]
    [InlineData("status:ready,esteira:autorizada,bug", null)]
    [InlineData("status:ready", MotivoDaExclusaoDaCandidata.LabelExigidaAusente)]
    [InlineData("esteira:autorizada", MotivoDaExclusaoDaCandidata.LabelExigidaAusente)]
    [InlineData("status:backlog,esteira:autorizada", MotivoDaExclusaoDaCandidata.LabelExigidaAusente)]
    [InlineData("status:ready,status:blocked,esteira:autorizada", MotivoDaExclusaoDaCandidata.StatusAmbiguo)]
    [InlineData("status:ready,esteira:autorizada,type:epic", MotivoDaExclusaoDaCandidata.LabelBloqueante)]
    [InlineData("status:ready,esteira:autorizada,nao-automatizar", MotivoDaExclusaoDaCandidata.LabelBloqueante)]
    [InlineData("status:ready,esteira:autorizada", MotivoDaExclusaoDaCandidata.LabelExigidaAusente, "area:backend")]
    public void LabelsPassamPelosGatesDaPolitica(string labels, MotivoDaExclusaoDaCandidata? motivo, string? extraExigida = null)
    {
        var politica = Politica(exigidas: extraExigida is null ? null : ["status:ready", "esteira:autorizada", extraExigida],
            bloqueantes: ["type:epic", "nao-automatizar"]);

        Assert.Equal(motivo, ElegibilidadeDaIssue.Labels(labels.Split(','), politica));
    }

    private static readonly UsuarioDeCodigoDto Juan = new(1001, "juan", humano: true);
    private const long AppConector = 1144995;

    private static EventoDeLabelDto Direto(long id, string label, UsuarioDeCodigoDto? ator, bool adicionada = true) =>
        new(id, label, adicionada, ator, DateTimeOffset.UnixEpoch.AddMinutes(id), ProvenienciaDoEvento.Direta);

    private static EventoDeLabelDto ViaApp(long id, string label, UsuarioDeCodigoDto? ator, bool adicionada = true) =>
        new(id, label, adicionada, ator, DateTimeOffset.UnixEpoch.AddMinutes(id), ProvenienciaDoEvento.ViaGitHubApp, AppConector);

    private static EventoDeLabelDto SemProveniencia(long id, string label, UsuarioDeCodigoDto? ator) =>
        new(id, label, true, ator, DateTimeOffset.UnixEpoch.AddMinutes(id), ProvenienciaDoEvento.Indeterminada);

    private static (IReadOnlyList<UsuarioDeCodigoDto>? Autorizadores, MotivoDaExclusaoDaCandidata? Recusa) Autorizacao(
        params EventoDeLabelDto[] eventos) =>
        ElegibilidadeDaIssue.AutorizadaPorHumano(new HistoricoDeLabelsDto { NumeroDaIssue = 1, Completo = true, Eventos = eventos },
            Politica());

    [Fact]
    public void AutorizacaoExigeHistoricoCompletoEAutorHumanoDaPoliticaEmCadaLabel()
    {
        var bot = new UsuarioDeCodigoDto(77, "dante[bot]", humano: false);
        var agora = DateTimeOffset.UnixEpoch;
        var eventos = new[]
        {
            new EventoDeLabelDto(1, "status:ready", true, Juan, agora, ProvenienciaDoEvento.Direta),
            new EventoDeLabelDto(2, "esteira:autorizada", true, Juan, agora, ProvenienciaDoEvento.Direta)
        };

        var autorizada = ElegibilidadeDaIssue.AutorizadaPorHumano(new HistoricoDeLabelsDto
        {
            NumeroDaIssue = 1, Completo = true, Eventos = eventos
        }, Politica());
        Assert.Equal([Juan], autorizada.Autorizadores);
        Assert.Null(autorizada.Recusa);
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.HistoricoIncompleto), ElegibilidadeDaIssue.AutorizadaPorHumano(
            new HistoricoDeLabelsDto { NumeroDaIssue = 1, Completo = false, Eventos = eventos }, Politica()));
        // Mesmo instante: o ID desempata, e a última aplicação (do bot) vale.
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano), ElegibilidadeDaIssue.AutorizadaPorHumano(
            new HistoricoDeLabelsDto
            {
                NumeroDaIssue = 1, Completo = true,
                Eventos = [.. eventos, new EventoDeLabelDto(3, "status:ready", true, bot, agora, ProvenienciaDoEvento.Direta)]
            }, Politica()));
    }

    // #371: uma GitHub App agindo em nome do autorizador (o caso real da #370: ator juanverass, App
    // chatgpt-codex-connector) não autoriza, embora o ator seja a pessoa listada; nem um evento sem proveniência.
    [Fact]
    public void AutorizacaoPorGitHubAppEmNomeDoAutorizadorOuSemProvenienciaNaoAutoriza()
    {
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp),
            Autorizacao(ViaApp(1, "status:ready", Juan), ViaApp(2, "esteira:autorizada", Juan)));
        // Basta uma das duas labels ter vindo pela App.
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp),
            Autorizacao(Direto(1, "status:ready", Juan), ViaApp(2, "esteira:autorizada", Juan)));
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp),
            Autorizacao(ViaApp(1, "status:ready", Juan), Direto(2, "esteira:autorizada", Juan)));
        // Campo ausente: nada prova que não houve App. Nunca vale como ação direta.
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.ProvenienciaDaAutorizacaoIndeterminada),
            Autorizacao(Direto(1, "status:ready", Juan), SemProveniencia(2, "esteira:autorizada", Juan)));
        // Ator fora da política continua sendo a recusa por autor, com ou sem App.
        var outro = new UsuarioDeCodigoDto(4242, "outro", humano: true);
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano),
            Autorizacao(Direto(1, "status:ready", Juan), ViaApp(2, "esteira:autorizada", outro)));
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano),
            Autorizacao(Direto(1, "status:ready", Juan), Direto(2, "esteira:autorizada", outro)));
    }

    // Só a última aplicação de cada label decide: a App aplicando depois de uma aplicação direta tira a autorização, e a
    // reaplicação direta depois da App (ou da remoção pela App) a devolve.
    [Fact]
    public void RemocaoEReaplicacaoDecidemPelaUltimaAplicacaoDeCadaLabel()
    {
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp), Autorizacao(
            Direto(1, "status:ready", Juan), Direto(2, "esteira:autorizada", Juan),
            ViaApp(3, "esteira:autorizada", Juan, adicionada: false), ViaApp(4, "esteira:autorizada", Juan)));

        var reaplicada = Autorizacao(
            ViaApp(1, "status:ready", Juan), ViaApp(2, "esteira:autorizada", Juan),
            ViaApp(3, "status:ready", Juan, adicionada: false), Direto(4, "status:ready", Juan),
            ViaApp(5, "esteira:autorizada", Juan, adicionada: false), Direto(6, "esteira:autorizada", Juan));
        Assert.Equal([Juan], reaplicada.Autorizadores);
        Assert.Null(reaplicada.Recusa);

        // Removida por último (por qualquer caminho): não autoriza.
        Assert.Equal((null, MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano), Autorizacao(
            Direto(1, "status:ready", Juan), Direto(2, "esteira:autorizada", Juan),
            Direto(3, "esteira:autorizada", Juan, adicionada: false)));
    }

    [Fact]
    public void EventoDeLabelSoTemAppDelegadaQuandoAProvenienciaEViaGitHubApp()
    {
        var agora = DateTimeOffset.UnixEpoch;
        Assert.Throws<ArgumentException>(() =>
            new EventoDeLabelDto(1, "status:ready", true, Juan, agora, ProvenienciaDoEvento.ViaGitHubApp));
        Assert.Throws<ArgumentException>(() =>
            new EventoDeLabelDto(1, "status:ready", true, Juan, agora, ProvenienciaDoEvento.Direta, AppConector));
        Assert.Throws<ArgumentException>(() =>
            new EventoDeLabelDto(1, "status:ready", true, Juan, agora, ProvenienciaDoEvento.Indeterminada, AppConector));
        Assert.ThrowsAny<ArgumentException>(() =>
            new EventoDeLabelDto(1, "status:ready", true, Juan, agora, ProvenienciaDoEvento.ViaGitHubApp, 0));
        Assert.ThrowsAny<ArgumentException>(() =>
            new EventoDeLabelDto(1, "status:ready", true, Juan, agora, (ProvenienciaDoEvento)7));
        Assert.Equal(ProvenienciaDoEvento.Indeterminada, default(ProvenienciaDoEvento));
        Assert.Equal(AppConector,
            new EventoDeLabelDto(1, "status:ready", true, Juan, agora, ProvenienciaDoEvento.ViaGitHubApp, AppConector).IdDaAppDelegada);
    }

    // ---- contratos ----

    [Fact]
    public void PoliticaNaoAfrouxaOsGatesDaEpic()
    {
        // #480 (AD-154): sem a label por Issue, a fila é status:ready, e é ela que precisa vir de um autorizador.
        Assert.Equal(["status:ready"], Politica(exigidas: ["status:ready"]).LabelsDeAutorizacao);
        Assert.Equal(["esteira:autorizada", "status:ready"], Politica().LabelsDeAutorizacao);
        Assert.Throws<ArgumentException>(() => Politica(exigidas: ["esteira:autorizada"]));
        Assert.Throws<ArgumentException>(() => Politica(bloqueantes: ["status:blocked"]));
        Assert.Throws<ArgumentException>(() => Politica(exigidas: ["status:ready", "esteira:autorizada", "status:in-progress"]));
        Assert.Throws<ArgumentException>(() => Politica(bloqueantes: ["type:epic", "esteira:autorizada"]));
        Assert.Throws<ArgumentException>(() => Politica(autorizadores: []));
        Assert.Throws<ArgumentOutOfRangeException>(() => Politica(autorizadores: [0]));
        Assert.Throws<ArgumentException>(() => Politica(exigidas: ["status:ready", "esteira:autorizada", "a,b"]));
        Assert.Throws<ArgumentException>(() => new PoliticaDaEsteira("@app", "dono/app", 1, ["status:ready", "esteira:autorizada"],
            ["type:epic"], [1001], 20, "abc"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PoliticaDaEsteira("@app", "dono/app", 1,
            ["status:ready", "esteira:autorizada"], ["type:epic"], [1001], 0, Hash));
    }

    [Theory]
    [InlineData("main")]
    [InlineData("feat/issue-346-leitura")]
    [InlineData("release/1.2.x")]
    [InlineData("correção-ç")]
    public void BranchValidaSegueAsRegrasDoGit(string branch) => Assert.Equal(branch, RepositorioNoProvedorDto.ExigirBranch(branch));

    [Theory]
    [InlineData("")]
    [InlineData("../main")]
    [InlineData("a..b")]
    [InlineData("-x")]
    [InlineData("x/")]
    [InlineData("/x")]
    [InlineData("a b")]
    [InlineData("a:b")]
    [InlineData("a~1")]
    [InlineData("a@{1}")]
    [InlineData("x.lock")]
    [InlineData("a\nb")]
    [InlineData("a//b")]
    public void BranchInvalidaERecusada(string branch) =>
        Assert.Throws<ArgumentException>(() => RepositorioNoProvedorDto.ExigirBranch(branch));

    [Fact]
    public void IdentidadeDaCandidataExigeRepositorioConfirmadoEShaCompleto()
    {
        var conexao = new ConexaoDeCodigo("dante", "secret://host/DANTE_GITHUB_APP_DANTE");
        var confirmado = new RepositorioDeCodigo("@app", "dono/app", 42, conexao);
        var identidade = new IdentidadeDaCandidata(confirmado, 5, 9, DateTimeOffset.UnixEpoch, "main", new string('a', 40), 1, Hash);
        Assert.Equal(identidade, new IdentidadeDaCandidata(confirmado, 5, 9, DateTimeOffset.UnixEpoch, "main", new string('A', 40), 1, Hash));

        Assert.Throws<ArgumentException>(() => new IdentidadeDaCandidata(new RepositorioDeCodigo("@app", "dono/app", null, conexao), 5, 9,
            DateTimeOffset.UnixEpoch, "main", new string('a', 40), 1, Hash));
        Assert.Throws<ArgumentException>(() => new IdentidadeDaCandidata(confirmado, 5, 9, DateTimeOffset.UnixEpoch, "main", "abc1234", 1, Hash));
        Assert.Throws<ArgumentOutOfRangeException>(() => new IdentidadeDaCandidata(confirmado, 0, 9, DateTimeOffset.UnixEpoch, "main",
            new string('a', 40), 1, Hash));
    }

    [Fact]
    public void ConexaoSoAceitaReferenciaReservadaENaoGuardaValor()
    {
        var conexao = new ConexaoDeCodigo("dante", "secret://host/DANTE_GITHUB_APP_DANTE");
        Assert.Equal("DANTE_GITHUB_APP_DANTE", conexao.VariavelDoHost);
        Assert.True(ConexaoDeCodigo.VariavelReservada("DANTE_GITHUB_APP_QUALQUER"));
        Assert.True(ConexaoDeCodigo.VariavelReservada("dante_github_app_minusculo"));
        Assert.True(ConexaoDeCodigo.VariavelReservada("DANTE_GITHUB_APP"));
        Assert.False(ConexaoDeCodigo.VariavelReservada("DANTE_GITHUB_APPLE"));
        foreach (var invalida in new[] { "secret://host/dante_github_app_x", "secret://host/DANTE_GITHUB_APP_X Y", "secret://outro/DANTE_GITHUB_APP_X",
                     "secret://host/DANTE_GITHUB_APP_X/../GH_TOKEN", "-----BEGIN RSA PRIVATE KEY-----" })
            Assert.Throws<ArgumentException>(() => new ConexaoDeCodigo("dante", invalida));
        Assert.Throws<ArgumentException>(() => new ConexaoDeCodigo("Dante!", "secret://host/DANTE_GITHUB_APP_X"));
    }

    // ---- credencial fora dos agentes ----

    [Fact]
    public void CadastroRecusaBindingDaCredencialDaAppParaAgentes()
    {
        var catalogo = Path.Combine(diretorio, "repositories.json");
        File.WriteAllText(catalogo, $$"""[{"Alias":"@app","Path":"{{diretorio}}","GitHub":"dono/app"}]""");
        var cadastro = new RepositoryRegistry(catalogo);

        Assert.Throws<ArgumentException>(() => cadastro.Bind("@app", "GH_APP_KEY", "DANTE_GITHUB_APP_DANTE"));
        Assert.Throws<ArgumentException>(() => cadastro.Bind("@app", "DANTE_GITHUB_APP_DANTE", "OUTRA"));
        Assert.Empty(cadastro.Get("@app")!.Environment ?? []);

        // Catálogo editado à mão: a resolução recusa antes de ler a variável do host.
        File.WriteAllText(catalogo, $$"""
            [{"Alias":"@app","Path":"{{diretorio}}","GitHub":"dono/app",
              "Environment":[{"Key":"CHAVE","LiteralValue":null,"HostVariable":"DANTE_GITHUB_APP_DANTE"}]}]
            """);
        var editado = new RepositoryRegistry(catalogo);
        Assert.Contains("DANTE_GITHUB_APP_DANTE",
            Assert.Throws<InvalidOperationException>(() => editado.ResolveEnvironment("@app")).Message);
    }

    // ---- composição ----

    [Fact]
    public async Task ComposicaoSemConfiguracaoRespondeNaoConfiguradoSemRede()
    {
        var configuracao = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PoliticasDaEsteiraEmArquivo.ChaveDoDiretorio] = diretorio
        }).Build();
        // O cadastro do teste vem por último e vence o padrão (~/.dante): nada do host é lido.
        using var provider = new ServiceCollection().AddInfrastructure(configuracao).AddApplication()
            .AddSingleton(new RepositoryRegistry(Path.Combine(diretorio, "r.json"))).BuildServiceProvider();
        using var escopo = provider.CreateScope();

        var resultado = await escopo.ServiceProvider.GetRequiredService<ISelecaoDeCandidatasAppService>().SelecionarAsync("@app");

        Assert.Equal((SituacaoDaSelecao.Falhou, MotivoDaFalhaDeCodigo.NaoConfigurado), (resultado.Situacao, resultado.MotivoDaFalha));
        Assert.IsType<ProvedorDeCodigoGitHub>(provider.GetRequiredService<IProvedorDeCodigo>());
    }

    [Theory]
    [InlineData("secret://host/GITHUB_TOKEN", "11", "22", "@app")]
    [InlineData("secret://host/DANTE_GITHUB_APP_DANTE", "abc", "22", "@app")]
    [InlineData("secret://host/DANTE_GITHUB_APP_DANTE", "11", "0", "@app")]
    [InlineData("secret://host/DANTE_GITHUB_APP_DANTE", "11", "22", "")]
    [InlineData("ghs_valorDoToken", "11", "22", "@app")]
    public void ConfiguracaoMalformadaERecusadaNaComposicao(string chave, string app, string instalacao, string repositorios)
    {
        var configuracao = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IntegracaoDeCodigo:Conexoes:dante:ChavePrivada"] = chave,
            ["IntegracaoDeCodigo:Conexoes:dante:AppId"] = app,
            ["IntegracaoDeCodigo:Conexoes:dante:Instalacao"] = instalacao,
            ["IntegracaoDeCodigo:Conexoes:dante:Repositorios"] = repositorios
        }).Build();

        Assert.ThrowsAny<ArgumentException>(() => ConexoesDeCodigoAutorizadas.DaConfiguracao(configuracao));
    }

    // A configuração versionada do homelab não configura conexão nem política: nada é lido do GitHub.
    [Fact]
    public void ConfiguracaoVersionadaNaoConfiguraAPortaDeCodigo()
    {
        var raiz = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(raiz, "Dante.sln"))) raiz = Path.GetDirectoryName(raiz)!;
        foreach (var arquivo in new[] { Path.Combine("src", "Dante.Worker", "appsettings.json"), Path.Combine("deploy", "systemd", "dante.service") })
        {
            var texto = File.ReadAllText(Path.Combine(raiz, arquivo));
            Assert.DoesNotContain("IntegracaoDeCodigo", texto, StringComparison.Ordinal);
            Assert.DoesNotContain("DANTE_GITHUB_APP", texto, StringComparison.Ordinal);
        }
    }

    private static PoliticaDaEsteira Politica(string[]? exigidas = null, string[]? bloqueantes = null, long[]? autorizadores = null) =>
        new("@app", "dono/app", 1, exigidas ?? ["status:ready", "esteira:autorizada"], bloqueantes ?? ["type:epic"],
            autorizadores ?? [1001], 20, Hash);
}
