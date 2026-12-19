using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #369 (AD-97): limites, hash e transições da autorização prévia, sem banco.
public sealed class AutorizacaoPreviaDominioTests
{
    internal static readonly DateTimeOffset Quando = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    internal static readonly GrupoAutorizado Grupo = new("engenharia", new string('a', 64));

    internal static AutorizacaoPrevia Nova(string alias = "@app", string canal = "cli-local", long dono = 990,
        IEnumerable<string>? acoes = null, IEnumerable<int>? issues = null, int paralelismo = 2, int maximo = 5,
        DateTimeOffset? quando = null, TimeSpan? validade = null, string? politica = null) =>
        new(alias, canal, dono, politica ?? new string('b', 64), [Grupo], acoes ?? AutorizacaoPrevia.AcoesAutorizaveis, issues ?? [],
            paralelismo, maximo, quando ?? Quando, (quando ?? Quando) + (validade ?? TimeSpan.FromDays(7)));

    [Fact]
    public void SoValeDepoisDeConfirmadaPeloDonoComOHash()
    {
        var a = Nova();
        var claim = CatalogoDeAcoes.ReivindicarIssue.Nome;
        Assert.False(a.Cobre(claim, "@app", Quando));
        Assert.Throws<InvalidOperationException>(() => a.Confirmar("cli-local", 991, a.Hash, Quando));
        Assert.Throws<InvalidOperationException>(() => a.Confirmar("cli-local", 990, a.Hash[..11], Quando));
        Assert.Throws<InvalidOperationException>(() => a.Confirmar("cli-local", 990, new string('0', 12), Quando));
        a.Confirmar("cli-local", 990, a.Hash[..12], Quando);
        Assert.True(a.Cobre(claim, "@app", Quando));
        Assert.False(a.Cobre(claim, "@outro", Quando));
        Assert.False(a.Cobre(CatalogoDeAcoes.ComentarRevisao.Nome, "@app", Quando));
        Assert.False(a.Cobre(claim, "@app", a.ValidaAte!.Value));
        a.Pausar("cli-local", 990, null);
        Assert.False(a.Cobre(claim, "@app", Quando));
        a.Retomar("cli-local", 990, Quando);
        a.Revogar("cli-local", 990, "fim", Quando);
        Assert.False(a.Cobre(claim, "@app", Quando));
        Assert.Throws<TransicaoInvalidaException>(() => a.Retomar("cli-local", 990, Quando));
    }

    [Fact]
    public void ConteudoEhDeterministicoELimitadoESemMerge()
    {
        Assert.Equal(Nova(acoes: ["github.publicar_branch", "github.reivindicar_issue"]).Hash,
            Nova(acoes: ["github.reivindicar_issue", "github.publicar_branch", "github.publicar_branch"]).Hash);
        Assert.NotEqual(Nova().Hash, Nova(maximo: 6).Hash);
        Assert.DoesNotContain(AutorizacaoPrevia.AcoesAutorizaveis, a => a.Contains("merge") || a.Contains("mesclar"));
        foreach (var invalida in new Action[]
                 {
                     () => Nova(acoes: ["github.comentar_revisao"]), () => Nova(acoes: ["github.merge"]), () => Nova(acoes: []),
                     () => Nova(paralelismo: 0), () => Nova(paralelismo: 17), () => Nova(maximo: 0), () => Nova(maximo: 101),
                     () => Nova(validade: TimeSpan.FromDays(31)), () => Nova(validade: TimeSpan.Zero), () => Nova(alias: "app"),
                     () => Nova(issues: [0]), () => Nova(issues: [1, 2, 3], maximo: 2), () => Nova(politica: "x")
                 })
            Assert.ThrowsAny<ArgumentException>(invalida);
        Assert.True(Nova(issues: [7]).AdmiteIssue(7));
        Assert.False(Nova(issues: [7]).AdmiteIssue(8));
    }

