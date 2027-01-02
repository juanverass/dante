using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCi;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Microsoft.Extensions.DependencyInjection;
using static Dante.Tests.AprovacaoDeAcaoDominioTests;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #350: mutações no provedor de código ponta a ponta pelo gateway da AD-72, contra PostgreSQL real e descartável
// (DANTE_TEST_POSTGRES), o GitHub simulado com estado e Git real. Pedido sem efeito, decisão humana pelo hash, execução
// única por CAS mesmo concorrente, TOCTOU (base, política, labels, ID e head relidos na execução), a porta de escrita
// chamada por fora do gateway, comando adulterado, queda depois da escrita (Incerta com o estado observado, sem
// repetição) e as quatro operações completas.
public sealed partial class MutacoesDeCodigoPostgreSqlTests : IDisposable
{
    private static readonly ProprietarioDaExecucao DonoDaRaiz = new(Canal, Dono);
    private const string Head = "2222222222222222222222222222222222222222";

    private readonly string diretorio = Directory.CreateTempSubdirectory("dante-mutacoes-pg-").FullName;
    private readonly GitHubSimulado github = new();

    public MutacoesDeCodigoPostgreSqlTests()
    {
        Directory.CreateDirectory(Path.Combine(diretorio, "esteira"));
        Politica();
    }

    public void Dispose() => Directory.Delete(diretorio, recursive: true);

    [PostgreSqlFact]
    public async Task ClaimSoEscreveDepoisDaAprovacaoEUmaVez()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;

