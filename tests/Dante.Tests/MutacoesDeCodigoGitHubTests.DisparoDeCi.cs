using System.Net;
using System.Text.Json.Nodes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.IntegracaoDeCi;
using Dante.Infrastructure.IntegracaoDeCodigo;

namespace Dante.Tests;

// #417 (AD-132): o disparo do CI manual pelo adapter de escrita. Só o workflow declarado no host, só na branch e no head do pedido,
// com um token só de actions: write; uma execução já presente no head é o efeito, e a resposta perdida é decidida pela releitura,
// nunca por um segundo disparo.
public sealed partial class MutacoesDeCodigoGitHubTests
{
    private const string Ramo = "dante/codex/e1";
    private const string Dispatches = $"{GitHubSimulado.Repo}/actions/workflows/dante-ci.yml/dispatches";

    private IDisparosDeCi? disparosDoHost = new DisparosDeCiConfigurados([new DisparoDeCi("@app", "dante-ci.yml", "dante/")]);

    private DisparoDeCiDoPullRequest Disparo(string workflow = "dante-ci.yml", string branch = Ramo) =>
        new(Repo, autorizacao, 12, 120, branch, Head, workflow);

    private void PrNoHead(string head = Head)
    {
        github.Prs.Add(new GitHubSimulado.PrSimulado(12, 120, Ramo, head, "main", "open"));
        github.Refs[Ramo] = head;
    }

    [Fact]
    public async Task DisparaUmaVezNoHeadDaPrComTokenSoDeActions()
    {
        PrNoHead();
        var desfecho = Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Contains("execução 70000", desfecho.Detalhe);
        Assert.Equal([("POST", Dispatches)], github.Escritas);
        Assert.Equal("""{"ref":"dante/codex/e1"}""", github.Requisicoes.Single(r => r.Metodo == "POST" && r.Caminho == Dispatches).Corpo);
        var execucao = Assert.Single(github.ExecucoesDeWorkflow);
        Assert.Equal((Head, Ramo), (execucao.Head, execucao.Branch));
        // Token dedicado: disparar e ler execuções, reler a PR e a ref; contents só de leitura (o workflow nunca é editado). Revogado ao fim.
        Assert.Equal("""{"actions":"write","contents":"read","metadata":"read","pull_requests":"read"}""", Assert.Single(github.Emissoes)["permissions"]!.ToJsonString());
        Assert.Single(github.Revogados);

        // A mesma aprovação de novo: a execução no head é o efeito, e nada é disparado.
        Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Single(github.Escritas);
        Assert.Single(github.ExecucoesDeWorkflow);
    }

    [Fact]
    public async Task HeadAlteradoEntreOPedidoEODisparoCancela()
    {
        PrNoHead("3333333333333333333333333333333333333333");
        Assert.Contains("head da PR mudou", Recusa(await Adapter().ExecutarAsync(Disparo())));
        Assert.Empty(github.Escritas);
        Assert.Empty(github.ExecucoesDeWorkflow);
    }

    [Fact]
    public async Task ExecucaoJaPresenteNoHeadNaoGeraDisparo()
    {
        // Um CI que já rodou no head (automático, ou um disparo anterior): nada é disparado.
        PrNoHead();
        github.ExecucoesDeWorkflow.Add(new(555, "dante-ci.yml", Head, Ramo, "push"));
        var desfecho = Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Contains("555", desfecho.Detalhe);
        Assert.Empty(github.Escritas);
    }

    [Fact]
    public async Task RespostaPerdidaEDecididaPelaReleituraSemSegundoDisparo()
    {
        PrNoHead();
        github.Falhar("POST", Dispatches, depoisDeAplicar: true);
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Single(github.Escritas);
        Assert.Single(github.ExecucoesDeWorkflow);
    }

