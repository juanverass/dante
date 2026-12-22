using Dante.Application.Comum;
using Dante.Application.Execucoes;

namespace Dante.Tests;

// Rodada 3 de #406: todo corte de texto persistido preserva pares substitutos e nenhum substituto solto chega ao banco.
public sealed class TextoUnicodeTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(200)]
    [InlineData(2000)]
    public void CortarNoMeioDeUmParRecuaUmaPosicao(int maximo)
    {
        var texto = new string('a', maximo - 1) + "\uD83D\uDE00" + "b";

        var cortado = TextoUnicode.Cortar(texto, maximo);

        Assert.Equal(new string('a', maximo - 1), cortado);
        Assert.Equal(cortado, TextoUnicode.Valido(cortado));
    }

    [Fact]
    public void CortarDepoisDoParOuSemExcessoMantemOTexto()
    {
        Assert.Equal("a\uD83D\uDE00", TextoUnicode.Cortar("a\uD83D\uDE00b", 3));
        Assert.Equal("a\uD83D\uDE00", TextoUnicode.Cortar("a\uD83D\uDE00", 3));
        Assert.Equal("", TextoUnicode.Cortar("\uD83D\uDE00", 0));
    }

    // Substitutos soltos montados em código: o metadado de atributo (InlineData) não guarda UTF-16 inválido.
    [Fact]
    public void ValidoTrocaSoSubstitutoSolto()
    {
        const char alto = '\uD83D', baixo = '\uDE00';
        Assert.Equal("a\uFFFDb", TextoUnicode.Valido("a" + alto + "b"));
        Assert.Equal("a\uFFFDb", TextoUnicode.Valido("a" + baixo + "b"));
        Assert.Equal("fim\uFFFD", TextoUnicode.Valido("fim" + alto));
        Assert.Equal("\uFFFD\uFFFD", TextoUnicode.Valido(baixo.ToString() + alto));
        var par = "par " + alto + baixo + " inteiro";
        Assert.Same(par, TextoUnicode.Valido(par));
    }

    [Fact]
    public void MotivoSeguroNoLimiteNaoPartePar()
    {
        var prefixo = new string('x', PedidoDeCancelamento.TamanhoMaximoDoMotivo - 1);

        Assert.Equal(prefixo, PedidoDeCancelamento.MotivoSeguro(prefixo + "\uD83D\uDE00 fim"));
        Assert.Equal("solto \uFFFD aqui", PedidoDeCancelamento.MotivoSeguro("solto \uD83D aqui"));
    }
}