    // #452 (AD-143).
    [Fact]
    public void TrocaEntraNoHashSemMudarODeQuemNaoTroca()
    {
        AutorizacaoPrevia Troca(Guid? substitui, int[]? refazer = null, int[]? issues = null) => new("@app", "cli-local", 990, new string('b', 64),
            [Grupo], AutorizacaoPrevia.AcoesAutorizaveis, issues ?? [7, 8], 2, 5, Quando, Quando + TimeSpan.FromDays(7), substitui, refazer);
        var anterior = new Guid("1f0c9a52-0000-4000-8000-000000000002");
        // O texto canônico das autorizações que já existem no banco.
        Assert.Equal("{\"acoes\":[\"dante.decidir_artefato\"],\"alias\":\"@app\",\"canal\":\"cli-local\",\"criadaEm\":\"2026-12-17T12:00:00.000000Z\"," +
            "\"dono\":990,\"formato\":\"1\",\"grupos\":[\"" + Grupo + "\"],\"issues\":[7],\"maximoDeIssues\":5,\"paralelismo\":2," +
            "\"politica\":\"" + new string('b', 64) + "\",\"validaAte\":\"2026-12-24T12:00:00.000000Z\"}",
            Nova(acoes: [AutorizacaoPrevia.DecidirArtefato], issues: [7]).Conteudo);
        Assert.Equal(5, new[] { Troca(null), Troca(anterior), Troca(Guid.NewGuid()), Troca(anterior, [7]), Troca(anterior, [7, 8]) }
            .Select(a => a.Hash).Distinct().Count());
        foreach (var invalida in new Action[]
                 {
                     () => Troca(null, [7]), () => Troca(anterior, [9]), () => Troca(Guid.Empty), () => Troca(anterior, [0], [])
                 })
            Assert.ThrowsAny<ArgumentException>(invalida);
    }

    // #480 (AD-154).
    [Fact]
    public void OperacaoPermanenteNaoVenceNemEnumeraESoACapacidadeMuda()
    {
        AutorizacaoPrevia Operacao(int demandas = 4, int sessoes = 2, IEnumerable<string>? acoes = null) => AutorizacaoPrevia.Permanente("@app",
            "cli-local", 990, new string('b', 64), [Grupo], acoes ?? [AutorizacaoPrevia.DecidirArtefato], demandas, sessoes, Quando);
        var a = Operacao();
        Assert.Equal("{\"acoes\":[\"dante.decidir_artefato\"],\"alias\":\"@app\",\"canal\":\"cli-local\",\"criadaEm\":\"2026-12-17T12:00:00.000000Z\"," +
            "\"dono\":990,\"formato\":\"3\",\"grupos\":[\"" + Grupo + "\"],\"issues\":[],\"paralelismo\":4,\"politica\":\"" + new string('b', 64) +
            "\",\"sessoes\":2}", a.Conteudo);
        Assert.Throws<InvalidOperationException>(() => a.AlterarCapacidade("cli-local", 990, 1, 1));
        a.Confirmar("cli-local", 990, a.Hash[..12], Quando);
        var daquiADezAnos = Quando.AddYears(10);
        Assert.True(a.Cobre(AutorizacaoPrevia.DecidirArtefato, "@app", daquiADezAnos) && a.AdmiteIssue(98765));
        Assert.False(a.Cobre(CatalogoDeAcoes.PublicarBranch.Nome, "@app", Quando));

        var (conteudo, hash) = (a.Conteudo, a.Hash);
        a.AlterarCapacidade("cli-local", 990, 1, 1);
        Assert.Equal((1, 1, conteudo, hash), (a.Paralelismo, a.Sessoes, a.Conteudo, a.Hash));
        Assert.Throws<InvalidOperationException>(() => a.AlterarCapacidade("cli-local", 991, 2, 2));
        foreach (var (demandas, sessoes) in new[] { (0, 1), (17, 1), (1, 0), (1, 17) })
        {
            Assert.Throws<ArgumentException>(() => a.AlterarCapacidade("cli-local", 990, demandas, sessoes));
            Assert.Throws<ArgumentException>(() => Operacao(demandas, sessoes));
        }
        Assert.Throws<ArgumentException>(() => Operacao(acoes: ["github.merge"]));
        a.Pausar("cli-local", 990, null);
        Assert.False(a.Vigente(daquiADezAnos));
        a.AlterarCapacidade("cli-local", 990, 3, 2);
        a.Retomar("cli-local", 990, daquiADezAnos);
        a.Revogar("cli-local", 990, null, daquiADezAnos);
        Assert.Throws<InvalidOperationException>(() => a.AlterarCapacidade("cli-local", 990, 2, 2));

        // Com prazo, a capacidade continua sendo a do hash.
        var comPrazo = Nova();
        comPrazo.Confirmar("cli-local", 990, comPrazo.Hash, Quando);
        Assert.Throws<InvalidOperationException>(() => comPrazo.AlterarCapacidade("cli-local", 990, 1, 1));
    }