    [Fact]
    public async Task RespostaPerdidaSemExecucaoVisivelFicaIncertaENuncaSeRepete()
    {
        PrNoHead();
        github.Falhar("POST", Dispatches, depoisDeAplicar: true);
        // A conferência antes do disparo e a releitura depois dele ainda não mostram a execução. A releitura é uma só e sem espera: o
        // disparo não aguarda o CI aparecer (#497, AD-163).
        github.AtrasarExecucoes = 2;
        var incerta = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Contains("não é repetido", incerta.Mensagem);
        Assert.Empty(esperas);
        Assert.Single(github.Escritas);

        // Executar de novo relê antes: a execução apareceu, e nada é disparado outra vez.
        Assert.IsType<DesfechoDaMutacaoDeCodigo.JaAplicada>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Single(github.Escritas);
        Assert.Single(github.ExecucoesDeWorkflow);
    }

    // #497 (AD-163): o GitHub aceitou o disparo e a lista de execuções continua vazia depois dele. O adapter não espera a execução
    // aparecer (nenhuma espera, uma leitura só): a volta da fila que aguarda o consumidor segue na hora, e nada é disparado de novo.
    [Fact]
    public async Task DisparoAceitoComAListaVaziaDepoisDoPostNaoEspera()
    {
        PrNoHead();
        github.AtrasarExecucoes = int.MaxValue;
        var leiturasAntes = github.Requisicoes.Count(r => r.Metodo == "GET" && r.Caminho.Contains("/runs", StringComparison.Ordinal));
        var aplicada = Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(
            await Adapter().ExecutarAsync(Disparo()).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("ainda não aparece", aplicada.Detalhe);
        Assert.Empty(esperas);
        Assert.Equal([("POST", Dispatches)], github.Escritas);
        // Uma leitura antes do disparo (a proteção contra duplicidade) e uma depois, sem repetição.
        Assert.Equal(leiturasAntes + 2, github.Requisicoes.Count(r => r.Metodo == "GET" && r.Caminho.Contains("/runs", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, MotivoDaFalhaDeCodigo.SemPermissao)]
    [InlineData(HttpStatusCode.UnprocessableEntity, MotivoDaFalhaDeCodigo.Inconsistente)]
    public async Task RecusaDoGitHubNaoDisparaENaoEhIncerta(HttpStatusCode status, MotivoDaFalhaDeCodigo motivo)
    {
        PrNoHead();
        github.Falhar("POST", Dispatches, status);
        var recusa = Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Equal(motivo, recusa.Motivo);
        Assert.Contains("nada foi disparado", recusa.Mensagem);
        Assert.Empty(github.ExecucoesDeWorkflow);
    }

    [Fact]
    public async Task InstalacaoSemActionsWriteNaoDispara()
    {
        PrNoHead();
        // A instalação só concede actions: read: o token sai, e o GitHub recusa o disparo.
        github.PermissoesEmitidas = pedidas =>
        {
            var concedidas = pedidas.DeepClone().AsObject();
            concedidas["actions"] = "read";
            return concedidas;
        };
        var desfecho = await Adapter().ExecutarAsync(Disparo());
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(desfecho);
        Assert.Empty(github.ExecucoesDeWorkflow);
    }

    [Fact]
    public async Task WorkflowInexistenteRecusaSemDisparar()
    {
        PrNoHead();
        github.Workflows.Clear();
        var recusa = Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Equal(MotivoDaFalhaDeCodigo.NaoEncontrado, recusa.Motivo);
        Assert.Empty(github.Escritas);
    }

    [Fact]
    public async Task SemDeclaracaoDoHostOuSemAOperacaoNaConexaoNadaVaiARede()
    {
        PrNoHead();
        disparosDoHost = null;
        Assert.Equal(MotivoDaFalhaDeCodigo.NaoConfigurado,
            Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Disparo())).Motivo);
        // Declarado outro workflow, ou outro começo de branch: também não existe.
        disparosDoHost = new DisparosDeCiConfigurados([new DisparoDeCi("@app", "outro.yml", "dante/")]);
        Assert.Contains("não declara", Recusa(await Adapter().ExecutarAsync(Disparo())));
        disparosDoHost = new DisparosDeCiConfigurados([new DisparoDeCi("@app", "dante-ci.yml", "dante/claude/")]);
        Assert.Contains("não declara", Recusa(await Adapter().ExecutarAsync(Disparo())));
        // Declarado, mas a conexão não libera a operação: nenhum token, nenhuma leitura.
        disparosDoHost = new DisparosDeCiConfigurados([new DisparoDeCi("@app", "dante-ci.yml", "dante/")]);
        var semOperacao = Enum.GetValues<OperacaoDeEscritaDeCodigo>().Where(o => o != OperacaoDeEscritaDeCodigo.DispararCi).ToHashSet();
        Assert.Equal(MotivoDaFalhaDeCodigo.NaoConfigurado,
            Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter(escrita: semOperacao).ExecutarAsync(Disparo())).Motivo);
        Assert.Empty(github.Requisicoes);
    }

