using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Cli;
using Dante.Cli.Cadastro;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Dante.Tests;

// #373: cadastro administrativo local pela CLI, ponta a ponta, contra o PostgreSQL 17 descartável (DANTE_TEST_POSTGRES,
// um banco aleatório por teste, apagado no fim; nunca o canônico nem o laboratório). Os agentes e o grupo criados e
// ativados pela CLI passam pelas mesmas regras do AppService e dão ao plano Sombra os gates (c) e (d) satisfeitos, como
// os cadastrados direto pela Application. Toda recusa do domínio sai 7 sem nenhuma linha gravada, e o banco com
// migrations pendentes é recusado sem ser migrado. Catálogo, cotas e lançador são os falsos da classe: nenhum processo.
public sealed partial class PlanoDaEsteiraPostgreSqlTests
{
    private const long AutorDaCli = 1001;

    [PostgreSqlFact]
    public async Task CadastroPelaCliCriaAtivaEListaEOPlanoDaOsGatesCeDSatisfeitos()
    {
        Assert.NotEqual(ConfiguracaoDoCadastroLocal.PortaDoBancoCanonico,
            new NpgsqlConnectionStringBuilder(Banco.Administrativa).Port);
        github.Issues[7] = new GitHubSimulado.IssueSimulada(7);
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        var cadastro = Cadastro(banco);

        Assert.Equal(CodigosDeSaida.Sucesso, (await cadastro.ExecutarAsync("agente", "criar", "--arquivo",
            AgenteJson("codex-dev", "Implementar", escreve: true))).Codigo);
        Assert.Equal(CodigosDeSaida.Sucesso, (await cadastro.ExecutarAsync("agente", "criar", "--arquivo",
            AgenteJson("codex-rev", "Revisar", escreve: false))).Codigo);
        var criado = await cadastro.ExecutarAsync("grupo", "criar", "--arquivo", GrupoJson("eng", "codex-dev", "codex-rev"), "--json");
        Assert.Equal(CodigosDeSaida.Sucesso, criado.Codigo);
        using var grupo = JsonDocument.Parse(criado.Saida);
        var versao = grupo.RootElement.GetProperty("grupo").GetProperty("versaoAtual");
        var hash = versao.GetProperty("hash").GetString()!;
        Assert.Equal(("dante.cadastro/v1", "grupo-criar", 1), (grupo.RootElement.GetProperty("formato").GetString(),
            grupo.RootElement.GetProperty("operacao").GetString(), versao.GetProperty("numero").GetInt32()));
        Assert.Equal(JsonValueKind.Null, grupo.RootElement.GetProperty("grupo").GetProperty("versaoAtiva").ValueKind);

        // Antes de ativar, o plano não tem grupo executável; o texto da criação mostra o hash e o comando de ativação.
        Assert.Equal(SituacaoDoGateDaEsteira.NaoConfigurado, (await PlanoDoBancoAsync(banco)).Gate(GateDaEsteira.AgenteEscritor).Situacao);
        var listado = await cadastro.ExecutarAsync("listar");
        Assert.Contains("eng — Ativo, atual v1", listado.Saida);
        Assert.Contains("nenhuma versão ativa", listado.Saida);

        var ativado = await cadastro.ExecutarAsync("grupo", "ativar", "eng", "--versao", "1", "--hash", hash[..12]);
        Assert.Equal(CodigosDeSaida.Sucesso, ativado.Codigo);
        Assert.Contains($"versão 1 ativada em {cadastro.Destino}", ativado.Saida);

        var plano = await PlanoDoBancoAsync(banco);
        Assert.Equal(SituacaoDoGateDaEsteira.Satisfeito, plano.Gate(GateDaEsteira.AgenteEscritor).Situacao);
        Assert.Equal(SituacaoDoGateDaEsteira.Satisfeito, plano.Gate(GateDaEsteira.RevisorIndependente).Situacao);
        Assert.Equal(("dev", "rev"), (plano.Implementador, plano.Revisor));

        // O autor gravado é o da allowlist local; a listagem e as saídas não o mostram.
        Assert.Equal(4L, await EscalarAsync(banco, "SELECT (SELECT count(*) FROM orquestracao.versoes_de_agente WHERE id_do_autor = 1001) " +
            "+ (SELECT count(*) FROM orquestracao.versoes_de_grupo WHERE id_do_autor = 1001) " +
            "+ (SELECT count(*) FROM orquestracao.ativacoes_de_grupo WHERE id_do_autor = 1001)"));
        var json = await cadastro.ExecutarAsync("listar", "--json");
        Assert.DoesNotContain("1001", json.Saida);
        using var lista = JsonDocument.Parse(json.Saida);
        var eng = lista.RootElement.GetProperty("grupos").EnumerateArray().Single();
        Assert.Equal((1, hash), (eng.GetProperty("versaoAtiva").GetProperty("numero").GetInt32(),
            eng.GetProperty("versaoAtiva").GetProperty("hash").GetString()));
        Assert.Contains(lista.RootElement.GetProperty("agentes").EnumerateArray(),
            agente => agente.GetProperty("handle").GetString() == "codex-rev" && !agente.GetProperty("podeEscrever").GetBoolean());

        // Auditoria: intenção e resultado de cada uma das quatro gravações, origem cli-local, mesmo id por operação.
        var linhas = File.ReadAllLines(cadastro.Auditoria).Select(linha => JsonNode.Parse(linha)!.AsObject()).ToArray();
        Assert.Equal(8, linhas.Length);
        Assert.All(linhas, linha => Assert.Equal("cli-local", linha["origem"]!.GetValue<string>()));
        Assert.Equal(["agente-criar", "agente-criar", "grupo-criar", "grupo-ativar"],
            linhas.Where(l => l["fase"]!.GetValue<string>() == "resultado").Select(l => l["operacao"]!.GetValue<string>()));
        Assert.All(linhas.Chunk(2), par => Assert.Equal(par[0]["idDaOperacao"]!.GetValue<string>(), par[1]["idDaOperacao"]!.GetValue<string>()));
        Assert.All(linhas.Where(l => l["fase"]!.GetValue<string>() == "resultado"),
            linha => Assert.Equal("gravado", linha["resultado"]!["situacao"]!.GetValue<string>()));
        Assert.DoesNotContain("Password", File.ReadAllText(cadastro.Auditoria));
        Assert.Equal(0, lancador.Chamadas);
    }

