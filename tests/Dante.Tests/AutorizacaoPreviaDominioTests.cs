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
        Assert.False(a.Cobre(claim, "@app", a.ValidaAte));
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
