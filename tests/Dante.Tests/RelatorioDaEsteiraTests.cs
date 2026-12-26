using System.Text.Json;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.Supervisao;
using Dante.Cli.Saida;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #478 (AD-153): o relatório da operação é função pura do ledger. Os números conferem com a soma feita à mão num ledger de teste com
// sessões sobrepostas e cortadas pelas bordas do período, reinício do Worker no meio e o estado de cada Issue no período, não o atual.
public sealed class RelatorioDaEsteiraTests
{
    internal static readonly DateTimeOffset Dia = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
    private const string Sha1 = "0123456789abcdef0123456789abcdef01234567";
    private const string Sha2 = "89ABCDEF0123456789ABCDEF0123456789ABCDEF";

    internal static DateTimeOffset H(int hora, int minuto = 0) => Dia.AddHours(hora).AddMinutes(minuto);

    internal static AutorizacaoPrevia Autorizacao(string alias)
    {
        var autorizacao = AutorizacaoPrevia.Permanente(alias, AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono,
            new string('a', 64), [AutorizacaoPreviaDominioTests.Grupo], AutorizacaoPrevia.AcoesAutorizaveis, 4, 3, Dia.AddDays(-1));
        autorizacao.Confirmar(AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, autorizacao.Hash, Dia.AddDays(-1));
        return autorizacao;
    }

    internal static IssueDaEsteira Issue(AutorizacaoPrevia autorizacao, int numero) =>
        new(autorizacao, new Execucao(numero, TipoDeExecucao.Avulsa, AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono,
            "{}", null, Dia.AddDays(-1)), numero, Dia.AddDays(-1));

    private static IssueNoRelatorio Fato(IssueDaEsteira issue) => new(issue.Id, issue.IdExecucao, issue.Alias, issue.Issue);

    private static EventoNoRelatorio Evento(IssueDaEsteira issue, TipoDeEventoDeOrquestracao tipo, object? dados, DateTimeOffset quando) =>
        new(issue.IdExecucao, tipo, dados is null ? null : JsonSerializer.Serialize(dados), quando);

    // Um Boot como o Worker o grava: início com as vagas, o sinal a cada intervalo e, no encerramento normal, o fim.
    internal static IEnumerable<MarcoDaEsteira> Vida(Guid boot, DateTimeOffset inicio, DateTimeOffset ate, bool encerrado,
        params (AgentKind Provedor, int Vagas)[] capacidades)
    {
        yield return MarcoDaEsteira.Inicio(boot, inicio);
        foreach (var (provedor, vagas) in capacidades) yield return MarcoDaEsteira.Capacidade(boot, provedor, vagas, inicio);
        for (var t = inicio + RelatorioDaEsteira.IntervaloDaPresenca; t < ate; t += RelatorioDaEsteira.IntervaloDaPresenca)
            yield return MarcoDaEsteira.Presenca(boot, t);
        if (encerrado) yield return MarcoDaEsteira.Fim(boot, ate);
    }

    private static double Horas(IReadOnlyList<HorasPorMotivoDto> horas, MotivoDaOciosidade motivo) =>
        horas.SingleOrDefault(h => h.Motivo == motivo)?.Horas ?? 0;