    [PostgreSqlFact]
    public async Task RecusasDoDominioSaem7SemGravarNadaEFicamNaAuditoria()
    {
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        var cadastro = Cadastro(banco);
        Assert.Equal(CodigosDeSaida.Sucesso, (await cadastro.ExecutarAsync("agente", "criar", "--arquivo",
            AgenteJson("codex-dev", "Implementar", escreve: true))).Codigo);
        Assert.Equal(CodigosDeSaida.Sucesso, (await cadastro.ExecutarAsync("agente", "criar", "--arquivo",
            AgenteJson("codex-rev", "Revisar", escreve: false))).Codigo);
        Assert.Equal(CodigosDeSaida.Sucesso, (await cadastro.ExecutarAsync("agente", "criar", "--arquivo",
            AgenteJson("claude-dev", "Implementar", escreve: true, driver: "Claude"))).Codigo);
        var criado = await cadastro.ExecutarAsync("grupo", "criar", "--arquivo", GrupoJson("eng", "codex-dev", "codex-rev"), "--json");
        using var documento = JsonDocument.Parse(criado.Saida);
        var hash = documento.RootElement.GetProperty("grupo").GetProperty("versaoAtual").GetProperty("hash").GetString()!;
        var retrato = await RetratoAsync(banco);
        var linhasAntes = File.ReadAllLines(cadastro.Auditoria).Length;

        var recusas = new (string[] Args, string Motivo)[]
        {
            (["agente", "criar", "--arquivo", AgenteJson("codex-dev", "Implementar", escreve: true)], "Já existe um agente codex-dev"),
            (["grupo", "criar", "--arquivo", GrupoJson("eng", "codex-dev", "codex-rev")], "Já existe um grupo eng"),
            (["grupo", "criar", "--arquivo", GrupoJson("rev-escreve", "codex-dev", "codex-rev", revisorEscreve: true)],
                "revisa e não pode ter escrita"),
            (["grupo", "criar", "--arquivo", GrupoJson("claude", "claude-dev", "codex-rev")], "Escrita via Claude não está autorizada"),
            (["grupo", "criar", "--arquivo", GrupoJson("sem-agente", "codex-nao-existe", "codex-rev")], "codex-nao-existe"),
            (["grupo", "ativar", "eng", "--versao", "1", "--hash", "ffffffffffff"], "O hash confirmado não é o desta versão"),
            (["grupo", "ativar", "eng", "--versao", "1", "--hash", hash[..11]], "O hash confirmado não é o desta versão"),
            (["grupo", "ativar", "eng", "--versao", "2", "--hash", hash], "não tem a versão 2"),
            (["grupo", "ativar", "nao-existe", "--versao", "1", "--hash", hash], "não cadastrado")
        };
        foreach (var (args, motivo) in recusas)
        {
            var resultado = await cadastro.ExecutarAsync(args);
            Assert.True(CodigosDeSaida.CadastroRecusado == resultado.Codigo, $"{string.Join(' ', args)}: {resultado.Erros}");
            Assert.Contains(motivo, resultado.Erros);
            Assert.Contains("Nada foi gravado", resultado.Erros);
            Assert.Empty(resultado.Saida);
        }
        Assert.Equal(retrato, await RetratoAsync(banco));
        var novas = File.ReadAllLines(cadastro.Auditoria).Skip(linhasAntes).Select(l => JsonNode.Parse(l)!.AsObject()).ToArray();
        Assert.Equal(recusas.Length * 2, novas.Length);
        Assert.All(novas.Where(l => l["fase"]!.GetValue<string>() == "resultado"), linha =>
            Assert.Equal(("recusado", CodigosDeSaida.CadastroRecusado), (linha["resultado"]!["situacao"]!.GetValue<string>(),
                linha["resultado"]!["codigo"]!.GetValue<int>())));

        // A versão já ativa não é ativada de novo.
        Assert.Equal(CodigosDeSaida.Sucesso, (await cadastro.ExecutarAsync("grupo", "ativar", "eng", "--versao", "1", "--hash", hash)).Codigo);
        var repetida = await cadastro.ExecutarAsync("grupo", "ativar", "eng", "--versao", "1", "--hash", hash);
        Assert.Equal(CodigosDeSaida.CadastroRecusado, repetida.Codigo);
        Assert.Contains("já está ativa", repetida.Erros);
        Assert.Equal(1L, await EscalarAsync(banco, "SELECT count(*) FROM orquestracao.ativacoes_de_grupo"));
        Assert.Equal(0, lancador.Chamadas);
    }