        var pedido = await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7));
        Assert.True(pedido.Novo);
        var aprovacao = pedido.Aprovacao;
        Assert.Equal((CatalogoDeAcoes.ReivindicarIssue.Nome, EstadoDaAprovacaoDeAcao.Pendente, "@app", ClasseDeRisco.EfeitoExterno),
            (aprovacao.Acao, aprovacao.Estado, aprovacao.Alvo, aprovacao.Risco));
        Assert.Contains(aprovacao.Parametros, p => p == new ParametroExibidoDto("issue_id", "7007"));
        Assert.Contains(aprovacao.Parametros, p => p == new ParametroExibidoDto("base_sha", GitHubSimulado.Base));
        // Pedir não escreve; pedir de novo devolve o mesmo pedido.
        Assert.Empty(github.Escritas);
        Assert.False((await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Novo);
        // Sem aprovação, a execução não roda.
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, aprovacao.Id)))!.Resultado);

        await Aprovar(provider, aprovacao);
        var executada = (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, aprovacao.Id)))!;
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, executada.Resultado);
        Assert.Contains("status:ready → status:in-progress", executada.Aprovacao!.Resultado);
        Assert.Equal(["esteira:autorizada", "status:in-progress"], github.Issues[7].Labels.Order());
        Assert.Contains($"<!-- dante:acao:{aprovacao.Hash} -->", Assert.Single(github.Issues[7].Comentarios).Corpo);
        Assert.Contains($"execução {raiz.Codigo}", github.Issues[7].Comentarios[0].Corpo);

        // Executada não roda de novo, e a Issue deixou de ser candidata: outro pedido é recusado.
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, aprovacao.Id)))!.Resultado);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7)));
        Assert.Equal(3, github.Escritas.Count());
    }

    [PostgreSqlTheory]
    [InlineData("base", ResultadoDaExecucaoDeAcao.PayloadAlterado)]
    [InlineData("politica", ResultadoDaExecucaoDeAcao.PayloadAlterado)]
    [InlineData("issue_id", ResultadoDaExecucaoDeAcao.PayloadAlterado)]
    [InlineData("autorizacao_removida", ResultadoDaExecucaoDeAcao.Revogada)]
    [InlineData("autorizacao_reaplicada_via_app", ResultadoDaExecucaoDeAcao.Revogada)]
    [InlineData("dependencia_reaberta", ResultadoDaExecucaoDeAcao.Revogada)]
    [InlineData("ja_em_andamento", ResultadoDaExecucaoDeAcao.Revogada)]
    public async Task FatoAlteradoDepoisDaAprovacaoCancelaSemEscrever(string mudanca, ResultadoDaExecucaoDeAcao esperado)
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7) { Corpo = "## Dependências\n\n- #3" };
        github.Issues[3] = new GitHubSimulado.IssueSimulada(3) { Estado = "closed" };
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var aprovacao = (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Aprovacao;
        await Aprovar(provider, aprovacao);

        switch (mudanca)
        {
            case "base": github.Refs["main"] = "3333333333333333333333333333333333333333"; break;
            case "politica": Politica(versao: 2); break;
            case "issue_id": github.Issues[7].Id = 70; break;
            case "autorizacao_removida":
                github.Issues[7].Eventos.Add(GitHubSimulado.Evento(9, "unlabeled", "esteira:autorizada", GitHubSimulado.Autorizador));
                github.Issues[7].Labels.Remove("esteira:autorizada");
                break;
            case "autorizacao_reaplicada_via_app":
                // #371: a label continua lá, mas a última aplicação foi da App do conector em nome do autorizador.
                github.Issues[7].Eventos.Add(GitHubSimulado.Evento(9, "unlabeled", "esteira:autorizada", GitHubSimulado.Autorizador,
                    viaApp: true));
                github.Issues[7].Eventos.Add(GitHubSimulado.Evento(10, "labeled", "esteira:autorizada", GitHubSimulado.Autorizador,
                    viaApp: true));
                break;
            case "dependencia_reaberta": github.Issues[3].Estado = "open"; break;
            default:
                github.Issues[7].Labels.Remove("status:ready");
                github.Issues[7].Labels.Add("status:in-progress");
                break;
        }

        var execucao = (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, aprovacao.Id)))!;
        Assert.Equal(esperado, execucao.Resultado);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Cancelada, execucao.Aprovacao!.Estado);
        Assert.Empty(github.Escritas);
        Assert.DoesNotContain(github.Emissoes, e => e["permissions"]!.ToJsonString().Contains("write"));
    }

    // #371: a Issue autorizada só pela App que age em nome do autorizador não é candidata: o claim nem chega a ser pedido.
    [PostgreSqlFact]
    public async Task IssueAutorizadaPorGitHubAppDelegadaNaoGeraPedidoDeClaim()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        github.Issues[7].Eventos = new JsonArray(
            GitHubSimulado.Evento(3, "labeled", "status:ready", GitHubSimulado.Autorizador, viaApp: true),
            GitHubSimulado.Evento(4, "labeled", "esteira:autorizada", GitHubSimulado.Autorizador, viaApp: true));
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;

        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7)));

        Assert.Contains(nameof(MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp), recusa.Message);
        Assert.Contains("nada foi pedido", recusa.Message);
        Assert.Empty(github.Escritas);
        Assert.DoesNotContain(github.Emissoes, e => e["permissions"]!.ToJsonString().Contains("write"));
    }

    [PostgreSqlFact]
    public async Task ExecucoesSimultaneasDaMesmaAprovacaoEscrevemUmaVez()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var aprovacao = (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Aprovacao;
        await Aprovar(provider, aprovacao);

        var resultados = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            Task.Run(() => Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, aprovacao.Id)))));
        Assert.Equal(1, resultados.Count(r => r!.Resultado == ResultadoDaExecucaoDeAcao.Executada));
        Assert.All(resultados.Where(r => r!.Resultado != ResultadoDaExecucaoDeAcao.Executada),
            r => Assert.Contains(r!.Resultado, new[] { ResultadoDaExecucaoDeAcao.JaIniciada, ResultadoDaExecucaoDeAcao.NaoAutorizada }));
        Assert.Single(github.Escritas, e => e == ("POST", $"{GitHubSimulado.Repo}/issues/7/labels"));
        Assert.Single(github.Issues[7].Comentarios);
    }

    [PostgreSqlFact]
    public async Task PortaDeEscritaChamadaForaDoGatewayRecusaSemRede()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var aprovacao = (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Aprovacao;
        var repositorio = MutacoesDeCodigoGitHubTests.Repo;

        async Task<DesfechoDaMutacaoDeCodigo> Direto(Guid id, string hash, string comentario)
        {
            await using var escopo = provider.CreateAsyncScope();
            var comando = new ReivindicacaoDeIssue(repositorio, new AutorizacaoDeMutacao(id, hash), 7, 7007, "status:ready",
                "status:in-progress", comentario, "main", GitHubSimulado.Base, 1, HashDaPolitica());
            return await escopo.ServiceProvider.GetRequiredService<IMutacoesDeCodigo>().ExecutarAsync(comando);
        }

        var comentario = Parametro(aprovacao, "comentario");
        // Pedido inexistente, pendente (não aprovado) e aprovado mas não iniciado pelo gateway: nada vai à rede.
        Assert.Equal(ConferenciaDeMutacaoAutorizada.NaoAutorizada,
            Recusa(await Direto(Guid.NewGuid(), aprovacao.Hash, comentario)));
        Assert.Equal(ConferenciaDeMutacaoAutorizada.NaoAutorizada, Recusa(await Direto(aprovacao.Id, aprovacao.Hash, comentario)));
        await Aprovar(provider, aprovacao);
        Assert.Equal(ConferenciaDeMutacaoAutorizada.NaoAutorizada, Recusa(await Direto(aprovacao.Id, aprovacao.Hash, comentario)));
        // Nem o token de escrita chegou a ser emitido.
        Assert.DoesNotContain(github.Emissoes, e => e["permissions"]!.ToJsonString().Contains("write"));
        Assert.Empty(github.Escritas);
    }

    [PostgreSqlFact]
    public async Task ComandoAdulteradoNaExecucaoNaoPassaNaConferencia()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        // O consumidor muda um parâmetro antes de chamar a porta: o adapter compara com o payload gravado e recusa.
        await using var provider = Provider(banco, decorar: real => new MutacoesAdulteradas(real));
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var aprovacao = (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Aprovacao;
        await Aprovar(provider, aprovacao);
        var execucao = (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, aprovacao.Id)))!;
        Assert.Equal(ResultadoDaExecucaoDeAcao.Falhou, execucao.Resultado);
        Assert.Equal(ConferenciaDeMutacaoAutorizada.NaoAutorizada, execucao.Aprovacao!.Motivo);
        Assert.Empty(github.Escritas);
    }

    [PostgreSqlFact]
    public async Task QuedaDepoisDaEscritaFicaIncertaComOEstadoRelidoENaoSeRepete()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        // O processo cai depois das escritas, antes de gravar o desfecho: o gateway grava Incerta com o estado observado.
        await using var provider = Provider(banco, decorar: real => new MutacoesQueCaem(real));
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var aprovacao = (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Aprovacao;
        await Aprovar(provider, aprovacao);

        var execucao = (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, aprovacao.Id)))!;
        Assert.Equal(ResultadoDaExecucaoDeAcao.Incerta, execucao.Resultado);
        Assert.Equal("Issue #7: status status:in-progress; comentário de claim presente.", execucao.Aprovacao!.Resultado);
        var escritas = github.Escritas.Count();

        // Incerta é terminal: nem a mesma aprovação nem um pedido novo repetem o claim.
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, aprovacao.Id)))!.Resultado);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7)));
        Assert.Equal(escritas, github.Escritas.Count());
    }

    [PostgreSqlFact]
    public async Task PullRequestEComentarioDeRevisaoPeloGatewayPresosAoHead()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        github.Issues[7].Labels.Remove("status:ready");
        github.Issues[7].Labels.Add("status:in-progress");
        github.Refs["dante/codex/e1"] = Head;
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;

        var pedido = (await Mutacoes(provider, m => m.SolicitarPullRequestAsync(DonoDaRaiz, raiz.Id, "@app", 7, "dante/codex/e1", null))).Aprovacao;
        Assert.Equal("Tarefa 7", Parametro(pedido, "titulo"));
        Assert.StartsWith("Closes #7", Parametro(pedido, "corpo"));
        await Aprovar(provider, pedido);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, pedido.Id)))!.Resultado);
        var pr = Assert.Single(github.Prs);

        // A revisão fica presa ao head lido no pedido: um push depois da aprovação cancela o comentário.
        await Assert.ThrowsAsync<ArgumentException>(() => Mutacoes(provider, m =>
            m.SolicitarComentarioDeRevisaoAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero, "token=ghp_abcdefghijklmnopqrstuvwxyz0123456789")));
        var revisao = (await Mutacoes(provider, m =>
            m.SolicitarComentarioDeRevisaoAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero, "Aprovado."))).Aprovacao;
        Assert.Equal(Head, Parametro(revisao, "head"));
        await Aprovar(provider, revisao);
        github.Prs[0] = pr with { Head = "4444444444444444444444444444444444444444" };
        Assert.Equal(ResultadoDaExecucaoDeAcao.PayloadAlterado,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, revisao.Id)))!.Resultado);
        Assert.False(github.ComentariosDePr.ContainsKey(pr.Numero) && github.ComentariosDePr[pr.Numero].Count > 0);

        var nova = (await Mutacoes(provider, m =>
            m.SolicitarComentarioDeRevisaoAsync(DonoDaRaiz, raiz.Id, "@app", pr.Numero, "Aprovado."))).Aprovacao;
        await Aprovar(provider, nova);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada,
            (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, nova.Id)))!.Resultado);
        Assert.StartsWith("Aprovado.\n\n<!-- dante:acao:", Assert.Single(github.ComentariosDePr[pr.Numero]).Corpo);
    }

    [PostgreSqlFact]
    public async Task PublicacaoPeloGatewayComGitRealEContencaoNoPedido()
    {
        var git = new RepositoriosGit(diretorio);
        var commit = git.Commitar("dante/codex/e1", ("src/a.txt", "a"));
        git.Commitar("dante/codex/e2", (".github/workflows/ci.yml", "on: push"));
        github.RemotoGit = git.Remoto;
        github.Refs["main"] = git.Base;
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        github.Issues[7].Labels.Remove("status:ready");
        github.Issues[7].Labels.Add("status:in-progress");
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco, git);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;

        Assert.Contains("workflow do GitHub Actions", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Mutacoes(provider, m => m.SolicitarPublicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7, "dante/codex/e2")))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Mutacoes(provider, m => m.SolicitarPublicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7, "main")));

        var pedido = (await Mutacoes(provider, m => m.SolicitarPublicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7, "dante/codex/e1"))).Aprovacao;
        Assert.Equal((commit, git.Base, "1"), (Parametro(pedido, "commit"), Parametro(pedido, "base"), Parametro(pedido, "commits")));
        Assert.Null(git.ShaRemoto("dante/codex/e1"));
        await Aprovar(provider, pedido);
        var executada = (await Mutacoes(provider, m => m.ExecutarAprovadaAsync(DonoDaRaiz, pedido.Id)))!;
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, executada.Resultado);
        Assert.Equal(commit, git.ShaRemoto("dante/codex/e1"));
        Assert.Contains("sem --force", executada.Aprovacao!.Resultado);
    }

    [PostgreSqlFact]
    public async Task ExecucaoDeOutroDonoEIndistinguivelDeInexistente()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var outro = new ProprietarioDaExecucao(Canal, 999);
        Assert.Equal("Execução não encontrada.", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(outro, raiz.Id, "@app", 7)))).Message);
        var aprovacao = (await Mutacoes(provider, m => m.SolicitarReivindicacaoAsync(DonoDaRaiz, raiz.Id, "@app", 7))).Aprovacao;
        await Aprovar(provider, aprovacao);
        Assert.Null(await Mutacoes(provider, m => m.ExecutarAprovadaAsync(outro, aprovacao.Id)));
        Assert.DoesNotContain(github.Requisicoes, r => r.Metodo != "GET" && r.Caminho.StartsWith("repos/", StringComparison.Ordinal));
    }

    // ---- apoio ----

    private static string Recusa(DesfechoDaMutacaoDeCodigo desfecho) =>
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(desfecho).Mensagem;

    private static string Parametro(AprovacaoDeAcaoDto aprovacao, string nome) =>
        aprovacao.Parametros.Single(p => p.Nome == nome).Valor;

    private void Politica(int versao = 1) =>
        File.WriteAllText(Path.Combine(diretorio, "esteira", "app.json"), new JsonObject
        {
            ["versao"] = versao,
            ["repositorio"] = "dono/app",
            ["labelsExigidas"] = new JsonArray("status:ready", "esteira:autorizada"),
            ["labelsBloqueantes"] = new JsonArray("type:epic"),
            ["autorizadores"] = new JsonArray(GitHubSimulado.Autorizador),
            ["maximoDeCandidatasAvaliadas"] = 20
        }.ToJsonString());

    private string HashDaPolitica() =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(diretorio, "esteira", "app.json"))));

    private ServiceProvider Provider(Banco banco, RepositoriosGit? git = null,
        Func<IMutacoesDeCodigo, IMutacoesDeCodigo>? decorar = null, bool disparoDeclarado = true) =>
        FilaDuravelPostgreSqlTests.Provider(banco.ConnectionString, new RelogioManual(Agora), configurar: services =>
        {
            var catalogo = Path.Combine(diretorio, "repositories.json");
            File.WriteAllText(catalogo, JsonSerializer.Serialize(new object[]
            {
                new { Alias = "@app", Path = git?.Checkout ?? Path.Combine(diretorio, "repos", "app"), GitHub = "dono/app" }
            }));
            var cadastro = new RepositoryRegistry(catalogo);
            var conexoes = new ConexoesDeCodigoAutorizadas(
                [new ConexaoDeAppDoGitHub(MutacoesDeCodigoGitHubTests.Conexao, GitHubSimulado.AppId, 22, new HashSet<string> { "@app" },
                    Enum.GetValues<OperacaoDeEscritaDeCodigo>().ToHashSet())],
                nome => nome == "DANTE_GITHUB_APP_DANTE" ? MutacoesDeCodigoGitHubTests.Pem : null);
            var http = new HttpClient(github);
            var api = new ClienteDaApiDoGitHub(http, PoliticaDeConsultaDeCi.Padrao, TimeProvider.System, (_, _) => Task.CompletedTask, () => 0.5);
            var tokens = new TokensDeInstalacaoDoGitHubApp(http, TimeProvider.System);
            var publicacao = new PublicacaoDeBranchesGit(cadastro,
                git is null ? null : new TransporteDaPublicacao("file", _ => "file://" + git.Remoto));
            services.AddSingleton<IRepositoriosDeCodigo>(new RepositoriosDeCodigoConfigurados(conexoes, cadastro));
            services.AddSingleton<IPoliticasDaEsteira>(new PoliticasDaEsteiraEmArquivo(Path.Combine(diretorio, "esteira"), cadastro));
            services.AddSingleton<IProvedorDeCodigo>(new ProvedorDeCodigoGitHub(conexoes, cadastro, api, tokens,
                PoliticaDeLeituraDeCodigo.Padrao, TimeProvider.System));
            services.AddSingleton<IInspecaoDePublicacao>(publicacao);
            // O disparo do CI manual (#417) só existe com a declaração do host.
            var disparos = new DisparosDeCiConfigurados(disparoDeclarado ? [new DisparoDeCi("@app", "dante-ci.yml", "dante/")] : []);
            services.AddSingleton<IDisparosDeCi>(disparos);
            services.AddScoped<IMutacoesDeCodigo>(p =>
            {
                IMutacoesDeCodigo real = new MutacoesDeCodigoGitHub(conexoes, cadastro, api, http, tokens, publicacao,
                    p.GetService<IConferenciaDeMutacaoAutorizada>(), disparos: disparos);
                return decorar?.Invoke(real) ?? real;
            });
        });

    // #518 (AD-173): a PR diz o provider que revisou. O pedido gravado antes da linha existir continua valendo, sem ela, com o mesmo hash.
    [PostgreSqlFact]
    public async Task APrDizQuemRevisouSemInvalidarOPedidoGravadoSemALinha()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        github.Issues[7].Labels.Remove("status:ready");
        github.Issues[7].Labels.Add("status:in-progress");
        github.Refs["dante/codex/e1"] = Head;
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco);
        var raiz = (await CriarAsync(provider, "raiz:" + Guid.NewGuid())).Execucao;
        var roteiro = new Execucao(518, TipoDeExecucao.Roteiro, "telegram", 123, "@app", "Issue 7", Agora, idVersaoDoGrupo: Guid.NewGuid());
        var revisao = EtapaDaExecucao.DoRoteiro(roteiro, 2, Dante.Domain.Grupos.TipoDePassoDoRoteiro.Revisar, 1, Agora, "reserva",
            Guid.NewGuid(), Dante.Domain.Agentes.AgentKind.Claude);
        revisao.TornarPronta([]);
        revisao.Iniciar(Agora);
        revisao.Concluir(null, Agora);
        var etapas = Falso<IEtapaDaExecucaoRepository>.Criar((m, _) => m.Name == nameof(IEtapaDaExecucaoRepository.ListarDaExecucaoAsync)
            ? Task.FromResult<IReadOnlyList<EtapaDaExecucao>>([revisao]) : throw new NotSupportedException(m.Name)).Servico;
        async Task<T> ComRevisao<T>(Func<IMutacoesDeCodigoAppService, Task<T>> acao)
        {
            await using var escopo = provider.CreateAsyncScope();
            return await acao(ActivatorUtilities.CreateInstance<MutacoesDeCodigoAppService>(escopo.ServiceProvider, etapas));
        }

        var antigo = (await Mutacoes(provider, m => m.SolicitarPullRequestAsync(DonoDaRaiz, raiz.Id, "@app", 7, "dante/codex/e1", null))).Aprovacao;
        Assert.EndsWith("Revisão e merge são humanos.", Parametro(antigo, "corpo"));
        await Aprovar(provider, antigo);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, (await ComRevisao(m => m.ExecutarAprovadaAsync(DonoDaRaiz, antigo.Id)))!.Resultado);

        github.Prs.Clear();
        github.Refs["dante/codex/e2"] = Head;
        var novo = (await ComRevisao(m => m.SolicitarPullRequestAsync(DonoDaRaiz, raiz.Id, "@app", 7, "dante/codex/e2", null))).Aprovacao;
        Assert.Contains("Revisão automática: provider Claude, agente reserva, rodada 1, em sessão própria, confinada e somente leitura.",
            Parametro(novo, "corpo"));
        await Aprovar(provider, novo);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, (await ComRevisao(m => m.ExecutarAprovadaAsync(DonoDaRaiz, novo.Id)))!.Resultado);
        Assert.Contains("provider Claude", Assert.Single(github.Prs).Corpo);
    }

    private static async Task<T> Mutacoes<T>(IServiceProvider provider, Func<IMutacoesDeCodigoAppService, Task<T>> acao)
    {
        await using var escopo = provider.CreateAsyncScope();
        return await acao(escopo.ServiceProvider.GetRequiredService<IMutacoesDeCodigoAppService>());
    }

    private static async Task Aprovar(IServiceProvider provider, AprovacaoDeAcaoDto aprovacao)
    {
        await using var escopo = provider.CreateAsyncScope();
        var decisao = await escopo.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>()
            .AprovarAsync(DonoDaRaiz, aprovacao.Id, aprovacao.HashCurto);
        Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, decisao.Desfecho);
    }

    // Muda o comentário do claim antes de chamar a porta real (um consumidor que não executa o que foi aprovado).
    private sealed class MutacoesAdulteradas(IMutacoesDeCodigo real) : IMutacoesDeCodigo
    {
        public Task<DesfechoDaMutacaoDeCodigo> ExecutarAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default)
        {
            var claim = (ReivindicacaoDeIssue)comando;
            return real.ExecutarAsync(new ReivindicacaoDeIssue(claim.Repositorio, claim.Autorizacao, claim.Numero, claim.IdDaIssue,
                claim.Remover, claim.Adicionar, "Outro texto.", claim.BranchDaBase, claim.ShaDaBase, claim.VersaoDaPolitica,
                claim.HashDaPolitica), cancellationToken);
        }

        public Task<string?> ObservarAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default) =>
            real.ObservarAsync(comando, cancellationToken);

        public Task<bool?> EfeitoConfirmadoAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default) =>
            real.EfeitoConfirmadoAsync(comando, cancellationToken);
    }

    // Escreve de verdade e então "cai" antes de devolver o desfecho.
    private sealed class MutacoesQueCaem(IMutacoesDeCodigo real) : IMutacoesDeCodigo
    {
        public async Task<DesfechoDaMutacaoDeCodigo> ExecutarAsync(ComandoDeMutacaoDeCodigo comando,
            CancellationToken cancellationToken = default)
        {
            await real.ExecutarAsync(comando, cancellationToken);
            throw new IOException("processo interrompido depois da escrita");
        }

        public Task<string?> ObservarAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default) =>
            real.ObservarAsync(comando, cancellationToken);

        public Task<bool?> EfeitoConfirmadoAsync(ComandoDeMutacaoDeCodigo comando, CancellationToken cancellationToken = default) =>
            real.EfeitoConfirmadoAsync(comando, cancellationToken);
    }
}
