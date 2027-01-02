using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Tests;

// #518 (AD-173): a lista de revisores na política, a decisão por cota e a ordem da fila, sem banco.
public sealed class RevisorReservaTests
{
    private static readonly DateTimeOffset Agora = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly PoliticaDeContinuidade SemLista = new(["impl-claude", "impl-codex"]);
    private static readonly PoliticaDeContinuidade ComLista = SemLista with { Revisores = ["rev", "reserva"] };

    private static CandidatoARevisor C(string papel, decimal uso, int horas = 2, string? recusa = null) => new(papel, recusa,
        LeituraDeCota.Avaliar([new JanelaDeCota("sessão", uso, Agora.AddHours(horas))], [], Agora, Agora, 95));

    private static CandidatoARevisor Indeterminado(string papel) => new(papel, null, LeituraDeCota.Indisponivel("Timeout"));

    [Fact]
    public void AReservaSoRevisaComOsAnterioresSemCota()
    {
        Assert.Equal("rev", Decidir("rev", C("rev", 10), C("reserva", 10)).Papel);
        var troca = Decidir("rev", C("rev", 99), C("reserva", 10));
        Assert.Equal(("reserva", (DateTimeOffset?)Agora.AddHours(2)), (troca.Papel, troca.AguardarAte));
        // A cota voltou: a revisão que já era da reserva e não começou volta ao preferido.
        Assert.Equal("rev", Decidir("reserva", C("rev", 10), C("reserva", 10)).Papel);
        // Terceiro da lista: só com os dois anteriores sem cota.
        Assert.Equal("terceiro", Decidir("rev", C("rev", 99), C("reserva", 99), C("terceiro", 1)).Papel);
    }

    [Fact]
    public void TodosSemCotaEsperamOResetMaisProximo()
    {
        var espera = Decidir("rev", C("rev", 99, 5), C("reserva", 100, 1));
        Assert.Equal((null, (DateTimeOffset?)Agora.AddHours(1)), (espera.Papel, espera.AguardarAte));
        Assert.Contains("nenhum revisor com cota", espera.Motivo);
    }

    [Fact]
    public void LeituraIndeterminadaNuncaCausaTrocaNemEscolheAReserva()
    {
        Assert.Equal("rev", Decidir("rev", Indeterminado("rev"), C("reserva", 1)).Papel);
        Assert.Null(Decidir("rev", C("rev", 99), Indeterminado("reserva")).Papel);
    }

    [Fact]
    public void ReservaQueNaoPodeRevisarNesteHostNaoEEscolhida()
    {
        var decisao = Decidir("rev", C("rev", 99), C("reserva", 1, recusa: "revisão confinada não autorizada"));
        Assert.Null(decisao.Papel);
        Assert.Contains("revisão confinada não autorizada", decisao.Motivo);
        // A recusa do papel do passo é dita pelo próprio passo: capacidade não é cota e não aciona a reserva.
        Assert.Equal("rev", Decidir("rev", C("rev", 99, recusa: "sem confinamento"), C("reserva", 1)).Papel);
    }

    [Fact]
    public void SemAListaOJsonDaPoliticaEOMesmoDeAntes()
    {
        const string antes = "{\"histereseEmPontos\":5,\"implementadores\":[\"impl-claude\",\"impl-codex\"],\"limiarPercentual\":98,\"maximoDeTrocas\":6," +
                             "\"monitoramentoEmMinutos\":10,\"reconsultaEmMinutos\":15}";
        Assert.Equal(antes, SemLista.Json());
        Assert.Null(PoliticaDeContinuidade.Ler(antes).Revisores);
        Assert.Equal(antes[..^1] + ",\"revisores\":[\"rev\",\"reserva\"]}", ComLista.Json());
        Assert.Equal(["rev", "reserva"], PoliticaDeContinuidade.Ler(ComLista.Json()).Revisores!);
        foreach (var invalida in new string[][] { [], ["rev"], ["rev", "rev"], ["rev", "impl-codex"], ["a", "b", "c", "d", "e"], ["rev", "#"] })
            Assert.Throws<ArgumentException>(() => PoliticaDeContinuidade.Normalizar(SemLista with { Revisores = invalida }));
    }