    // O ledger da soma à mão: período 10h–14h, medido desde 8h.
    //  * Boot A: 8h, Claude 2 vagas e Codex 1; encerrado às 11h. Boot B: 11h30, Claude 3 e Codex 1, sinal até 13h58.
    //    Disponível 10h–11h e 11h30–14h (3,5 h); indisponível 11h–11h30 (0,5 h): sem marco, nunca ocioso.
    //  * Sessões Claude 9h–10h30, 10h15–12h e 13h30–(aberta); Codex 13h–15h. Cortadas pelas bordas.
    //  * Seleção do @app: sem Issue elegível às 9h; cota do Claude com trabalho às 12h30; assumiu a #8 às 13h15.
    //  * A #8 espera a credencial do Claude das 13h15 às 13h30.
    // Claude: disponível 2×1 + 3×2,5 = 9,5; ocupado 0,25+0,5+0,5+0,5+0,5 = 2,25; com trabalho cota 3×0,75 = 2,25 e credencial
    // 3×0,25 = 0,75; sem trabalho sem Issue elegível 0,25+0,5+1+1,5 = 3,25 e sem motivo registrado 2×0,5 = 1.
    // Codex: disponível 3,5; ocupado 1; sem Issue elegível 1+1 = 2; a cota do Claude não ociosa o Codex: outro provedor 0,5.
    private static (FatosDoRelatorio Fatos, IssueDaEsteira I7, IssueDaEsteira I9) Ledger()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var app = Autorizacao("@app");
        var lib = Autorizacao("@lib");
        var (i7, i8, i9, i3) = (Issue(app, 7), Issue(app, 8), Issue(app, 9), Issue(lib, 3));
        MarcoDaEsteira[] marcos =
        [
            MarcoDaEsteira.Inicio(a, H(8)), MarcoDaEsteira.Capacidade(a, AgentKind.Claude, 2, H(8)),
            MarcoDaEsteira.Capacidade(a, AgentKind.Codex, 1, H(8)), MarcoDaEsteira.Presenca(a, H(10, 58)), MarcoDaEsteira.Fim(a, H(11)),
            MarcoDaEsteira.Inicio(b, H(11, 30)), MarcoDaEsteira.Capacidade(b, AgentKind.Claude, 3, H(11, 30)),
            MarcoDaEsteira.Capacidade(b, AgentKind.Codex, 1, H(11, 30)), MarcoDaEsteira.Presenca(b, H(13, 58)),
            MarcoDaEsteira.Selecao("@app", app.Id, MotivoDaOciosidade.SemIssueElegivel, false, null, H(9)),
            MarcoDaEsteira.Selecao("@app", app.Id, MotivoDaOciosidade.Cota, true, [AgentKind.Claude], H(12, 30)),
            MarcoDaEsteira.Selecao("@app", app.Id, MotivoDaOciosidade.Nenhum, false, null, H(13, 15)),
            MarcoDaEsteira.Transicao(i8, null, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.Esteira, H(13, 15)),
            MarcoDaEsteira.Espera(i8, MotivoDaOciosidade.Credencial, AgentKind.Claude, H(13, 15)),
            MarcoDaEsteira.Espera(i8, MotivoDaOciosidade.Nenhum, null, H(13, 30)),
            // A #7 foi assumida antes do período: entra entregue, não assumida.
            MarcoDaEsteira.Transicao(i7, null, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.Esteira, H(9)),
            MarcoDaEsteira.Transicao(i7, EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.Entregue, OrigemDaTransicao.Esteira, H(10, 45)),
            MarcoDaEsteira.Transicao(i9, EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.AguardandoPessoa, OrigemDaTransicao.Esteira, H(10, 5)),
            MarcoDaEsteira.Transicao(i9, EstadoDaIssueDaEsteira.AguardandoPessoa, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.Pessoa, H(12, 10)),
            MarcoDaEsteira.Transicao(i9, EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.Encerrada, OrigemDaTransicao.Esteira, H(12, 20)),
            MarcoDaEsteira.Transicao(i9, EstadoDaIssueDaEsteira.Encerrada, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.Esteira, H(12, 40)),
            MarcoDaEsteira.Transicao(i3, EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.Encerrada, OrigemDaTransicao.Esteira, H(11, 45)),
            // Dois heads verdes da mesma PR: uma PR com CI verde.
            MarcoDaEsteira.CiVerde(i7, 12, Sha1, H(10, 20)), MarcoDaEsteira.CiVerde(i7, 12, Sha2, H(10, 40))
        ];
        var fatos = new FatosDoRelatorio
        {
            InicioDaMedicao = H(8),
            Marcos = marcos,
            Sessoes =
            [
                new(AgentKind.Claude, H(9), H(10, 30)), new(AgentKind.Claude, H(10, 15), H(12)), new(AgentKind.Claude, H(13, 30), null),
                new(AgentKind.Codex, H(13), H(15))
            ],
            Issues = [Fato(i7), Fato(i8), Fato(i9), Fato(i3)],
            Eventos =
            [
                Evento(i7, TipoDeEventoDeOrquestracao.ArtefatoValidado, new { situacao = "Aprovada" }, H(9, 30)),
                Evento(i7, TipoDeEventoDeOrquestracao.ArtefatoValidado, new { situacao = "Aprovada" }, H(10, 10)),
                Evento(i7, TipoDeEventoDeOrquestracao.ArtefatoValidado, new { situacao = "Reprovada" }, H(10, 11)),
                Evento(i7, TipoDeEventoDeOrquestracao.ArtefatoValidado, new { situacao = "Indisponivel" }, H(10, 12)),
                // A decisão do dono conta; a automática, pela autorização prévia, não.
                Evento(i7, TipoDeEventoDeOrquestracao.SolicitacaoResolvida, new { decisao = "Aprovado", autor = "telegram:1001" }, H(10, 30)),
                Evento(i7, TipoDeEventoDeOrquestracao.SolicitacaoResolvida,
                    new { decisao = "Aprovado", autor = "telegram:1001", autorizacaoPrevia = Guid.NewGuid().ToString("D") }, H(10, 31)),
                Evento(i7, TipoDeEventoDeOrquestracao.RodadaAdicionalConcedida, null, H(10, 35)),
                Evento(i7, TipoDeEventoDeOrquestracao.EscritaRetomada, null, H(14, 5))
            ],
            RevisoesPorExecucao = new Dictionary<Guid, int> { [i7.IdExecucao] = 2 },
            CorrecoesPorExecucao = new Dictionary<Guid, int> { [i7.IdExecucao] = 1 },
            Autorizacoes =
            [
                new("@app", TipoDeEventoDaAutorizacao.Proposta, false, H(11, 35)),
                new("@app", TipoDeEventoDaAutorizacao.Confirmada, true, H(11, 40)),
                new("@app", TipoDeEventoDaAutorizacao.Revogada, true, H(11, 40)),
                new("@app", TipoDeEventoDaAutorizacao.Pausada, false, H(12, 50))
            ]
        };
        return (fatos, i7, i9);
    }

    [Fact]
    public void NumerosConferemComASomaFeitaAMao()
    {
        var r = RelatorioDaEsteira.Calcular(Ledger().Fatos, H(10), H(14));

        Assert.Equal((4d, 0d, 0.5, 3.5), (r.HorasDoPeriodo, r.HorasSemMedicao, r.HorasIndisponiveis, r.HorasDisponiveis));
        Assert.Equal(H(8), r.MedidoDesde);
        var claude = r.Vagas.Single(v => v.Provedor == AgentKind.Claude);
        Assert.Equal(9.5, claude.HorasDisponiveis, 6);
        Assert.Equal(2.25, claude.HorasOcupadas, 6);
        Assert.Equal(3.0, claude.OciosoComTrabalho, 6);
        Assert.Equal(4.25, claude.OciosoSemTrabalho, 6);
        Assert.Equal([MotivoDaOciosidade.Credencial, MotivoDaOciosidade.Cota], claude.ComTrabalho.Select(h => h.Motivo));
        Assert.Equal(2.25, Horas(claude.ComTrabalho, MotivoDaOciosidade.Cota), 6);
        Assert.Equal(0.75, Horas(claude.ComTrabalho, MotivoDaOciosidade.Credencial), 6);
        Assert.Equal(3.25, Horas(claude.SemTrabalho, MotivoDaOciosidade.SemIssueElegivel), 6);
        Assert.Equal(1.0, Horas(claude.SemTrabalho, MotivoDaOciosidade.SemMotivoRegistrado), 6);
        Assert.Equal(2.25 / 9.5, claude.Ocupacao!.Value, 6);

        var codex = r.Vagas.Single(v => v.Provedor == AgentKind.Codex);
        Assert.Equal((3.5, 1.0, 0d), (Math.Round(codex.HorasDisponiveis, 6), Math.Round(codex.HorasOcupadas, 6), codex.OciosoComTrabalho));
        Assert.Empty(codex.ComTrabalho);
        Assert.Equal(2.0, Horas(codex.SemTrabalho, MotivoDaOciosidade.SemIssueElegivel), 6);
        Assert.Equal(0.5, Horas(codex.SemTrabalho, MotivoDaOciosidade.OutroProvedor), 6);
        // O número do aceite: só as vagas aptas ao trabalho elegível.
        Assert.Equal(3.0, r.OciosoComTrabalho, 6);
        // Tudo o que é disponível é ocupado ou ocioso, por um motivo só.
        foreach (var v in r.Vagas)
            Assert.Equal(v.HorasDisponiveis, v.HorasOcupadas + v.OciosoComTrabalho + v.OciosoSemTrabalho, 6);

        var app = r.Projetos.Single(p => p.Alias == "@app");
        Assert.Equal((1, 1, 1, 1, 1), (app.Assumidas, app.Entregues, app.Paradas, app.Encerradas, app.PrsComCiVerde));
        Assert.Equal((2, 1, 2d, 1d), (app.Revisoes, app.Correcoes, app.RevisoesPorEntregue, app.CorrecoesPorEntregue));
        Assert.Equal(new ValidacoesDoRelatorioDto(1, 1, 1), app.Validacoes);
        Assert.Equal([new(TipoDeRecuperacaoAutomatica.RodadaAdicional, 1), new(TipoDeRecuperacaoAutomatica.Reabertura, 1)],
            app.Recuperacoes);
        Assert.Equal(new IntervencoesDoRelatorioDto(1, 1, 1, 1), app.Intervencoes);
        Assert.Equal(4, app.Intervencoes.Total);
        var lib = r.Projetos.Single(p => p.Alias == "@lib");
        Assert.Equal((0, 0, 0, 1), (lib.Assumidas, lib.Entregues, lib.Paradas, lib.Encerradas));
        Assert.Equal(["@app", "@lib"], r.Projetos.Select(p => p.Alias));
        Assert.Null(r.Total.Alias);
        Assert.Equal((1, 1, 1, 2, 1), (r.Total.Assumidas, r.Total.Entregues, r.Total.Paradas, r.Total.Encerradas, r.Total.PrsComCiVerde));
        Assert.Equal(new IntervencoesDoRelatorioDto(1, 1, 1, 1), r.Total.Intervencoes);
    }

    [Fact]
    public void OMesmoLedgerDaOMesmoRelatorioEmQualquerOrdemEFuso()
    {
        var (fatos, _, _) = Ledger();
        var embaralhado = fatos with
        {
            Marcos = fatos.Marcos.Reverse().ToArray(), Sessoes = fatos.Sessoes.Reverse().ToArray(), Eventos = fatos.Eventos.Reverse().ToArray()
        };
        var fuso = TimeSpan.FromHours(-3);
        var a = JsonSerializer.Serialize(RelatorioDaEsteira.Calcular(fatos, H(10), H(14)));
        var b = JsonSerializer.Serialize(RelatorioDaEsteira.Calcular(embaralhado, H(10).ToOffset(fuso), H(14).ToOffset(fuso)));
        Assert.Equal(a, b);
    }

    [Fact]
    public void EstadoNoPeriodoENaoOAtual()
    {
        // Encerrada às 2h e reaberta pela esteira às 5h: no relatório de 1h–3h ela conta encerrada; no de 4h–6h, reaberta.
        var boot = Guid.NewGuid();
        var app = Autorizacao("@app");
        var issue = Issue(app, 5);
        var fatos = new FatosDoRelatorio
        {
            InicioDaMedicao = H(0),
            Marcos =
            [
                .. Vida(boot, H(0), H(6), false, (AgentKind.Claude, 1)),
                MarcoDaEsteira.Transicao(issue, null, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.Esteira, H(0, 30)),
                MarcoDaEsteira.Espera(issue, MotivoDaOciosidade.Vaga, null, H(1, 30)),
                MarcoDaEsteira.Transicao(issue, EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.Encerrada, OrigemDaTransicao.Esteira, H(2)),
                MarcoDaEsteira.Transicao(issue, EstadoDaIssueDaEsteira.Encerrada, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.Esteira, H(5))
            ],
            Issues = [Fato(issue)]
        };
        var cedo = RelatorioDaEsteira.Calcular(fatos, H(1), H(3));
        Assert.Equal((0, 1, 0), (cedo.Total.Assumidas, cedo.Total.Encerradas, cedo.Total.Recuperacoes.Count));
        // A espera vale enquanto a Issue está em andamento: depois de encerrada às 2h, a vaga ociosa não tem trabalho.
        var vaga = cedo.Vagas.Single(v => v.Provedor == AgentKind.Claude);
        Assert.Equal(0.5, Horas(vaga.ComTrabalho, MotivoDaOciosidade.Vaga), 6);
        Assert.Equal(1.5, Horas(vaga.SemTrabalho, MotivoDaOciosidade.SemMotivoRegistrado), 6);

        var tarde = RelatorioDaEsteira.Calcular(fatos, H(4), H(6));
        Assert.Equal(0, tarde.Total.Encerradas);
        Assert.Equal([new(TipoDeRecuperacaoAutomatica.Reabertura, 1)], tarde.Total.Recuperacoes);
        // Reaberta às 5h sem espera nova, a espera de antes do encerramento não volta a valer: a retomada exige evidência nova.
        var reaberta = tarde.Vagas.Single(v => v.Provedor == AgentKind.Claude);
        Assert.Equal(0d, reaberta.OciosoComTrabalho);
        Assert.Equal(2d, Horas(reaberta.SemTrabalho, MotivoDaOciosidade.SemMotivoRegistrado), 6);
        // Com a espera gravada de novo no andamento novo (5h30), ela vale dali em diante.
        var comEspera = RelatorioDaEsteira.Calcular(fatos with
        {
            Marcos = [.. fatos.Marcos, MarcoDaEsteira.Espera(issue, MotivoDaOciosidade.Vaga, null, H(5, 30))]
        }, H(4), H(6));
        Assert.Equal(0.5, Horas(comEspera.Vagas.Single(v => v.Provedor == AgentKind.Claude).ComTrabalho, MotivoDaOciosidade.Vaga), 6);

        // Retomada pelo dono e pela troca de autorização: a do dono é intervenção, a da troca já conta na própria troca.
        var retomadas = fatos with
        {
            Marcos =
            [
                .. fatos.Marcos,
                MarcoDaEsteira.Transicao(issue, EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.AguardandoPessoa, OrigemDaTransicao.Esteira, H(5, 10)),
                MarcoDaEsteira.Transicao(issue, EstadoDaIssueDaEsteira.AguardandoPessoa, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.Pessoa, H(5, 20)),
                MarcoDaEsteira.Transicao(issue, EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.AguardandoPessoa, OrigemDaTransicao.Esteira, H(5, 30)),
                MarcoDaEsteira.Transicao(issue, EstadoDaIssueDaEsteira.AguardandoPessoa, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.TrocaDeAutorizacao, H(5, 40)),
                MarcoDaEsteira.Transicao(issue, EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.AguardandoPessoa, OrigemDaTransicao.Esteira, H(5, 45)),
                MarcoDaEsteira.Transicao(issue, EstadoDaIssueDaEsteira.AguardandoPessoa, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.Esteira, H(5, 50))
            ]
        };
        var depois = RelatorioDaEsteira.Calcular(retomadas, H(4), H(6));
        Assert.Equal((1, 1), (depois.Total.Paradas, depois.Total.Intervencoes.Retomadas));
        Assert.Equal([new(TipoDeRecuperacaoAutomatica.Reabertura, 1), new(TipoDeRecuperacaoAutomatica.RetomadaAutomatica, 1)],
            depois.Total.Recuperacoes);
    }

    [Fact]
    public void ReinicioSemEncerramentoEhIndisponivelENuncaOcioso()
    {
        // O Worker caiu depois do sinal de 1h (sem marco de fim) e voltou às 2h: 1h03–2h é indisponível.
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        List<MarcoDaEsteira> marcos = [MarcoDaEsteira.Inicio(a, H(0)), MarcoDaEsteira.Capacidade(a, AgentKind.Claude, 1, H(0))];
        for (var t = H(0, 2); t <= H(1); t += RelatorioDaEsteira.IntervaloDaPresenca) marcos.Add(MarcoDaEsteira.Presenca(a, t));
        marcos.AddRange([MarcoDaEsteira.Inicio(b, H(2)), MarcoDaEsteira.Capacidade(b, AgentKind.Claude, 1, H(2)), MarcoDaEsteira.Fim(b, H(3))]);
        var r = RelatorioDaEsteira.Calcular(new FatosDoRelatorio { InicioDaMedicao = H(0), Marcos = marcos }, H(0), H(4));
        Assert.Equal(1.05 + 1, r.HorasDisponiveis, 6);
        Assert.Equal(0.95 + 1, r.HorasIndisponiveis, 6);
        var claude = r.Vagas.Single(v => v.Provedor == AgentKind.Claude);
        Assert.Equal(r.HorasDisponiveis, claude.HorasDisponiveis, 6);
        Assert.Equal(r.HorasDisponiveis, claude.OciosoSemTrabalho, 6);
        // O provedor sem capacidade gravada não tem vaga: nada disponível nem ocioso.
        Assert.Equal(0, r.Vagas.Single(v => v.Provedor == AgentKind.Codex).HorasDisponiveis);

        // Um Boot que começa antes do fim do anterior corta a folga do anterior: o tempo não conta duas vezes.
        var sobreposto = RelatorioDaEsteira.Calcular(new FatosDoRelatorio
        {
            InicioDaMedicao = H(0),
            Marcos =
            [
                MarcoDaEsteira.Inicio(a, H(0)), MarcoDaEsteira.Capacidade(a, AgentKind.Claude, 2, H(0)), MarcoDaEsteira.Presenca(a, H(1)),
                .. Vida(b, H(1, 1), H(2), true, (AgentKind.Claude, 1))
            ]
        }, H(0), H(2));
        Assert.Equal((2d, 0d), (Math.Round(sobreposto.HorasDisponiveis, 6), Math.Round(sobreposto.HorasIndisponiveis, 6)));
        // A capacidade de cada intervalo é a do Boot dele, não a atual aplicada ao passado.
        Assert.Equal(2 * (61 / 60d) + 59 / 60d, sobreposto.Vagas.Single(v => v.Provedor == AgentKind.Claude).HorasDisponiveis, 6);
    }

    [Fact]
    public void AntesDoPrimeiroMarcoNaoHaMedicao()
    {
        var boot = Guid.NewGuid();
        var issue = Issue(Autorizacao("@app"), 4);
        var fatos = new FatosDoRelatorio
        {
            InicioDaMedicao = H(2),
            Marcos =
            [
                MarcoDaEsteira.Inicio(boot, H(2)), MarcoDaEsteira.Capacidade(boot, AgentKind.Claude, 1, H(2)), MarcoDaEsteira.Fim(boot, H(3)),
                MarcoDaEsteira.Transicao(issue, null, EstadoDaIssueDaEsteira.EmAndamento, OrigemDaTransicao.Esteira, H(1))
            ],
            Sessoes = [new(AgentKind.Claude, H(0), H(1))],
            Issues = [Fato(issue)],
            Eventos = [Evento(issue, TipoDeEventoDeOrquestracao.ArtefatoValidado, new { situacao = "Aprovada" }, H(1))]
        };
        var r = RelatorioDaEsteira.Calcular(fatos, H(0), H(4));
        Assert.Equal((2d, 1d, 1d), (r.HorasSemMedicao, r.HorasDisponiveis, r.HorasIndisponiveis));
        Assert.Equal((0, 0), (r.Total.Assumidas, r.Total.Validacoes.Aprovadas));
        Assert.Equal(0, r.Vagas.Sum(v => v.HorasOcupadas));

        var vazio = RelatorioDaEsteira.Calcular(new FatosDoRelatorio(), H(0), H(4));
        Assert.Equal((4d, 0d, 0d, 0d), (vazio.HorasSemMedicao, vazio.HorasDisponiveis, vazio.HorasIndisponiveis, vazio.OciosoComTrabalho));
        Assert.Null(vazio.MedidoDesde);
        Assert.Empty(vazio.Projetos);
    }

    [Fact]
    public void EsperaDeUmProvedorNaoOciosaAVagaDoOutro()
    {
        var boot = Guid.NewGuid();
        var issue = Issue(Autorizacao("@app"), 6);
        var fatos = new FatosDoRelatorio
        {
            InicioDaMedicao = H(0),
            Marcos =
            [
                .. Vida(boot, H(0), H(2), true, (AgentKind.Claude, 1), (AgentKind.Codex, 1)),
                MarcoDaEsteira.Espera(issue, MotivoDaOciosidade.Vaga, AgentKind.Codex, H(0)),
                // A espera sem provedor (sessões do projeto, worktrees) vale para qualquer vaga.
                MarcoDaEsteira.Espera(issue, MotivoDaOciosidade.Disco, null, H(1))
            ]
        };
        var r = RelatorioDaEsteira.Calcular(fatos, H(0), H(2));
        var claude = r.Vagas.Single(v => v.Provedor == AgentKind.Claude);
        var codex = r.Vagas.Single(v => v.Provedor == AgentKind.Codex);
        Assert.Equal(1.0, Horas(codex.ComTrabalho, MotivoDaOciosidade.Vaga), 6);
        Assert.Equal(1.0, Horas(claude.SemTrabalho, MotivoDaOciosidade.OutroProvedor), 6);
        Assert.Equal(1.0, Horas(claude.ComTrabalho, MotivoDaOciosidade.Disco), 6);
        Assert.Equal(1.0, Horas(codex.ComTrabalho, MotivoDaOciosidade.Disco), 6);
        Assert.Equal(3.0, r.OciosoComTrabalho, 6);
    }

    [Fact]
    public void DatasDoPedidoViramUtc()
    {
        var brasilia = TimeZoneInfo.CreateCustomTimeZone("teste-03", TimeSpan.FromHours(-3), "teste-03", "teste-03");
        var (desde, ate) = RelatorioDaEsteiraAppService.Interpretar(["2026-12-20T10:00-03:00", "2026-12-21"], brasilia);
        Assert.Equal((H(13), TimeSpan.Zero), (desde!.Value, desde.Value.Offset));
        Assert.Equal((H(27), TimeSpan.Zero), (ate!.Value, ate.Value.Offset));
        Assert.Equal(H(10), RelatorioDaEsteiraAppService.Interpretar(["2026-12-20T10:00Z"], brasilia).Desde);
        Assert.Equal(H(8), RelatorioDaEsteiraAppService.Interpretar(["2026-12-20T10:00:00+02:00"]).Desde);
        Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), RelatorioDaEsteiraAppService.Interpretar([]));
        Assert.Throws<ArgumentException>(() => RelatorioDaEsteiraAppService.Interpretar(["ontem"]));
        Assert.Throws<ArgumentException>(() => RelatorioDaEsteiraAppService.Interpretar(["2026-12-20", "2026-12-21", "x"]));
    }

    [Fact]
    public async Task PeriodoChegaALeituraEmUtcComFimAteAgora()
    {
        var pedidos = new List<(DateTimeOffset Desde, DateTimeOffset Ate)>();
        var leitura = Falso<ILeituraDoRelatorioDaEsteira>.Criar((_, argumentos) =>
        {
            pedidos.Add(((DateTimeOffset)argumentos[0]!, (DateTimeOffset)argumentos[1]!));
            return Task.FromResult(new FatosDoRelatorio());
        });
        var servico = new RelatorioDaEsteiraAppService(leitura.Servico, new RelogioFixo(H(15)));
        var r = await servico.GerarAsync(H(10).ToOffset(TimeSpan.FromHours(-3)), H(20).ToOffset(TimeSpan.FromHours(5)));
        Assert.Equal((H(10), H(15)), pedidos[^1]);
        Assert.Equal((TimeSpan.Zero, TimeSpan.Zero), (pedidos[^1].Desde.Offset, pedidos[^1].Ate.Offset));
        Assert.Equal((TimeSpan.Zero, 5d), (r.Desde.Offset, r.HorasDoPeriodo));
        await servico.GerarAsync();
        Assert.Equal((H(15) - RelatorioDaEsteiraAppService.PeriodoPadrao, H(15)), pedidos[^1]);
        await Assert.ThrowsAsync<ArgumentException>(() => servico.GerarAsync(H(16)));
        await Assert.ThrowsAsync<ArgumentException>(() => servico.GerarAsync(H(15).AddDays(-32)));
        // As recusas acontecem antes de ler o banco.
        Assert.Equal(2, pedidos.Count);
    }

    [Fact]
    public void TextoEJsonTrazemSoNumerosEMotivos()
    {
        var r = RelatorioDaEsteira.Calcular(Ledger().Fatos, H(10), H(14));
        // O mesmo JSON que o Worker responde volta ao mesmo relatório.
        var dados = ProtocoloDaSupervisao.Dados(r);
        var lido = RelatorioDaEsteiraTexto.Ler(dados);
        Assert.Equal(JsonSerializer.Serialize(r), JsonSerializer.Serialize(lido));
        Assert.Equal(3.0, dados.GetProperty("ociosoComTrabalho").GetDouble(), 6);
        Assert.Equal(1, dados.GetProperty("total").GetProperty("entregues").GetInt32());

        var saida = new StringWriter();
        RelatorioDaEsteiraTexto.Escrever(lido, saida);
        var texto = saida.ToString();
        Assert.Contains("Relatório da esteira de 2026-12-20 10:00 a 2026-12-20 14:00 (UTC)", texto);
        Assert.Contains("Período 4,00 h: disponível 3,50 h, indisponível 0,50 h, sem medição 0,00 h.", texto);
        Assert.Contains("Ocioso com trabalho elegível: 3,00 h de vaga.", texto);
        Assert.Contains("  com trabalho: credencial 0,75 h, cota 2,25 h", texto);
        Assert.Contains("  sem trabalho: outro provedor 0,50 h, sem Issue elegível 2,00 h", texto);
        Assert.Contains("Recuperações automáticas: rodada adicional 1, reabertura 1", texto);
        Assert.Contains("Intervenções humanas: 4 (decisões 1, retomadas 1, trocas de autorização 1, ajustes de autorização 1).", texto);
        Assert.Matches(@"(?m)^@app\s+1\s+1\s+1\s+1\s+1\s+2,00\s+1,00\s+1/1/1$", texto);
        Assert.Matches(@"(?m)^total\s+1\s+1\s+1\s+2\s+1\s+2,00\s+1,00\s+1/1/1$", texto);

        var semMedicao = new StringWriter();
        RelatorioDaEsteiraTexto.Escrever(RelatorioDaEsteira.Calcular(new FatosDoRelatorio(), H(0), H(1)), semMedicao);
        Assert.Contains("Sem medição: a esteira ainda não gravou nenhum marco.", semMedicao.ToString());
    }

    // #478, revisão: das vagas livres, as reservadas para pessoas nunca atendem o trabalho da esteira. Claude com 2 vagas, 1 reservada.
    //  * 10h–11h: o contínuo ocupa uma; a outra é a reservada. A Issue espera vaga do Claude, mas nenhuma vaga livre pode atendê-la:
    //    ocupada 1 h, reserva para pessoas 1 h, ocioso com trabalho 0.
    //  * 11h–12h: nenhuma sessão: uma vaga apta, ociosa com trabalho (vaga) 1 h, e a reservada, reserva para pessoas 1 h.
    [Fact]
    public void VagaReservadaParaPessoasNaoEntraNoOciosoComTrabalho()
    {
        var boot = Guid.NewGuid();
        var issue = Issue(Autorizacao("@app"), 4);
        var fatos = new FatosDoRelatorio
        {
            InicioDaMedicao = H(10),
            Marcos =
            [
                .. Vida(boot, H(10), H(12), false), MarcoDaEsteira.Capacidade(boot, AgentKind.Claude, 2, H(10), reserva: 1),
                MarcoDaEsteira.Espera(issue, MotivoDaOciosidade.Vaga, AgentKind.Claude, H(10))
            ],
            Sessoes = [new(AgentKind.Claude, H(10), H(11))]
        };
        var claude = RelatorioDaEsteira.Calcular(fatos, H(10), H(12)).Vagas.Single(v => v.Provedor == AgentKind.Claude);
        Assert.Equal(4d, claude.HorasDisponiveis, 6);
        Assert.Equal(1d, claude.HorasOcupadas, 6);
        Assert.Equal(1d, claude.OciosoComTrabalho, 6);
        Assert.Equal(1d, Horas(claude.ComTrabalho, MotivoDaOciosidade.Vaga), 6);
        Assert.Equal(2d, Horas(claude.SemTrabalho, MotivoDaOciosidade.ReservaParaPessoas), 6);
        Assert.Equal(claude.HorasDisponiveis, claude.HorasOcupadas + claude.OciosoComTrabalho + claude.OciosoSemTrabalho, 6);
        Assert.Throws<ArgumentOutOfRangeException>(() => MarcoDaEsteira.Capacidade(boot, AgentKind.Claude, 1, H(10), reserva: 2));
    }

    // #478, revisão: a Issue refeita e entregue duas vezes no período é uma entregue; as médias usam a mesma unidade, com as revisões e
    // correções das duas vezes. #7 entregue duas vezes (uma revisão em cada, uma correção na segunda) e #8 uma vez (sem revisão), no
    // @app; #3 no @lib, uma vez, com duas revisões.
    [Fact]
    public void MediasPorEntregueUsamAMesmaUnidadeDasEntregues()
    {
        var app = Autorizacao("@app");
        var lib = Autorizacao("@lib");
        var (primeira, segunda, i8, i3) = (Issue(app, 7), Issue(app, 7), Issue(app, 8), Issue(lib, 3));
        MarcoDaEsteira Entregue(IssueDaEsteira i, DateTimeOffset quando) =>
            MarcoDaEsteira.Transicao(i, EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.Entregue, OrigemDaTransicao.Esteira, quando);
        var boot = Guid.NewGuid();
        var fatos = new FatosDoRelatorio
        {
            InicioDaMedicao = H(0),
            Marcos = [.. Vida(boot, H(0), H(6), true, (AgentKind.Claude, 1)), Entregue(primeira, H(1)), Entregue(segunda, H(3)),
                Entregue(i8, H(4)), Entregue(i3, H(5))],
            Issues = [Fato(primeira), Fato(segunda), Fato(i8), Fato(i3)],
            RevisoesPorExecucao = new Dictionary<Guid, int> { [primeira.IdExecucao] = 1, [segunda.IdExecucao] = 1, [i3.IdExecucao] = 2 },
            CorrecoesPorExecucao = new Dictionary<Guid, int> { [segunda.IdExecucao] = 1 }
        };
        var r = RelatorioDaEsteira.Calcular(fatos, H(0), H(6));
        var projeto = r.Projetos.Single(p => p.Alias == "@app");
        Assert.Equal((2, 2, 1), (projeto.Entregues, projeto.Revisoes, projeto.Correcoes));
        Assert.Equal((1d, 0.5d), (projeto.RevisoesPorEntregue!.Value, projeto.CorrecoesPorEntregue!.Value));
        Assert.Equal((3, 4, 1), (r.Total.Entregues, r.Total.Revisoes, r.Total.Correcoes));
        Assert.Equal(4 / 3d, r.Total.RevisoesPorEntregue!.Value, 6);
        Assert.Equal(1 / 3d, r.Total.CorrecoesPorEntregue!.Value, 6);
    }

    // #478, revisão: as causas da seleção sem candidata têm tempos separados no texto e no JSON.
    [Fact]
    public void CausasSemCandidataTemTemposSeparadosNoTextoENoJson()
    {
        var boot = Guid.NewGuid();
        var fatos = new FatosDoRelatorio
        {
            InicioDaMedicao = H(0),
            Marcos =
            [
                .. Vida(boot, H(0), H(3), true, (AgentKind.Codex, 1)),
                MarcoDaEsteira.Selecao("@app", null, MotivoDaOciosidade.DependenciaPendente, false, null, H(0)),
                MarcoDaEsteira.Selecao("@app", null, MotivoDaOciosidade.MarcacoesImpeditivas, false, null, H(1)),
                MarcoDaEsteira.Selecao("@app", null, MotivoDaOciosidade.SemAutorizacaoHumana, false, null, H(2))
            ]
        };
        var r = RelatorioDaEsteira.Calcular(fatos, H(0), H(3));
        var codex = r.Vagas.Single(v => v.Provedor == AgentKind.Codex);
        Assert.Equal([MotivoDaOciosidade.SemAutorizacaoHumana, MotivoDaOciosidade.MarcacoesImpeditivas, MotivoDaOciosidade.DependenciaPendente],
            codex.SemTrabalho.Select(h => h.Motivo));
        Assert.All(codex.SemTrabalho, h => Assert.Equal(1d, h.Horas, 6));
        var json = JsonSerializer.Serialize(ProtocoloDaSupervisao.Dados(r));
        Assert.Contains("DependenciaPendente", json);
        Assert.Contains("SemAutorizacaoHumana", json);
        var saida = new StringWriter();
        RelatorioDaEsteiraTexto.Escrever(RelatorioDaEsteiraTexto.Ler(ProtocoloDaSupervisao.Dados(r)), saida);
        Assert.Contains("  sem trabalho: sem autorização humana nas labels 1,00 h, labels não permitem 1,00 h, espera outra Issue 1,00 h",
            saida.ToString());
    }

    [Theory]
    [InlineData(0, 0, 0, 0, true, "24 h: 0 entregues · 0 paradas · ocioso c/ trab. 0,0 h · indisp. 0,0 h")]
    [InlineData(999, 999, 9999.94, 24, true, "24 h: 999 entregues · 999 paradas · ocioso c/ trab. 9999,9 h · indisp. 24,0 h")]
    [InlineData(3, 1, 2, 1, false, "24 h: sem medição")]
    public void ResumoCabeNumaLinha(int entregues, int paradas, double ocioso, double indisponivel, bool medido, string esperado)
    {
        var resumo = RelatorioDaEsteiraTexto.Resumo(entregues, paradas, ocioso, indisponivel, medido);
        Assert.Equal(esperado, resumo);
        Assert.True(resumo.Length <= 78, resumo);
    }

    private sealed class RelogioFixo(DateTimeOffset agora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => agora;
    }
}
