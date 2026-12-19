using Dante.Application.Esteira;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #470 (AD-149): por que nada é elegível, numa linha.
public sealed class ExplicacaoDaSelecaoTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly int[] Listadas = [.. Enumerable.Range(1, 30)];
    private static readonly AutorizacaoPrevia Autorizacao = new("@first", "telegram", 1, new string('a', 64),
        [new GrupoAutorizado("eng", new string('b', 64))], AutorizacaoPrevia.AcoesAutorizaveis.ToArray(), Listadas, 3, 30, Agora,
        Agora + TimeSpan.FromDays(1));

    private static string Explicar(params ExclusaoDaCandidataDto[] excluidas) => ExplicacaoDaSelecao.SemCandidata(Autorizacao, [],
        new HashSet<int> { 9 }, new SelecaoDeCandidatasDto
        {
            Alias = "@first", Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = Agora, Excluidas = excluidas
        });

    [Fact]
    public void SemExclusaoDaAutorizacaoNaoInventaMotivo()
    {
        Assert.Equal("nenhuma Issue elegível", Explicar());
        // Fora da lista da autorização, ou já assumida: não é assunto desta seleção.
        Assert.Equal("nenhuma Issue elegível", Explicar(new(99, MotivoDaExclusaoDaCandidata.AutoDependencia),
            new(9, MotivoDaExclusaoDaCandidata.AutoDependencia)));
    }

    [Fact]
    public void OQuePedeAcaoDoDonoVemAntesDaDependenciaECadaCausaCitaPoucosNumeros()
    {
        var dependentes = Enumerable.Range(10, 8).Select(n => new ExclusaoDaCandidataDto(n, MotivoDaExclusaoDaCandidata.DependenciaNaoConcluida, 7));
        Assert.Equal("nenhuma Issue elegível; label aplicada por um app, reaplique pela sua conta: #2; " +
            "esperam outra Issue: #10 (#7), #11 (#7), #12 (#7), #13 (#7), #14 (#7) e mais 3",
            Explicar([.. dependentes, new(2, MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp)]));
    }

    [Theory]
    [MemberData(nameof(Motivos))]
    public void TodoMotivoTemTexto(MotivoDaExclusaoDaCandidata motivo) =>
        Assert.Contains("#3", Explicar(new ExclusaoDaCandidataDto(3, motivo, 4)));

    public static TheoryData<MotivoDaExclusaoDaCandidata> Motivos() => [.. Enum.GetValues<MotivoDaExclusaoDaCandidata>()];
}
