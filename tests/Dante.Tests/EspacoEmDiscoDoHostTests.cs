using Dante.Application.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Worker;
using Microsoft.Extensions.Configuration;

namespace Dante.Tests;

// #469 (AD-148): mínimo de espaço livre do host.
public sealed class EspacoEmDiscoDoHostTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Fact]
    public void FaltaNaPrimeiraRaizAbaixoDoMinimoSemMostrarCaminho()
    {
        var livres = new Dictionary<string, long> { ["/a/segredo"] = 12 * GiB, ["/b/segredo"] = 12 * GiB };
        var espaco = new EspacoEmDiscoDoHost([("as worktrees", "/a/segredo"), ("a validação", "/b/segredo")], 10 * 1024, c => livres[c]);
        Assert.Null(espaco.Falta());
        livres["/b/segredo"] = GiB * 3 / 2;
        Assert.Equal("Sem espaço em disco para a validação: 1,5 GiB livres, mínimo 10,0 GiB", espaco.Falta());
        // Abaixo do mínimo para começar, mas longe de esgotado.
        Assert.Null(espaco.Esgotado());
        livres["/b/segredo"] = GiB / 2;
        Assert.Contains("0,5 GiB livres", espaco.Esgotado());
        livres["/b/segredo"] = 10 * GiB;
        Assert.Null(espaco.Falta());
    }

    [Fact]
    public void SemMinimoNaoLeELeituraQueFalhaContaComoFalta()
    {
        Func<string, long> falha = _ => throw new IOException("x");
        Assert.Null(new EspacoEmDiscoDoHost([("as worktrees", "/a")], 0, falha).Falta());
        Assert.Contains("a leitura falhou", new EspacoEmDiscoDoHost([("as worktrees", "/a")], 1, falha).Falta());
    }

    [Fact]
    public void RaizQueAindaNaoExisteUsaOAncestral() =>
        Assert.Null(new EspacoEmDiscoDoHost([("as worktrees", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "b"))], 1).Falta());

    [Theory]
    [InlineData(null, null, 0)]
    [InlineData("true", null, OpcoesDeWorktrees.EspacoMinimoDaEsteiraMiB)]
    [InlineData("true", "20480", 20480)]
    [InlineData("true", "0", 0)]
    public void ComAEsteiraLigadaOMinimoTemPadrao(string? esteira, string? minimo, int esperado) =>
        Assert.Equal(esperado, WorkerComposition.OpcoesDeWorktrees(Configuracao(esteira, minimo)).EspacoMinimoMiB);

    [Fact]
    public void MinimoNegativoImpedeAInicializacao() =>
        Assert.Throws<ArgumentException>(() => WorkerComposition.OpcoesDeWorktrees(Configuracao("true", "-1")));

    private static IConfiguration Configuracao(string? esteira, string? minimo) => new ConfigurationBuilder().AddInMemoryCollection(
    [
        new("Orquestracao:Esteira:Habilitada", esteira), new("Orquestracao:Worktrees:EspacoMinimoMiB", minimo)
    ]).Build();
}
