using Dante.Application.SegurancaDoBrain;

namespace Dante.Tests;

// O filtro responde pelo texto, não pela velocidade da máquina; e o motor linear detecta o mesmo que o anterior.
public sealed class ProtecaoDeSegredosTests
{
    // Sem credencial, mas com muitos começos de JWT: com retrocesso, cada um relia o resto do texto e os 100 ms venciam.
    private static readonly string LongoEComum = string.Concat(Enumerable.Repeat("eyJabc-", 40_000));

    [Fact]
    public void TextoLongoEComumNaoViraCredencial()
    {
        Assert.False(ProtecaoDeSegredos.ContemSegredo(LongoEComum));
        Assert.Equal(LongoEComum, ProtecaoDeSegredos.Redigir(LongoEComum));
    }

    [Theory]
    [InlineData("-----BEGIN ", "RSA PRIVATE KEY-----")]
    [InlineData("-----BEGIN ", "PRIVATE KEY-----")]
    [InlineData("ghp_", "abcdefghijklmnopqrst")]
    [InlineData("github_pat_", "abcdefghijklmnopqrst")]
    [InlineData("sk-", "abcdefghijklmnopqrst")]
    [InlineData("eyJhbGciOi.", "eyJzdWIi.assinatura")]
    [InlineData("SENHA", " = abcd")]
    [InlineData("\"api_key\"", ": \"abcd\"")]
    [InlineData("postgres://", "usuario:abcd@host/banco")]
    public void CadaFormaContinuaDetectadaInclusiveNoFimDeUmTextoLongo(string inicio, string fim)
    {
        var credencial = inicio + fim;
        Assert.True(ProtecaoDeSegredos.ContemSegredo(credencial));
        Assert.True(ProtecaoDeSegredos.ContemSegredo($"{LongoEComum} {credencial}"));
        Assert.True(ProtecaoDeSegredos.ContemSegredo($"secret://host/NOME {credencial}"));
    }

    [Theory]
    [InlineData("use secret://host/API_KEY no conector")]
    [InlineData("token: secret://host/API_KEY")]
    [InlineData("a senha foi trocada")]
    [InlineData("ghp_curto")]
    public void ReferenciaETextoComumPassam(string texto) => Assert.False(ProtecaoDeSegredos.ContemSegredo(texto));
}