    [PostgreSqlFact]
    public async Task BancoComMigrationsPendentesERecusadoSemSerMigrado()
    {
        await using var banco = await Banco.CriarAsync(migrar: false);
        var cadastro = Cadastro(banco);

        foreach (var args in new[]
                 {
                     new[] { "listar" },
                     ["agente", "criar", "--arquivo", AgenteJson("codex-dev", "Implementar", escreve: true)]
                 })
        {
            var resultado = await cadastro.ExecutarAsync(args);
            Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, resultado.Codigo);
            Assert.Contains("migrations do ledger pendentes", resultado.Erros);
        }
        Assert.Equal(0L, await EscalarAsync(banco, "SELECT count(*) FROM pg_namespace WHERE nspname = 'orquestracao'"));
        Assert.False(File.Exists(cadastro.Auditoria));
    }

    // #374 no domínio: o mesmo agente (mesmo IdAgente) como implementador e revisor é recusado pelo AppService ao criar o
    // grupo. A CLI não tem regra própria: só traduz a recusa para o código 7, sem gravar nada e com a recusa na auditoria.
    // Com agentes distintos, o mesmo agente que escreve cria o grupo normalmente.
    [PostgreSqlFact]
    public async Task MesmoAgenteComoImplementadorERevisorSai7SemGravarNada()
    {
        await using var banco = await FilaDuravelPostgreSqlTests.FilaAsync();
        var cadastro = Cadastro(banco);
        Assert.Equal(CodigosDeSaida.Sucesso, (await cadastro.ExecutarAsync("agente", "criar", "--arquivo",
            AgenteJson("codex-ambos", "Implementar\", \"Revisar", escreve: true))).Codigo);
        var retrato = await RetratoAsync(banco);
        var linhasAntes = File.ReadAllLines(cadastro.Auditoria).Length;

        foreach (var args in new[]
                 {
                     new[] { "grupo", "criar", "--arquivo", GrupoJson("eng", "codex-ambos", "codex-ambos") },
                     ["grupo", "criar", "--arquivo", GrupoJson("eng", "codex-ambos", "codex-ambos"), "--json"]
                 })
        {
            var recusado = await cadastro.ExecutarAsync(args);
            Assert.True(CodigosDeSaida.CadastroRecusado == recusado.Codigo, $"{string.Join(' ', args)}: {recusado.Erros}");
            Assert.Contains("implementador e revisor precisam ser agentes distintos", recusado.Erros);
            Assert.Contains("Nada foi gravado", recusado.Erros);
            Assert.Empty(recusado.Saida);
        }
        Assert.Equal(retrato, await RetratoAsync(banco));
        Assert.Equal(0L, await EscalarAsync(banco, "SELECT (SELECT count(*) FROM orquestracao.grupos_de_agentes) " +
            "+ (SELECT count(*) FROM orquestracao.versoes_de_grupo) + (SELECT count(*) FROM orquestracao.ativacoes_de_grupo)"));
        var novas = File.ReadAllLines(cadastro.Auditoria).Skip(linhasAntes).Select(l => JsonNode.Parse(l)!.AsObject()).ToArray();
        Assert.Equal(4, novas.Length);
        Assert.All(novas.Where(l => l["fase"]!.GetValue<string>() == "resultado"), linha =>
            Assert.Equal(("grupo-criar", "recusado", CodigosDeSaida.CadastroRecusado), (linha["operacao"]!.GetValue<string>(),
                linha["resultado"]!["situacao"]!.GetValue<string>(), linha["resultado"]!["codigo"]!.GetValue<int>())));
        Assert.DoesNotContain("eng —", (await cadastro.ExecutarAsync("listar")).Saida);

        // Com um revisor distinto, o mesmo agente implementador cria e ativa o grupo.
        Assert.Equal(CodigosDeSaida.Sucesso, (await cadastro.ExecutarAsync("agente", "criar", "--arquivo",
            AgenteJson("codex-rev", "Revisar", escreve: false))).Codigo);
        var criado = await cadastro.ExecutarAsync("grupo", "criar", "--arquivo", GrupoJson("eng", "codex-ambos", "codex-rev"), "--json");
        Assert.Equal(CodigosDeSaida.Sucesso, criado.Codigo);
        using var documento = JsonDocument.Parse(criado.Saida);
        var hash = documento.RootElement.GetProperty("grupo").GetProperty("versaoAtual").GetProperty("hash").GetString()!;
        Assert.Equal(CodigosDeSaida.Sucesso, (await cadastro.ExecutarAsync("grupo", "ativar", "eng", "--versao", "1", "--hash", hash)).Codigo);
        Assert.Equal(1L, await EscalarAsync(banco, "SELECT count(*) FROM orquestracao.ativacoes_de_grupo"));
        Assert.Equal(0, lancador.Chamadas);
    }

    // ---- apoio do cadastro ----

    private CadastroDeTeste Cadastro(Banco banco)
    {
        var conexao = new NpgsqlConnectionStringBuilder(banco.ConnectionString);
        var destino = $"{conexao.Host}:{conexao.Port}/{conexao.Database}";
        var ambiente = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Dante"] = banco.ConnectionString,
            ["CadastroLocal:BancosPermitidos"] = destino,
            ["CadastroLocal:Autores:dono:Id"] = $"{AutorDaCli}",
            ["Telegram:AllowedUserIds"] = $"{AutorDaCli}"
        }).Build();
        return new CadastroDeTeste(ambiente, destino, Path.Combine(diretorio, "estado", "cadastro-local.jsonl"), diretorio,
            services => Substituir(services));
    }

    private async Task<PlanoDaEsteiraDto> PlanoDoBancoAsync(Banco banco)
    {
        await using var provider = Provider(banco);
        return await PlanejarAsync(provider, new("@app", "eng", 7));
    }

    private string AgenteJson(string handle, string capacidades, bool escreve, string driver = "Codex")
    {
        var perfil = escreve ? "Auto" : "Plan";
        var caminho = Path.Combine(diretorio, $"agente-{handle}-{Guid.NewGuid():N}.json");
        File.WriteAllText(caminho, $$"""
            { "handle": "{{handle}}",
              "configuracao": { "driver": "{{driver}}", "capacidades": ["{{capacidades}}"], "podeEscrever": {{(escreve ? "true" : "false")}},
                                "perfilPadrao": "{{perfil}}", "perfilMaximo": "{{perfil}}", "repositorios": ["@app"] } }
            """);
        return caminho;
    }

    private string GrupoJson(string nome, string implementador, string revisor, bool revisorEscreve = false)
    {
        var caminho = Path.Combine(diretorio, $"grupo-{nome}-{Guid.NewGuid():N}.json");
        File.WriteAllText(caminho, $$"""
            { "nome": "{{nome}}",
              "configuracao": {
                "participantes": [ { "papel": "dev", "handle": "{{implementador}}", "podeEscrever": true },
                                   { "papel": "rev", "handle": "{{revisor}}", "podeEscrever": {{(revisorEscreve ? "true" : "false")}} } ],
                "roteiro": [ { "tipo": "Implementar", "papel": "dev" }, { "tipo": "Revisar", "papel": "rev" },
                             { "tipo": "Corrigir", "papel": "dev" }, { "tipo": "AprovacaoHumana" } ],
                "rodadasDeRevisaoMaximas": 1, "repositorios": ["@app"] } }
            """);
        return caminho;
    }

    private static async Task<long> EscalarAsync(Banco banco, string sql)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexao);
        return Convert.ToInt64(await comando.ExecuteScalarAsync());
    }

    // O executável de verdade (AplicacaoDaCli + CadastroLocal), com a configuração em memória no papel do ambiente do
    // processo e sem appsettings.json. Cada chamada recebe --autor e --banco, exceto listar (só --banco).
    private sealed class CadastroDeTeste(IConfiguration ambiente, string destino, string auditoria, string home,
        Action<Microsoft.Extensions.DependencyInjection.IServiceCollection> configurar)
    {
        public string Destino => destino;
        public string Auditoria => auditoria;

        public async Task<(int Codigo, string Saida, string Erros)> ExecutarAsync(params string[] args)
        {
            var completos = new List<string> { "cadastro" };
            completos.AddRange(args);
            if (args[0] != "listar") completos.AddRange(["--autor", "dono"]);
            completos.AddRange(["--banco", destino]);
            var saida = new StringWriter();
            var erros = new StringWriter();
            var aplicacao = new AplicacaoDaCli(_ => throw new InvalidOperationException("sem plano"), saida, erros, _ => null,
                cadastro: (s, e) => new CadastroLocal(ambiente, new ConfigurationBuilder().Build(), home, s, e,
                    new AuditoriaDoCadastroLocal(auditoria), configurar));
            var codigo = await aplicacao.ExecutarAsync(completos.ToArray());
            return (codigo, saida.ToString(), erros.ToString());
        }
    }
}
