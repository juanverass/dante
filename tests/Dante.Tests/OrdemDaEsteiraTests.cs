using Dante.Application.Esteira;

namespace Dante.Tests;

// #464 (AD-147): retomada e Issue nova disputam a vaga numa ordem só. Função pura; o relógio é um parâmetro. Sem banco.
public sealed class OrdemDaEsteiraTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Espera = TimeSpan.FromHours(6);

    private static OpcaoDaEsteira Nova(int issue, int prioridade, int destrava = 0) => new(issue, prioridade, false) { Destrava = destrava };

    private static OpcaoDaEsteira Retomada(int issue, int prioridade, TimeSpan esperando, int destrava = 0) =>
        new(issue, prioridade, true, Agora - esperando) { Destrava = destrava };

    private static int[] Ordem(params OpcaoDaEsteira[] opcoes) => OrdemDaEsteira.Ordenar(opcoes, Agora, Espera).Select(o => o.Issue).ToArray();

    // O caso do piloto: a #409 (p2) retomada não passa mais à frente da #407 (p0) nova.
    [Fact]
    public void PrioridadeVemAntesDaRetomadaEORetomadaGanhaOEmpate()
    {
        Assert.Equal([407, 409], Ordem(Retomada(409, 2, TimeSpan.FromMinutes(5)), Nova(407, 0)));
        Assert.Equal([407, 409], Ordem(Nova(407, 0), Retomada(409, 2, TimeSpan.FromMinutes(5))));
        Assert.Equal([9, 3], Ordem(Nova(3, 0, destrava: 10), Retomada(9, 0, TimeSpan.FromMinutes(1))));
        // Sem label de prioridade, as duas ficam no fim da política, e o empate é da retomada.
        Assert.Equal([12, 4], Ordem(Nova(4, 3), Retomada(12, 3, TimeSpan.Zero)));
    }

    [Fact]
    public void NoEmpateDePrioridadeVemQuemDestravaMaisEDepoisONumero()
    {
        Assert.Equal([8, 3, 5, 6], Ordem(Nova(6, 1, 1), Nova(5, 1, 1), Nova(3, 1, 2), Nova(8, 1, 3)));
        Assert.Equal([2, 1], Ordem(Retomada(1, 0, TimeSpan.FromHours(1)), Retomada(2, 0, TimeSpan.FromMinutes(1), destrava: 1)));
        Assert.Equal([1, 2], Ordem(Nova(2, 0), Nova(1, 0)));
    }

    [Fact]
    public void RetomadaPassaAFrenteDepoisDaEsperaMaximaEAMaisAntigaPrimeiro()
    {
        var quase = Retomada(409, 2, Espera - TimeSpan.FromMilliseconds(1));
        Assert.Equal([407, 409], Ordem(Nova(407, 0, destrava: 4), quase));
        Assert.False(OrdemDaEsteira.EsperouOMaximo(quase, Agora, Espera));

        var vencida = Retomada(409, 2, Espera);
        Assert.True(OrdemDaEsteira.EsperouOMaximo(vencida, Agora, Espera));
        Assert.Equal([409, 407], Ordem(Nova(407, 0, destrava: 4), vencida));
        Assert.Equal([410, 409, 407], Ordem(Nova(407, 0), vencida, Retomada(410, 3, Espera + TimeSpan.FromHours(1))));
        // A espera é do host: com 90 min, a mesma retomada já venceu antes das 6 horas.
        Assert.Equal([409, 407], OrdemDaEsteira.Ordenar([Nova(407, 0), Retomada(409, 2, TimeSpan.FromMinutes(90))], Agora,
            new OpcoesDaOrdemDaEsteira(90).EsperaMaxima).Select(o => o.Issue));
        // Issue nova não tem espera: só a retomada passa à frente.
        Assert.False(OrdemDaEsteira.EsperouOMaximo(new OpcaoDaEsteira(5, 0, false, Agora - TimeSpan.FromDays(3)), Agora, Espera));
        Assert.Throws<ArgumentException>(() => new OpcoesDaOrdemDaEsteira(0).Validar());
        Assert.Throws<ArgumentException>(() => new OpcoesDaOrdemDaEsteira(OpcoesDaOrdemDaEsteira.MaximoEmMinutos + 1).Validar());
    }

    // #416 e #417 dependem da #407, a #423 das duas, e a #430 da #423: a #407 destrava 4, contadas uma vez.
    [Fact]
    public void DestravaContaAsDependentesDiretasEIndiretas()
    {
        var bloqueadas = new Dictionary<int, IReadOnlyList<int>>
        {
            [416] = [407], [417] = [407, 1], [423] = [416, 417], [430] = [423], [500] = [409]
        };
        var destrava = OrdemDaEsteira.Destravadas(bloqueadas, [407, 409, 3]);
        Assert.Equal(4, destrava[407]);
        Assert.Equal(1, destrava[409]);
        Assert.Equal(0, destrava[3]);
        Assert.Equal(2, OrdemDaEsteira.Destravadas(bloqueadas, [416])[416]);
        Assert.Equal("próxima: #407 (p0, destrava 4)",
            OrdemDaEsteira.Motivo(Nova(407, 0, destrava[407]), "p0", Agora, Espera));
        Assert.Equal("próxima: #409 (p2, retomada)", OrdemDaEsteira.Motivo(Retomada(409, 2, TimeSpan.FromHours(1)), "p2", Agora, Espera));
        Assert.Equal("próxima: #409 (sem prioridade, retomada, esperou 7 h)",
            OrdemDaEsteira.Motivo(Retomada(409, 2, TimeSpan.FromHours(7.5)), null, Agora, Espera));
    }

    // Ciclo nunca fica livre: não conta, não leva adiante e não trava; o que não foi lido não está no mapa e não conta.
    [Fact]
    public void DependenciaCircularOuIlegivelNaoAlteraAOrdemNemTrava()
    {
        var semCiclo = new Dictionary<int, IReadOnlyList<int>> { [30] = [5] };
        var comCiclo = new Dictionary<int, IReadOnlyList<int>>
        {
            [30] = [5], [20] = [21, 6], [21] = [20], [22] = [21], [40] = [40, 6], [41] = [6, 999]
        };
        Assert.Equal(1, OrdemDaEsteira.Destravadas(comCiclo, [5])[5]);
        // Pela #6, só a #41: a #20 e a #40 estão em ciclo, e a #22 só seria alcançada através delas.
        Assert.Equal(1, OrdemDaEsteira.Destravadas(comCiclo, [6])[6]);
        foreach (var mapa in new[] { semCiclo, comCiclo })
        {
            var destrava = OrdemDaEsteira.Destravadas(mapa, [5, 6]);
            Assert.Equal([5, 6], Ordem(Nova(6, 0, destrava[6]), Nova(5, 0, destrava[5])));
        }
    }

    // #464 (AD-147): a #22 depende da #20, presa ao ciclo com a #21, e da #8. Pelo caminho direto daria um ponto à #8; presa ao ciclo,
    // não conta, e a #7, empatada, vence pelo número. O mesmo vale para quem depende de Issue ilegível, em qualquer profundidade.
    [Fact]
    public void QuemDependeDeCicloOuDeIlegivelNaoDaPonto()
    {
        var comCiclo = new Dictionary<int, IReadOnlyList<int>> { [20] = [21], [21] = [20], [22] = [20, 8] };
        var destrava = OrdemDaEsteira.Destravadas(comCiclo, [7, 8]);
        Assert.Equal(0, destrava[8]);
        Assert.Equal([7, 8], Ordem(Nova(8, 0, destrava[8]), Nova(7, 0, destrava[7])));

        // A #20 depende da #1, ilegível; a #21, da #8 e da #20; a #24, da #21. Nenhuma fica livre, e a #7 vence pelo número.
        var comIlegivel = new Dictionary<int, IReadOnlyList<int>> { [20] = [1], [21] = [8, 20], [24] = [21] };
        destrava = OrdemDaEsteira.Destravadas(comIlegivel, [7, 8], [1]);
        Assert.Equal(0, destrava[8]);
        Assert.Equal([7, 8], Ordem(Nova(8, 0, destrava[8]), Nova(7, 0, destrava[7])));
        // Sem saber que a #1 é ilegível, a #21 e a #24 contariam: a ilegível é o que as prende.
        Assert.Equal(2, OrdemDaEsteira.Destravadas(comIlegivel, [8])[8]);
        // A que depende só de Issue livre continua contando.
        Assert.Equal(1, OrdemDaEsteira.Destravadas(new Dictionary<int, IReadOnlyList<int>>(comIlegivel) { [25] = [8] }, [8], [1])[8]);
    }

    // A ordem só ordena: tudo o que entra sai, uma vez, em qualquer combinação.
    [Fact]
    public void NenhumaOpcaoDeixaDeSerElegivelPelaOrdem()
    {
        var aleatorio = new Random(464);
        for (var rodada = 0; rodada < 200; rodada++)
        {
            var opcoes = Enumerable.Range(1, aleatorio.Next(0, 12)).Select(n => aleatorio.Next(2) == 0
                ? Nova(n, aleatorio.Next(4), aleatorio.Next(3))
                : Retomada(n, aleatorio.Next(4), TimeSpan.FromHours(aleatorio.Next(10)), aleatorio.Next(3))).ToArray();
            var ordenadas = OrdemDaEsteira.Ordenar(opcoes, Agora, Espera);
            Assert.Equal(opcoes.Select(o => o.Issue).Order(), ordenadas.Select(o => o.Issue).Order());
            Assert.Equal(ordenadas, OrdemDaEsteira.Ordenar(opcoes.Reverse(), Agora, Espera));
        }
    }
}