    [Fact]
    public void OGrupoExigeOPreferidoNoPassoENenhumRevisorComEscritaOuIdentidadeDeQuemEscreve()
    {
        var implementador = Guid.NewGuid();
        Assert.Null(Grupo(Guid.NewGuid(), false, ComLista).ConflitoDeIndependencia());
        Assert.Equal(("reserva", "impl-claude"), Grupo(implementador, false, ComLista, implementador).ConflitoDeIndependencia());
        Assert.Contains("não pode ter escrita",
            Assert.Throws<ArgumentException>(() => Grupo(Guid.NewGuid(), true, ComLista)).Message);
        Assert.Contains("primeiro revisor",
            Assert.Throws<ArgumentException>(() => Grupo(Guid.NewGuid(), false, SemLista with { Revisores = ["reserva", "rev"] })).Message);
        Assert.Contains("não está no grupo",
            Assert.Throws<ArgumentException>(() => Grupo(Guid.NewGuid(), false, SemLista with { Revisores = ["rev", "outro"] })).Message);
    }

    [Fact]
    public void NaFilaARevisaoDaContaSaturadaSaiPelaContaDaReserva()
    {
        var revisao = new CandidatoDaFila(Guid.NewGuid(), AgentKind.Codex, "@a", ClasseDoTrabalho.Continuo, Agora,
            Reservas: [AgentKind.Claude]);
        var semLista = revisao with { Id = Guid.NewGuid(), Reservas = null };
        ContaNoRetrato Claude(bool admite) => new(AgentKind.Claude, admite, admite, admite ? null : "sem vaga");
        ContaNoRetrato Codex(bool saturada) => new(AgentKind.Codex, false, false, "fechada", saturada);

        var (elegiveis, esperando) = DistribuicaoDaFila.Ordenar([revisao, semLista], new([Claude(true), Codex(true)], [], null));
        Assert.Equal((revisao.Id, (AgentKind?)AgentKind.Claude), (Assert.Single(elegiveis).Id, elegiveis[0].Conta));
        Assert.Equal(semLista.Id, Assert.Single(esperando).Id);
        // Só saturação aciona a reserva: a conta cheia espera a própria vaga; e a reserva sem vaga também espera.
        Assert.Empty(DistribuicaoDaFila.Ordenar([revisao], new([Claude(true), Codex(false)], [], null)).Elegiveis);
        Assert.Empty(DistribuicaoDaFila.Ordenar([revisao], new([Claude(false), Codex(true)], [], null)).Elegiveis);
    }

    private static DecisaoDoRevisor Decidir(string atual, params CandidatoARevisor[] candidatos) =>
        DecisaoDoRevisor.Decidir(atual, candidatos, Agora);

    private static ConfiguracaoDoGrupo Grupo(Guid reserva, bool reservaEscreve, PoliticaDeContinuidade politica, Guid? implementador = null) =>
        new(ModoDeCoordenacao.Roteiro,
            [
                new(implementador ?? Guid.NewGuid(), "impl-claude", null, true), new(Guid.NewGuid(), "impl-codex", null, true),
                new(Guid.NewGuid(), "rev", null, false), new(reserva, "reserva", null, reservaEscreve)
            ],
            [
                new(TipoDePassoDoRoteiro.Implementar, "impl-claude"), new(TipoDePassoDoRoteiro.Revisar, "rev"),
                new(TipoDePassoDoRoteiro.Corrigir, "impl-claude"), new(TipoDePassoDoRoteiro.AprovacaoHumana)
            ], new PoliticaDoGrupo(2), continuidade: politica);
}