    [Fact]
    public void ComandoERotaSoAceitamNomeDeArquivoEBranchDoDante()
    {
        Assert.Throws<ArgumentException>(() => Disparo(".github/workflows/dante-ci.yml"));
        Assert.Throws<ArgumentException>(() => Disparo("../dante-ci.yml"));
        Assert.Throws<ArgumentException>(() => Disparo(branch: "main"));
        Assert.Throws<ArgumentException>(() => RotaDeEscrita.DispararWorkflow("a/b.yml"));
        Assert.Equal("actions/workflows/dante-ci.yml/dispatches", RotaDeEscrita.DispararWorkflow("dante-ci.yml").Caminho);
        Assert.Equal(Disparo().Parametros().Keys, Dante.Domain.Execucoes.CatalogoDeAcoes.DispararCi.Parametros.Select(p => p.Nome));
    }

    [Fact]
    public async Task HeadQueMudaDuranteAListagemDasExecucoesCancelaSemEscrita()
    {
        // A PR e a ref são relidas depois da lista: a branch que anda enquanto as execuções são listadas é vista, e nada é escrito.
        PrNoHead();
        const string outro = "3333333333333333333333333333333333333333";
        github.AoListarExecucoes = () =>
        {
            github.Prs[0] = github.Prs[0] with { Head = outro };
            github.Refs[Ramo] = outro;
        };
        Assert.Contains("head da PR mudou", Recusa(await Adapter().ExecutarAsync(Disparo())));
        Assert.Empty(github.Escritas);
        Assert.Empty(github.ExecucoesDeWorkflow);
    }

    [Fact]
    public async Task APontaDaBranchEhAUltimaLeituraAntesDoDisparo()
    {
        PrNoHead();
        Assert.IsType<DesfechoDaMutacaoDeCodigo.Aplicada>(await Adapter().ExecutarAsync(Disparo()));
        var antes = github.Requisicoes.TakeWhile(r => r.Metodo != "POST" || r.Caminho != Dispatches)
            .Where(r => r.Caminho.StartsWith(GitHubSimulado.Repo, StringComparison.Ordinal)).ToList();
        Assert.Equal($"{GitHubSimulado.Repo}/git/ref/heads/{Ramo}", antes[^1].Caminho);
        Assert.Equal($"{GitHubSimulado.Repo}/pulls/12", antes[^2].Caminho);
    }

    public static TheoryData<string> PontasDivergentes() => new() { "outro-commit", "ausente", "sha-invalido" };

