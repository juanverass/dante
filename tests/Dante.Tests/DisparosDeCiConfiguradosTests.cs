using Dante.Application.IntegracaoDeCi;
using Dante.Infrastructure.IntegracaoDeCi;
using Microsoft.Extensions.Configuration;

namespace Dante.Tests;

// #417 (AD-132): o disparo do CI manual só existe onde o dono do host o declara, com workflow e começo de branch fechados.
public sealed class DisparosDeCiConfiguradosTests
{
    private static DisparosDeCiConfigurados Ler(params (string Chave, string Valor)[] valores) =>
        DisparosDeCiConfigurados.DaConfiguracao(new ConfigurationBuilder().AddInMemoryCollection(
            valores.Select(v => new KeyValuePair<string, string?>($"{DisparosDeCiConfigurados.Secao}:{v.Chave}", v.Valor))).Build());

    [Fact]
    public void SoODeclaradoExisteERepositorioSemDeclaracaoNaoTemDisparo()
    {
        Assert.Null(Ler().Obter("@dante"));
        var disparos = Ler(("dante:Repositorio", "@Dante"), ("dante:Workflow", "dante-ci.yml"), ("dante:PrefixoDaBranch", "dante/"));
        var disparo = Assert.IsType<DisparoDeCi>(disparos.Obter("@dante"));
        Assert.Equal(("@dante", "dante-ci.yml", "dante/"), (disparo.Alias, disparo.Workflow, disparo.PrefixoDaBranch));
        Assert.Same(disparo, disparos.Obter("@DANTE"));
        Assert.Null(disparos.Obter("@outro"));
        Assert.Null(disparos.Obter("sem-arroba"));
        Assert.True(disparo.Permite("dante/claude-dante/e45"));
        Assert.False(disparo.Permite("main"));
        Assert.False(disparo.Permite("feat/dante/x"));
        Assert.False(disparo.Permite(null));
    }

    [Theory]
    [InlineData("@dante", ".github/workflows/dante-ci.yml", "dante/")]
    [InlineData("@dante", "../dante-ci.yml", "dante/")]
    [InlineData("@dante", "dante-ci", "dante/")]
    [InlineData("@dante", "", "dante/")]
    [InlineData("@dante", "dante-ci.yml", "")]
    [InlineData("@dante", "dante-ci.yml", "main")]
    [InlineData("@dante", "dante-ci.yml", "feat/")]
    [InlineData("@dante", "dante-ci.yml", "dante/../main")]
    [InlineData("@dante", "dante-ci.yml", "dante//x")]
    [InlineData("", "dante-ci.yml", "dante/")]
    [InlineData("dante", "dante-ci.yml", "dante/")]
    public void ConfiguracaoMalformadaEhRecusadaNaComposicao(string repositorio, string workflow, string prefixo) =>
        Assert.Throws<ArgumentException>(() => Ler(("x:Repositorio", repositorio), ("x:Workflow", workflow), ("x:PrefixoDaBranch", prefixo)));

    [Fact]
    public void DoisDisparosParaOMesmoRepositorioSaoRecusados() =>
        Assert.Throws<ArgumentException>(() => Ler(
            ("a:Repositorio", "@dante"), ("a:Workflow", "dante-ci.yml"), ("a:PrefixoDaBranch", "dante/"),
            ("b:Repositorio", "@Dante"), ("b:Workflow", "outro.yml"), ("b:PrefixoDaBranch", "dante/")));

    [Theory]
    [InlineData("dante/")]
    [InlineData("dante/claude-dante/")]
    [InlineData("dante/codex")]
    [InlineData("dante/v1.2/")]
    public void PrefixosValidos(string prefixo) => Assert.Equal(prefixo, new DisparoDeCi("@dante", "ci.yaml", prefixo).PrefixoDaBranch);
}
