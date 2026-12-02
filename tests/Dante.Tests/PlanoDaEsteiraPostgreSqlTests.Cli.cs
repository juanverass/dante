using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Cli;
using Dante.Cli.Transporte;
using Dante.Infrastructure.IntegracaoDeCodigo;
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
        Assert.Equal(["b"], bloqueado.RootElement.GetProperty("bloqueadores").EnumerateArray().Select(e => e.GetString()));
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

    // ---- apoio da CLI ----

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