    [Theory]
    [MemberData(nameof(PontasDivergentes))]
    public async Task RefQueDivergeDaPrAntesDoDisparoCancelaSemEscrita(string caso)
    {
        // A branch anda (ou some, ou vem ilegível) durante a lista de execuções, e a PR ainda mostra o head pedido: o disparo
        // resolveria a ref, então a ref decide, e nada é escrito nem executado.
        PrNoHead();
        github.AoListarExecucoes = () =>
        {
            switch (caso)
            {
                case "outro-commit": github.Refs[Ramo] = "3333333333333333333333333333333333333333"; break;
                case "ausente": github.Refs.Remove(Ramo); break;
                default: github.Refs[Ramo] = "nao-e-sha"; break;
            }
        };
        var recusa = Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Contains("nada foi disparado", recusa.Mensagem, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Head, github.Prs[0].Head);
        Assert.Empty(github.Escritas);
        Assert.Empty(github.ExecucoesDeWorkflow);
    }

    [Fact]
    public async Task HeadQueMudaDepoisDoEnvioDoDisparoNaoEhAplicada()
    {
        // Todas as leituras antes do disparo mostram o head pedido; a branch anda entre a última delas e o GitHub resolver a ref.
        // A execução sai em outro commit e nenhuma aparece no head pedido: fica Incerta e não é repetida.
        PrNoHead();
        const string outro = "3333333333333333333333333333333333333333";
        github.AoDisparar = () =>
        {
            github.Refs[Ramo] = outro;
            github.Prs[0] = github.Prs[0] with { Head = outro };
        };
        var incerta = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Contains("não é repetido", incerta.Mensagem);
        Assert.Contains("head da PR mudou", incerta.EstadoObservado);
        Assert.Single(github.Escritas);
        Assert.Equal(outro, Assert.Single(github.ExecucoesDeWorkflow).Head);
    }

    [Fact]
    public async Task RefQueMudaDepoisDoEnvioComAPrAtrasadaNaoEhAplicada()
    {
        // Só a ref andou depois do envio (a PR ainda mostra o head pedido): também não é Aplicada.
        PrNoHead();
        github.AoDisparar = () => github.Refs[Ramo] = "3333333333333333333333333333333333333333";
        var incerta = Assert.IsType<DesfechoDaMutacaoDeCodigo.Incerta>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Contains("não está mais no head do pedido", incerta.EstadoObservado);
        Assert.Single(github.Escritas);
    }

    public static TheoryData<string> ListasInconclusivas() => new()
    {
        "sem-id", "id-zero", "outro-head", "nao-objeto", "sem-contagem", "contagem-sem-itens", "contagem-menor"
    };

    [Theory]
    [MemberData(nameof(ListasInconclusivas))]
    public async Task ListaDeExecucoesInconclusivaImpedeODisparo(string caso)
    {
        // Uma resposta que não prova a ausência de execução no head não autoriza escrever.
        PrNoHead();
        github.AdulterarExecucoes = lista =>
        {
            var execucao = new JsonObject { ["id"] = 9, ["head_sha"] = Head, ["event"] = "workflow_dispatch" };
            switch (caso)
            {
                case "sem-id": execucao.Remove("id"); break;
                case "id-zero": execucao["id"] = 0; break;
                case "outro-head": execucao["head_sha"] = "3333333333333333333333333333333333333333"; break;
            }
            JsonNode item = caso == "nao-objeto" ? JsonValue.Create("9")! : execucao;
            return caso switch
            {
                "sem-contagem" => new JsonObject { ["workflow_runs"] = new JsonArray() },
                "contagem-sem-itens" => new JsonObject { ["total_count"] = 1, ["workflow_runs"] = new JsonArray() },
                "contagem-menor" => new JsonObject { ["total_count"] = 0, ["workflow_runs"] = new JsonArray(execucao) },
                _ => new JsonObject { ["total_count"] = 1, ["workflow_runs"] = new JsonArray(item) }
            };
        };
        var recusa = Assert.IsType<DesfechoDaMutacaoDeCodigo.Recusada>(await Adapter().ExecutarAsync(Disparo()));
        Assert.Equal(MotivoDaFalhaDeCodigo.Inconsistente, recusa.Motivo);
        Assert.Contains("nada foi disparado", recusa.Mensagem, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(github.Escritas);
        Assert.Empty(github.ExecucoesDeWorkflow);
    }
}
