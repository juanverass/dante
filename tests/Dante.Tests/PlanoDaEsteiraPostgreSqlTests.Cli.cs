using System.Text.Json;
using System.Text.RegularExpressions;
using Dante.Application.Agentes;
using Dante.Cli;
using Dante.Cli.Transporte;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;

namespace Dante.Tests;

// #361: o plano Sombra pela CLI, ponta a ponta. A FonteLocalDoPlanoDaEsteira compõe a Application e a Infrastructure com
// a configuração do host (ConnectionStrings:Dante do PostgreSQL 17 descartável), como o executável faz, e o teste só
// troca o que sai da máquina (GitHub simulado com a App de leitura, cotas, lançador e catálogo falsos). Em todo
// cenário: nenhuma escrita no GitHub, banco idêntico tabela a tabela (nenhuma execução, sessão, aprovação ou job) e
// nenhum processo de agente.
public sealed partial class PlanoDaEsteiraPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task CliMostraOPlanoDoBancoEDoGitHubEmTextoEJsonSemNenhumEfeito()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using (var cadastro = Provider(banco)) await GrupoAsync(cadastro, "eng", "dev=codex-dev");
        var retrato = await RetratoAsync(banco);
        var cli = Cli(banco);

        var json = await cli.ExecutarAsync("esteira", "plano", "--repo", "@app", "--grupo", "eng", "--issue", "7", "--json");

        Assert.Equal(CodigosDeSaida.Sucesso, json.Codigo);
        Assert.Empty(json.Erros);
        using var documento = JsonDocument.Parse(json.Saida);
        var raiz = documento.RootElement;
        Assert.Equal(("dante.esteira.plano/v1", "AguardandoAutorizacaoHumana"),
            (raiz.GetProperty("formato").GetString(), raiz.GetProperty("situacao").GetString()));
        var issue = raiz.GetProperty("issue");
        Assert.Equal((7, 7007L, "main", GitHubSimulado.Base), (issue.GetProperty("numero").GetInt32(),
            issue.GetProperty("id").GetInt64(), issue.GetProperty("branchBase").GetString(), issue.GetProperty("shaBase").GetString()));
        Assert.Equal(("eng", 1), (raiz.GetProperty("grupo").GetProperty("nome").GetString(),
            raiz.GetProperty("grupo").GetProperty("versao").GetInt32()));
        Assert.Equal(("dev", "rev"), (raiz.GetProperty("implementador").GetString(), raiz.GetProperty("revisor").GetString()));
        Assert.Equal(["Satisfeito", "Satisfeito", "Satisfeito", "Satisfeito", "Pendente", "Pendente", "Pendente", "Pendente"],
            raiz.GetProperty("gates").EnumerateArray().Select(g => g.GetProperty("situacao").GetString()));
        Assert.Empty(raiz.GetProperty("bloqueadores").EnumerateArray());
        var hash = raiz.GetProperty("hashDaIdentidade").GetString()!;
        Assert.Matches("^[0-9a-f]{64}$", hash);
        // A mesma identidade que a Application devolve diretamente: a CLI não recalcula nada.
        await using (var direto = Provider(banco))
            Assert.Equal(hash, (await PlanejarAsync(direto, new("@app", "eng", 7))).HashDaIdentidade);

        var texto = await cli.ExecutarAsync("esteira", "plano", "--repo", "@app", "--grupo", "eng", "--issue", "7");
        Assert.Equal(CodigosDeSaida.Sucesso, texto.Codigo);
        Assert.Contains($"Hash da identidade:  {hash}", texto.Saida);
        Assert.Contains($"main @ {GitHubSimulado.Base}", texto.Saida);
        Assert.Contains("#7 (ID 7007)", texto.Saida);

        // O SHA base do plano anterior confere; outro SHA bloqueia (código 3) com o motivo no gate (b).
        var mesmo = await cli.ExecutarAsync("esteira", "plano", "--repo", "@app", "--grupo", "eng", "--issue", "7",
            "--sha", GitHubSimulado.Base, "--json");
        Assert.Equal(CodigosDeSaida.Sucesso, mesmo.Codigo);
        var outro = await cli.ExecutarAsync("esteira", "plano", "--repo", "@app", "--grupo", "eng", "--issue", "7",
            "--sha", OutraBase, "--json");
        Assert.Equal(CodigosDeSaida.PlanoBloqueado, outro.Codigo);
        using var bloqueado = JsonDocument.Parse(outro.Saida);
        // #369: com (b) bloqueado a cota não é lida, e (c)(d) ficam Indeterminado (fail-closed).
        Assert.Equal(["b", "c", "d"], bloqueado.RootElement.GetProperty("bloqueadores").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("O SHA base mudou", bloqueado.RootElement.GetProperty("gates")[1].GetProperty("motivo").GetString());

        await SemEfeitosAsync(banco, retrato);
    }

    // Grupo inexistente e Issue fora dos gates: bloqueado (código 3), com o motivo, e nada escrito em lugar nenhum.
    [PostgreSqlFact]
    public async Task CliFalhaFechadoSemGrupoNemIssueAutorizadaSemNenhumEfeito()
    {
        var issue = github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        issue.Labels.Remove("esteira:autorizada");
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using (var cadastro = Provider(banco)) await GrupoAsync(cadastro, "eng", "dev=codex-dev");
        var retrato = await RetratoAsync(banco);
        var cli = Cli(banco);

        var resultado = await cli.ExecutarAsync("esteira", "plano", "--repo", "@app", "--grupo", "inexistente", "--issue", "7",
            "--json");

        Assert.Equal(CodigosDeSaida.PlanoBloqueado, resultado.Codigo);
        Assert.Empty(resultado.Erros);
        using var documento = JsonDocument.Parse(resultado.Saida);
        var gates = documento.RootElement.GetProperty("gates").EnumerateArray().ToArray();
        Assert.Equal("Satisfeito", gates[0].GetProperty("situacao").GetString());
        Assert.Equal("Bloqueado", gates[1].GetProperty("situacao").GetString());
        Assert.Contains("LabelExigidaAusente", gates[1].GetProperty("motivo").GetString());
        Assert.NotEqual("Satisfeito", gates[2].GetProperty("situacao").GetString());
        Assert.NotEqual("Satisfeito", gates[3].GetProperty("situacao").GetString());
        Assert.Equal(["b", "c", "d"], documento.RootElement.GetProperty("bloqueadores").EnumerateArray()
            .Select(e => e.GetString()).Where(l => l is "a" or "b" or "c" or "d"));
        Assert.Equal(JsonValueKind.Null, documento.RootElement.GetProperty("issue").ValueKind);

        await SemEfeitosAsync(banco, retrato);
    }

    // #362: o mesmo plano pelo modo remoto. A WebApi compõe a Application com a mesma configuração (banco e política) e o
    // mesmo GitHub simulado; a CLI fala com ela em memória, autenticada pelo token do cliente. O JSON remoto é o local
    // (exceto o instante), com o mesmo hash, e nada é escrito no GitHub nem no banco.
    [PostgreSqlFact]
    public async Task CliRemotaMostraOMesmoPlanoDaLocalSemNenhumEfeito()
    {
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        await using (var cadastro = Provider(banco)) await GrupoAsync(cadastro, "eng", "dev=codex-dev");
        var retrato = await RetratoAsync(banco);
        var token = CredencialRemota.Gerar();
        var cofre = new CofreEmArquivo(Path.Combine(diretorio, "cliente", "token-remoto"), "o cofre do teste");
        cofre.Gravar(token);
        using var webApi = new WebApplicationFactory<Dante.WebApi.Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Dante", banco.ConnectionString);
            builder.UseSetting(PoliticasDaEsteiraEmArquivo.ChaveDoDiretorio, Path.Combine(diretorio, "esteira"));
            builder.UseSetting("CliRemota:Habilitada", "true");
            builder.UseSetting("CliRemota:Clientes:notebook:HashDoToken", CredencialRemota.Hash(token));
            builder.UseSetting("CliRemota:Clientes:notebook:Repositorios:0", "@app");
            builder.UseSetting("CliRemota:Clientes:notebook:Permissoes:0", "esteira.plano.ler");
            builder.ConfigureTestServices(services => Substituir(services));
        });
        var remota = new CliDeTeste(new FonteRemotaDoPlanoDaEsteira(new Uri("https://localhost/"), cofre,
            webApi.Server.CreateHandler()));
        string[] args = ["esteira", "plano", "--repo", "app", "--grupo", "eng", "--issue", "7", "--json"];

        var local = await Cli(banco).ExecutarAsync(args);
        var remoto = await remota.ExecutarAsync(args);
        var bloqueado = await remota.ExecutarAsync([.. args, "--sha", OutraBase]);

        Assert.Equal((CodigosDeSaida.Sucesso, CodigosDeSaida.Sucesso), (local.Codigo, remoto.Codigo));
        Assert.Empty(remoto.Erros);
        Assert.Equal(SemInstante(local.Saida), SemInstante(remoto.Saida));
        using (var documento = JsonDocument.Parse(remoto.Saida))
        await using (var direto = Provider(banco))
            Assert.Equal((await PlanejarAsync(direto, new("@app", "eng", 7))).HashDaIdentidade,
                documento.RootElement.GetProperty("hashDaIdentidade").GetString());
        Assert.Equal(CodigosDeSaida.PlanoBloqueado, bloqueado.Codigo);
        using (var documento = JsonDocument.Parse(bloqueado.Saida))
            Assert.Equal(["b", "c", "d"], documento.RootElement.GetProperty("bloqueadores").EnumerateArray().Select(e => e.GetString()!));

        await SemEfeitosAsync(banco, retrato);
    }

    // ---- apoio da CLI ----

    // Instantes da consulta (o plano e cada leitura de cota): o resto do JSON é igual byte a byte.
    private static string SemInstante(string json) =>
        Regex.Replace(json, "\"(obtidoEm|consultadaEm)\": \"[^\"]*\"", "\"$1\": \"-\"");

    private CliDeTeste Cli(Banco banco, ConfinamentoDeEscrita? confinamento = null) =>
        new(new FonteLocalDoPlanoDaEsteira(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Dante"] = banco.ConnectionString,
            [PoliticasDaEsteiraEmArquivo.ChaveDoDiretorio] = Path.Combine(diretorio, "esteira")
        }).Build(), diretorio, services => Substituir(services, confinamento)));

    private sealed class CliDeTeste(IFonteDoPlanoDaEsteira fonte)
    {
        public async Task<(int Codigo, string Saida, string Erros)> ExecutarAsync(params string[] args)
        {
            var saida = new StringWriter();
            var erros = new StringWriter();
            var codigo = await new AplicacaoDaCli(fonte, saida, erros).ExecutarAsync(args);
            return (codigo, saida.ToString(), erros.ToString());
        }
    }
}