    [Fact]
    public void FreioReduzORitmoDepoisDeParadasSeguidasESeSoltaComUmaEntrega()
    {
        var operacao = AutorizacaoPrevia.Permanente("@app", "cli-local", 990, new string('b', 64), [Grupo],
            AutorizacaoPrevia.AcoesAutorizaveis, 4, 2, Quando);
        operacao.Confirmar("cli-local", 990, operacao.Hash, Quando);
        var issues = new List<IssueDaEsteira>();
        IssueDaEsteira Assumir(int minuto)
        {
            var execucao = new Execucao(issues.Count + 1, TipoDeExecucao.Avulsa, "cli-local", 990, "{}", null, Quando);
            issues.Add(new IssueDaEsteira(operacao, execucao, issues.Count + 1, Quando.AddMinutes(minuto)));
            return issues[^1];
        }
        for (var i = 0; i < 4; i++) Assumir(i).AguardarPessoa("CI", Quando.AddMinutes(i));
        Assert.Null(FreioDaOperacao.Motivo(issues, Quando.AddMinutes(5)));
        Assumir(4).EncerrarSemEntrega("falhou", Quando.AddMinutes(5));
        Assert.Contains("uma tentativa por hora", FreioDaOperacao.Motivo(issues, Quando.AddMinutes(64)));
        Assert.Null(FreioDaOperacao.Motivo(issues, Quando.AddMinutes(65)));
        // Uma tentativa de cada vez, mesmo com capacidade para mais.
        var tentativa = Assumir(66);
        Assert.NotNull(FreioDaOperacao.Motivo(issues, Quando.AddMinutes(200)));
        tentativa.Entregar(Quando.AddMinutes(201));
        Assert.Null(FreioDaOperacao.Motivo(issues, Quando.AddMinutes(201)));
    }

    [Fact]
    public void SessoesDoProjetoSeguemOLimiteLidoACadaPassoSemDerrubarNenhuma()
    {
        var sessoes = new SessoesPorProjeto();
        var primeira = sessoes.Ocupar("@app", 2);
        var segunda = sessoes.Ocupar("@app", 2);
        Assert.Throws<ContaIndisponivelException>(() => sessoes.Ocupar("@app", 2));
        // Outro projeto tem o próprio limite.
        sessoes.Ocupar("@outro", 1).Dispose();
        // Reduzido para 1 com duas abertas: elas seguem, e só abre outra quando sobrar lugar.
        primeira.Dispose();
        primeira.Dispose();
        Assert.Equal(1, sessoes.Ativas("@app"));
        Assert.Throws<ContaIndisponivelException>(() => sessoes.Ocupar("@app", 1));
        segunda.Dispose();
        sessoes.Ocupar("@app", 1).Dispose();
        Assert.Equal(0, sessoes.Ativas("@app"));
    }

    [Fact]
    public void PrioridadeOrdenaSemAutorizar()
    {
        PoliticaDaEsteira Politica(params string[] prioridades) => new("@app", "dono/app", 1, ["status:ready", "esteira:autorizada"],
            ["type:epic"], [1], 20, new string('a', 64), prioridades);
        var politica = Politica("prioridade:alta", "prioridade:media");
        Assert.Equal([0, 1, 2], new[] { "prioridade:alta", "prioridade:media", "bug" }.Select(l => politica.OrdemDe([l])));
        Assert.Equal(0, politica.OrdemDe(["prioridade:media", "prioridade:alta"]));
        Assert.Equal(0, Politica().OrdemDe(["prioridade:alta"]));
        foreach (var invalidas in new[] { new[] { "status:ready" }, ["type:epic"], ["a", "a"] })
            Assert.Throws<ArgumentException>(() => Politica(invalidas));
    }
}
