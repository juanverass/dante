using System.Reflection;
using Dante.Domain.Automacao;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #409 (AD-118): rotinas versionadas, gatilhos e cálculo puro da agenda. As mudanças de fuso usam America/New_York em
// 2027: o relógio pula de 02:00 para 03:00 em 14/03 (EST -05 → EDT -04) e volta de 02:00 para 01:00 em 07/11.
public sealed class RotinasDominioTests
{
    private const string NovaYork = "America/New_York";
    private const string SaoPaulo = "America/Sao_Paulo";
    private static readonly DayOfWeek[] TodosOsDias = Enum.GetValues<DayOfWeek>();
    private static readonly DayOfWeek[] DiasUteis =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
    internal static readonly Guid Projeto = Guid.Parse("8b0d3b8e-4a1f-4f53-9a55-3c1f8c6a2b10");
    internal static readonly Guid Equipe = Guid.Parse("1f6e2a7d-0c3b-4e8a-b1d2-5a9c7e4f3b21");

    internal static ConfiguracaoDaRotina Configuracao(GatilhoDaRotina? gatilho = null, int execucoesPorDia = 10,
        DateTimeOffset? validaAte = null, PoliticaDeAtraso atraso = PoliticaDeAtraso.Pular, string instrucoes = "Resuma as pendências.") =>
        new(Projeto, TipoDeDestinatario.Equipe, Equipe, new ModeloDaDemanda("Resumo diário", instrucoes),
            gatilho ?? GatilhoDaRotina.Agenda(SaoPaulo, DiasUteis, [new TimeOnly(8, 0), new TimeOnly(18, 30)]),
            new LimitesDaRotina(execucoesPorDia, 1, validaAte), atraso);

    private static DateTimeOffset Utc(int mes, int dia, int hora, int minuto, int ano = 2027) =>
        new(ano, mes, dia, hora, minuto, 0, TimeSpan.Zero);

    private static ConfiguracaoDaRotina Diaria(params TimeOnly[] horarios) =>
        Configuracao(GatilhoDaRotina.Agenda(NovaYork, TodosOsDias, horarios));

    [Fact]
    public void HorarioInexistenteNoSaltoUsaODeslocamentoDeAntesEDepoisVoltaAoNormal()
    {
        var rotina = Diaria(new TimeOnly(2, 30));
        // 02:30 de 14/03 não existe: lido em EST (-05), é 07:30Z, ou seja, 03:30 EDT.
        var noSalto = AgendaDaRotina.Proxima(rotina, Utc(3, 13, 12, 0));
        Assert.Equal(Utc(3, 14, 7, 30), noSalto);
        Assert.Equal(TimeSpan.FromHours(-4), TimeZoneInfo.ConvertTime(noSalto!.Value,
            TimeZoneInfo.FindSystemTimeZoneById(NovaYork)).Offset);
        // No dia seguinte, 02:30 EDT normal.
        Assert.Equal(Utc(3, 15, 6, 30), AgendaDaRotina.Proxima(rotina, noSalto.Value));
    }

    [Fact]
    public void HorarioRepetidoNaVoltaDoRelogioAconteceUmaVezSoNaPrimeira()
    {
        var rotina = Diaria(new TimeOnly(1, 30));
        // 01:30 de 07/11 acontece em EDT (05:30Z) e em EST (06:30Z): vale só a primeira.
        var primeira = AgendaDaRotina.Proxima(rotina, Utc(11, 6, 12, 0));
        Assert.Equal(Utc(11, 7, 5, 30), primeira);
        Assert.Equal(Utc(11, 8, 6, 30), AgendaDaRotina.Proxima(rotina, primeira!.Value));
        // Mesmo a partir de um instante entre as duas, a segunda não é ocorrência.
        Assert.Equal(Utc(11, 8, 6, 30), AgendaDaRotina.Proxima(rotina, Utc(11, 7, 6, 0)));
    }

    [Fact]
    public void SaltoQueAproximaHorariosAMenosDe5MinutosDescartaOSegundo()
    {
        // 01:58 EST (06:58Z) e 03:02 EDT (07:02Z) distam 64 minutos no relógio e 4 na realidade.
        var rotina = Diaria(new TimeOnly(1, 58), new TimeOnly(3, 2));
        Assert.Equal(Utc(3, 14, 6, 58), AgendaDaRotina.Proxima(rotina, Utc(3, 14, 0, 0)));
        Assert.Equal(Utc(3, 15, 5, 58), AgendaDaRotina.Proxima(rotina, Utc(3, 14, 6, 58)));
        // Fora da mudança, os dois horários acontecem.
        Assert.Equal(Utc(3, 15, 7, 2), AgendaDaRotina.Proxima(rotina, Utc(3, 15, 5, 58)));
    }

    [Fact]
    public void HorarioDescartadoNoSaltoNaoDescartaOSeguinte()
    {
        // Em 14/03, 02:00 e 02:05 (inexistentes, lidos em EST) e 03:02 EDT viram 07:00Z, 07:05Z e 07:02Z. Em ordem:
        // 07:00, 07:02 (a 2 minutos, descartada) e 07:05, que dista 5 minutos da última mantida e acontece.
        var rotina = Diaria(new TimeOnly(2, 0), new TimeOnly(2, 5), new TimeOnly(3, 2));
        Assert.Equal(Utc(3, 14, 7, 0), AgendaDaRotina.Proxima(rotina, Utc(3, 14, 0, 0)));
        Assert.Equal(Utc(3, 14, 7, 5), AgendaDaRotina.Proxima(rotina, Utc(3, 14, 7, 0)));
        Assert.Equal(Utc(3, 15, 6, 0), AgendaDaRotina.Proxima(rotina, Utc(3, 14, 7, 5)));
    }

    [Fact]
    public void HorarioDeslocadoQueCoincideComOutroViraUmaOcorrenciaSo()
    {
        // 02:30 inexistente cai em 03:30 EDT, o mesmo instante do horário 03:30.
        var rotina = Diaria(new TimeOnly(2, 30), new TimeOnly(3, 30));
        Assert.Equal(Utc(3, 14, 7, 30), AgendaDaRotina.Proxima(rotina, Utc(3, 14, 0, 0)));
        Assert.Equal(Utc(3, 15, 6, 30), AgendaDaRotina.Proxima(rotina, Utc(3, 14, 7, 30)));
    }

    [Fact]
    public void AgendaRespeitaDiasHorariosEOFuso()
    {
        // Dias úteis às 08:00 e 18:30 em São Paulo (-03, sem horário de verão). 17/12/2027 é sexta.
        var rotina = Configuracao();
        Assert.Equal(Utc(12, 17, 21, 30), AgendaDaRotina.Proxima(rotina, Utc(12, 17, 11, 0)));
        Assert.Equal(Utc(12, 20, 11, 0), AgendaDaRotina.Proxima(rotina, Utc(12, 17, 21, 30)));
        // Estritamente depois da referência.
        Assert.Equal(Utc(12, 20, 21, 30), AgendaDaRotina.Proxima(rotina, Utc(12, 20, 11, 0)));
    }

    [Fact]
    public void FimDaValidadeEExclusivoETerminaAAgenda()
    {
        var gatilho = GatilhoDaRotina.Agenda(NovaYork, TodosOsDias, [new TimeOnly(2, 30)]);
        Assert.Null(AgendaDaRotina.Proxima(Configuracao(gatilho, validaAte: Utc(3, 15, 6, 30)), Utc(3, 14, 7, 30)));
        Assert.Equal(Utc(3, 15, 6, 30),
            AgendaDaRotina.Proxima(Configuracao(gatilho, validaAte: Utc(3, 15, 6, 31)), Utc(3, 14, 7, 30)));
        Assert.Null(AgendaDaRotina.Proxima(Configuracao(gatilho, validaAte: Utc(1, 1, 0, 0)), Utc(3, 14, 7, 30)));
    }

    [Fact]
    public void ContinuoContaDoFimDaAnteriorDentroDaJanela()
    {
        var gatilho = GatilhoDaRotina.Continuo(30, SaoPaulo, DiasUteis, new TimeOnly(8, 0), new TimeOnly(18, 0));
        var rotina = Configuracao(gatilho);
        // Sexta 10:00 local (13:00Z): 10:30.
        Assert.Equal(Utc(12, 17, 13, 30), AgendaDaRotina.Proxima(rotina, Utc(12, 17, 13, 0)));
        // Sexta 17:45: 18:15 está fora da janela; abre segunda às 08:00.
        Assert.Equal(Utc(12, 20, 11, 0), AgendaDaRotina.Proxima(rotina, Utc(12, 17, 20, 45)));
        // Fim exclusivo: 17:30 + 30 = 18:00 já está fora.
        Assert.Equal(Utc(12, 20, 11, 0), AgendaDaRotina.Proxima(rotina, Utc(12, 17, 20, 30)));
        // Antes de abrir: espera a abertura.
        Assert.Equal(Utc(12, 20, 11, 0), AgendaDaRotina.Proxima(rotina, Utc(12, 20, 9, 0)));
    }

    [Fact]
    public void JanelaComFimMeiaNoiteVaiAteOFimDoDiaEAberturaInexistenteSegueARfc5545()
    {
        var ateMeiaNoite = Configuracao(GatilhoDaRotina.Continuo(15, SaoPaulo, [DayOfWeek.Friday], new TimeOnly(22, 0),
            TimeOnly.MinValue));
        // Sexta 23:40 local (02:40Z de sábado): 23:55 ainda está na janela.
        Assert.Equal(Utc(12, 18, 2, 55), AgendaDaRotina.Proxima(ateMeiaNoite, Utc(12, 18, 2, 40)));
        // Sexta 23:50: 00:05 de sábado está fora; a próxima sexta abre às 22:00.
        Assert.Equal(Utc(12, 25, 1, 0), AgendaDaRotina.Proxima(ateMeiaNoite, Utc(12, 18, 2, 50)));

        // Janela que abre às 02:30 em Nova York no domingo do salto abre às 03:30 EDT.
        var noSalto = Configuracao(GatilhoDaRotina.Continuo(60, NovaYork, [DayOfWeek.Sunday], new TimeOnly(2, 30),
            new TimeOnly(5, 0)));
        Assert.Equal(Utc(3, 14, 7, 30), AgendaDaRotina.Proxima(noSalto, Utc(3, 13, 12, 0)));
    }

    [Fact]
    public void JanelaQueOSaltoInverteNaoAbreNesseDia()
    {
        // Só domingo, 02:30–03:15 em Nova York. Em 14/03, 02:30 inexistente abre às 03:30 EDT (07:30Z), depois do
        // fechamento às 03:15 EDT (07:15Z): não há janela nesse dia; a próxima abre no domingo seguinte, 02:30 EDT.
        var rotina = Configuracao(GatilhoDaRotina.Continuo(5, NovaYork, [DayOfWeek.Sunday], new TimeOnly(2, 30),
            new TimeOnly(3, 15)));
        Assert.Equal(Utc(3, 21, 6, 30), AgendaDaRotina.Proxima(rotina, Utc(3, 14, 4, 55)));
        Assert.Equal(Utc(3, 21, 6, 30), AgendaDaRotina.Proxima(rotina, Utc(3, 14, 7, 10)));
        Assert.Equal(Utc(3, 21, 6, 30), AgendaDaRotina.Proxima(rotina, Utc(3, 13, 12, 0)));
        // No domingo anterior, a janela é normal (02:30 EST = 07:30Z).
        Assert.Equal(Utc(3, 7, 7, 30), AgendaDaRotina.Proxima(rotina, Utc(3, 7, 4, 55)));
    }

    [Fact]
    public void AgendaMaisFrequenteQue5MinutosERecusada()
    {
        var curta = Assert.Throws<ArgumentException>(() =>
            GatilhoDaRotina.Agenda(SaoPaulo, DiasUteis, [new TimeOnly(8, 0), new TimeOnly(8, 4)]));
        Assert.Contains("mais frequente que 5 minutos", curta.Message);
        // Na virada para um dia também escolhido.
        Assert.Throws<ArgumentException>(() =>
            GatilhoDaRotina.Agenda(SaoPaulo, [DayOfWeek.Monday, DayOfWeek.Tuesday], [new TimeOnly(0, 2), new TimeOnly(23, 58)]));
        Assert.Throws<ArgumentException>(() =>
            GatilhoDaRotina.Agenda(SaoPaulo, [DayOfWeek.Saturday, DayOfWeek.Sunday], [new TimeOnly(0, 1), new TimeOnly(23, 59)]));
        // Sem dia seguinte escolhido, a virada não conta; exatamente 5 minutos é aceito.
        Assert.Equal(2, GatilhoDaRotina.Agenda(SaoPaulo, [DayOfWeek.Monday, DayOfWeek.Wednesday],
            [new TimeOnly(0, 2), new TimeOnly(23, 58)]).Horarios.Count);
        Assert.Equal(2, GatilhoDaRotina.Agenda(SaoPaulo, DiasUteis, [new TimeOnly(8, 0), new TimeOnly(8, 5)]).Horarios.Count);
        // O contínuo também: intervalo mínimo de 5 minutos.
        Assert.Throws<ArgumentException>(() =>
            GatilhoDaRotina.Continuo(4, SaoPaulo, DiasUteis, new TimeOnly(8, 0), new TimeOnly(18, 0)));
        Assert.Equal(5, GatilhoDaRotina.Continuo(5, SaoPaulo, DiasUteis, new TimeOnly(8, 0), new TimeOnly(18, 0)).IntervaloEmMinutos);
    }

    [Fact]
    public void GatilhoRecusaEventoFusoNaoIanaEFormaInvalida()
    {
        Assert.Throws<ArgumentException>(() => new GatilhoDaRotina(TipoDeGatilho.Evento, SaoPaulo, DiasUteis));
        foreach (var fuso in new[] { "", "Marte/Olimpo", "E. South America Standard Time", "america/sao_paulo" })
            Assert.Throws<ArgumentException>(() => GatilhoDaRotina.Agenda(fuso, DiasUteis, [new TimeOnly(8, 0)]));
        Assert.Equal(SaoPaulo, GatilhoDaRotina.Agenda($" {SaoPaulo} ", DiasUteis, [new TimeOnly(8, 0)]).Fuso);
        // Segundos, horário repetido, nenhum dia, nenhum horário.
        Assert.Throws<ArgumentException>(() => GatilhoDaRotina.Agenda(SaoPaulo, DiasUteis, [new TimeOnly(8, 0, 30)]));
        Assert.Throws<ArgumentException>(() => GatilhoDaRotina.Agenda(SaoPaulo, DiasUteis, [new TimeOnly(8, 0), new TimeOnly(8, 0)]));
        Assert.Throws<ArgumentException>(() => GatilhoDaRotina.Agenda(SaoPaulo, [], [new TimeOnly(8, 0)]));
        Assert.Throws<ArgumentException>(() => GatilhoDaRotina.Agenda(SaoPaulo, DiasUteis, []));
        // Janela que não termina depois de começar, intervalo acima de 7 dias, agenda com intervalo.
        Assert.Throws<ArgumentException>(() =>
            GatilhoDaRotina.Continuo(30, SaoPaulo, DiasUteis, new TimeOnly(18, 0), new TimeOnly(8, 0)));
        Assert.Throws<ArgumentException>(() =>
            GatilhoDaRotina.Continuo(7 * 24 * 60 + 1, SaoPaulo, DiasUteis, new TimeOnly(8, 0), new TimeOnly(18, 0)));
        Assert.Throws<ArgumentException>(() =>
            new GatilhoDaRotina(TipoDeGatilho.Agenda, SaoPaulo, DiasUteis, [new TimeOnly(8, 0)], intervaloEmMinutos: 30));
    }

    [Fact]
    public void ConfiguracaoValidaLimitesEDestino()
    {
        Assert.Throws<ArgumentException>(() => new ConfiguracaoDaRotina(Guid.Empty, TipoDeDestinatario.Agente, Equipe,
            new ModeloDaDemanda("t", "i"), Configuracao().Gatilho, new LimitesDaRotina(2, 1), PoliticaDeAtraso.Pular));
        Assert.Throws<ArgumentException>(() => new ConfiguracaoDaRotina(Projeto, TipoDeDestinatario.Agente, Guid.Empty,
            new ModeloDaDemanda("t", "i"), Configuracao().Gatilho, new LimitesDaRotina(2, 1), PoliticaDeAtraso.Pular));
        // A agenda tem 2 horários por dia: limite diário 1 é contradição.
        Assert.Throws<ArgumentException>(() => Configuracao(execucoesPorDia: 1));
        Assert.Throws<ArgumentException>(() => Configuracao(execucoesPorDia: ConfiguracaoDaRotina.MaximoDeExecucoesPorDia + 1));
        Assert.Throws<ArgumentException>(() => new ConfiguracaoDaRotina(Projeto, TipoDeDestinatario.Agente, Equipe,
            new ModeloDaDemanda("t", "i"), Configuracao().Gatilho, new LimitesDaRotina(2, 0), PoliticaDeAtraso.Pular));
        Assert.Throws<ArgumentException>(() => Configuracao(instrucoes: "  "));
        Assert.Throws<ArgumentException>(() => new ConfiguracaoDaRotina(Projeto, TipoDeDestinatario.Agente, Equipe,
            new ModeloDaDemanda("duas\nlinhas", "i"), Configuracao().Gatilho, new LimitesDaRotina(2, 1), PoliticaDeAtraso.Pular));
    }

    [Fact]
    public void HashIndependeDaOrdemDeEntradaEOJsonGravadoReconstroiAMesmaConfiguracao()
    {
        var a = Configuracao(GatilhoDaRotina.Agenda(SaoPaulo, [DayOfWeek.Friday, DayOfWeek.Monday],
            [new TimeOnly(18, 30), new TimeOnly(8, 0)]), validaAte: new DateTimeOffset(2028, 1, 1, 0, 0, 0, 500, TimeSpan.FromHours(-3)));
        var b = Configuracao(GatilhoDaRotina.Agenda(SaoPaulo, [DayOfWeek.Monday, DayOfWeek.Friday],
            [new TimeOnly(8, 0), new TimeOnly(18, 30)]), validaAte: Utc(1, 1, 3, 0, ano: 2028));
        Assert.Equal(a.Hash(), b.Hash());
        Assert.Matches("^[0-9a-f]{64}$", a.Hash());
        Assert.Contains("\"validaAte\":\"2028-01-01T03:00:00Z\"", a.JsonCanonico());
        var lida = ConfiguracaoDaRotina.Ler(a.JsonCanonico());
        Assert.Equal(a.JsonCanonico(), lida.JsonCanonico());
        var continuo = Configuracao(GatilhoDaRotina.Continuo(45, NovaYork, DiasUteis, new TimeOnly(9, 0), TimeOnly.MinValue),
            atraso: PoliticaDeAtraso.ExecutarUmaVez);
        Assert.Equal(continuo.Hash(), ConfiguracaoDaRotina.Ler(continuo.JsonCanonico()).Hash());
        Assert.Contains("\"fimDaJanela\":\"00:00\"", continuo.JsonCanonico());
        // Qualquer mudança muda o hash.
        Assert.NotEqual(a.Hash(), Configuracao(a.Gatilho, validaAte: a.Limites.ValidaAte, atraso: PoliticaDeAtraso.ExecutarUmaVez).Hash());
        // O tipo evento continua recusado também na leitura.
        Assert.Throws<ArgumentException>(() => ConfiguracaoDaRotina.Ler(a.JsonCanonico().Replace("\"tipo\":\"Agenda\"", "\"tipo\":\"Evento\"")));
    }

    [Fact]
    public void PoliticaDeAtrasoPulaOuExecutaUmaVezSo()
    {
        var gatilho = GatilhoDaRotina.Agenda(SaoPaulo, TodosOsDias, [new TimeOnly(8, 0), new TimeOnly(18, 30)]);
        var prevista = Utc(12, 17, 11, 0);
        var pular = Configuracao(gatilho);
        var umaVez = Configuracao(gatilho, atraso: PoliticaDeAtraso.ExecutarUmaVez);
        // Antes da hora, nada; dentro da tolerância, dispara.
        Assert.Equal(new DecisaoDaOcorrencia(false, prevista), AgendaDaRotina.Decidir(pular, prevista, prevista.AddMinutes(-1)));
        Assert.Equal(new DecisaoDaOcorrencia(true, Utc(12, 17, 21, 30)),
            AgendaDaRotina.Decidir(pular, prevista, prevista + AgendaDaRotina.ToleranciaDeAtraso));
        // Dois dias perdidos: pular descarta tudo; executar uma vez dispara uma única vez e segue a agenda.
        var agora = Utc(12, 19, 12, 0);
        Assert.Equal(new DecisaoDaOcorrencia(false, Utc(12, 19, 21, 30)), AgendaDaRotina.Decidir(pular, prevista, agora));
        Assert.Equal(new DecisaoDaOcorrencia(true, Utc(12, 19, 21, 30)), AgendaDaRotina.Decidir(umaVez, prevista, agora));
        // Validade encerrada: nada, nunca mais.
        var vencida = Configuracao(gatilho, validaAte: Utc(12, 18, 0, 0), atraso: PoliticaDeAtraso.ExecutarUmaVez);
        Assert.Equal(new DecisaoDaOcorrencia(false, null, Encerrada: true), AgendaDaRotina.Decidir(vencida, prevista, agora));
        // A última ocorrência antes do fim dispara e encerra.
        Assert.Equal(new DecisaoDaOcorrencia(true, null, Encerrada: true),
            AgendaDaRotina.Decidir(Configuracao(gatilho, validaAte: Utc(12, 17, 12, 0)), prevista, prevista));
    }

    [Fact]
    public void AtrasoNoContinuoRespeitaAJanela()
    {
        var gatilho = GatilhoDaRotina.Continuo(30, SaoPaulo, DiasUteis, new TimeOnly(8, 0), new TimeOnly(18, 0));
        var pular = Configuracao(gatilho);
        var umaVez = Configuracao(gatilho, atraso: PoliticaDeAtraso.ExecutarUmaVez);
        var prevista = Utc(12, 17, 13, 0);
        // Pontual: dispara; a próxima depende do fim desta.
        Assert.Equal(new DecisaoDaOcorrencia(true, null), AgendaDaRotina.Decidir(umaVez, prevista, prevista));
        // Atrasada dentro da janela (sexta 14:00 local).
        var naJanela = Utc(12, 17, 17, 0);
        Assert.Equal(new DecisaoDaOcorrencia(true, null), AgendaDaRotina.Decidir(umaVez, prevista, naJanela));
        Assert.Equal(new DecisaoDaOcorrencia(false, Utc(12, 17, 17, 30)), AgendaDaRotina.Decidir(pular, prevista, naJanela));
        // Atrasada fora da janela (sábado): espera a abertura de segunda.
        var foraDaJanela = Utc(12, 18, 15, 0);
        Assert.Equal(new DecisaoDaOcorrencia(false, Utc(12, 20, 11, 0)), AgendaDaRotina.Decidir(umaVez, prevista, foraDaJanela));
        Assert.Equal(new DecisaoDaOcorrencia(false, Utc(12, 20, 11, 0)), AgendaDaRotina.Decidir(pular, prevista, foraDaJanela));
    }

    [Fact]
    public void ToleranciaNoContinuoNaoDisparaDepoisDoFimDaJanela()
    {
        var gatilho = GatilhoDaRotina.Continuo(30, SaoPaulo, DiasUteis, new TimeOnly(8, 0), new TimeOnly(18, 0));
        // Prevista sexta 17:59:30 local (20:59:30Z), dentro da janela [08:00, 18:00).
        var prevista = Utc(12, 17, 20, 59).AddSeconds(30);
        foreach (var politica in new[] { PoliticaDeAtraso.Pular, PoliticaDeAtraso.ExecutarUmaVez })
        {
            var rotina = Configuracao(gatilho, atraso: politica);
            // 17:59:59 ainda está na janela: dispara.
            Assert.Equal(new DecisaoDaOcorrencia(true, null),
                AgendaDaRotina.Decidir(rotina, prevista, Utc(12, 17, 20, 59).AddSeconds(59)));
            // 18:00 é o fim exclusivo: mesmo dentro da tolerância, não dispara e espera a abertura de segunda.
            Assert.Equal(new DecisaoDaOcorrencia(false, Utc(12, 20, 11, 0)),
                AgendaDaRotina.Decidir(rotina, prevista, Utc(12, 17, 21, 0)));
        }
    }

    [Fact]
    public void EditarCriaVersaoQueSoValeDepoisDeAtivadaPeloHash()
    {
        var inicio = Utc(12, 1, 12, 0);
        var rotina = new Rotina("resumo-diario", 7, inicio);
        var v1 = rotina.NovaVersao(Configuracao(), 7, inicio);
        Assert.Equal((EstadoDaRotina.Inativa, false, (int?)null), (rotina.Estado, rotina.Disparavel, rotina.NumeroDaVersaoAtiva));
        Assert.Throws<InvalidOperationException>(() => rotina.Ativar(v1, new string('0', 64), 8, inicio));
        Assert.Throws<InvalidOperationException>(() => rotina.Ativar(v1, v1.HashDaConfiguracao[..11], 8, inicio));
        var decisao = rotina.Ativar(v1, v1.HashDaConfiguracao[..12].ToUpperInvariant(), 8, inicio);
        Assert.Equal((v1.Id, v1.HashDaConfiguracao, 8L), (decisao.IdVersaoDaRotina, decisao.HashAprovado, decisao.IdDoAutor));
        Assert.Equal((EstadoDaRotina.Ativa, true, (int?)1), (rotina.Estado, rotina.Disparavel, rotina.NumeroDaVersaoAtiva));
        Assert.Throws<InvalidOperationException>(() => rotina.Ativar(v1, v1.HashDaConfiguracao, 8, inicio));

        // Editar: v2 criada, a ativa continua a v1 até nova decisão.
        var v2 = rotina.NovaVersao(Configuracao(atraso: PoliticaDeAtraso.ExecutarUmaVez), 7, inicio.AddHours(1));
        Assert.NotEqual(v1.HashDaConfiguracao, v2.HashDaConfiguracao);
        Assert.Equal((2, (int?)1, v1.Id), (rotina.NumeroDaVersaoAtual, rotina.NumeroDaVersaoAtiva, rotina.IdVersaoAtiva));
        rotina.Ativar(v2, v2.HashDaConfiguracao, 8, inicio.AddHours(2));
        Assert.Equal(v2.Id, rotina.IdVersaoAtiva);

        // Versão de outra rotina e versão adulterada nunca são ativadas.
        var outra = new Rotina("outra", 7, inicio);
        var daOutra = outra.NovaVersao(Configuracao(), 7, inicio);
        Assert.Throws<InvalidOperationException>(() => rotina.Ativar(daOutra, daOutra.HashDaConfiguracao, 8, inicio));
        var adulterada = rotina.NovaVersao(Configuracao(execucoesPorDia: 3), 7, inicio);
        typeof(VersaoDaRotina).GetProperty(nameof(VersaoDaRotina.Configuracao))!
            .SetValue(adulterada, adulterada.Configuracao.Replace("\"titulo\":\"Resumo", "\"titulo\":\"Outro"));
        Assert.Contains("\"titulo\":\"Outro", adulterada.Configuracao);
        Assert.False(adulterada.Integra);
        Assert.Throws<InvalidOperationException>(() => rotina.Ativar(adulterada, adulterada.HashDaConfiguracao, 8, inicio));
    }

    [Fact]
    public void VersaoComValidadeEncerradaNaoEAtivada()
    {
        var rotina = new Rotina("expira", 1, Utc(12, 1, 0, 0));
        var versao = rotina.NovaVersao(Configuracao(validaAte: Utc(12, 2, 0, 0)), 1, Utc(12, 1, 0, 0));
        Assert.Throws<InvalidOperationException>(() => rotina.Ativar(versao, versao.HashDaConfiguracao, 1, Utc(12, 2, 0, 0)));
        rotina.Ativar(versao, versao.HashDaConfiguracao, 1, Utc(12, 1, 23, 59));
        Assert.True(rotina.Disparavel);
    }

    [Fact]
    public void PausarRetomarEArquivar()
    {
        var quando = Utc(12, 1, 0, 0);
        var rotina = new Rotina("ciclo", 1, quando);
        var v1 = rotina.NovaVersao(Configuracao(), 1, quando);
        // Sem versão ativa, não há o que pausar.
        Assert.Throws<TransicaoInvalidaException>(() => rotina.Pausar(quando));
        rotina.Ativar(v1, v1.HashDaConfiguracao, 1, quando);
        rotina.Pausar(quando);
        Assert.Equal((EstadoDaRotina.Pausada, false), (rotina.Estado, rotina.Disparavel));
        Assert.Throws<TransicaoInvalidaException>(() => rotina.Pausar(quando));
        // Trocar a versão de uma rotina pausada não a retoma.
        var v2 = rotina.NovaVersao(Configuracao(execucoesPorDia: 4), 1, quando);
        rotina.Ativar(v2, v2.HashDaConfiguracao, 1, quando);
        Assert.Equal(EstadoDaRotina.Pausada, rotina.Estado);
        rotina.Retomar(quando);
        Assert.Equal((EstadoDaRotina.Ativa, true), (rotina.Estado, rotina.Disparavel));
        Assert.Throws<TransicaoInvalidaException>(() => rotina.Retomar(quando));
        rotina.Arquivar(quando);
        Assert.False(rotina.Disparavel);
        Assert.Throws<TransicaoInvalidaException>(() => rotina.Arquivar(quando));
        Assert.Throws<TransicaoInvalidaException>(() => rotina.Retomar(quando));
        Assert.Throws<InvalidOperationException>(() => rotina.NovaVersao(Configuracao(), 1, quando));
        Assert.Throws<InvalidOperationException>(() => rotina.Ativar(v1, v1.HashDaConfiguracao, 1, quando));
        // Uma rotina nunca ativada também pode ser arquivada.
        var nunca = new Rotina("nunca", 1, quando);
        nunca.Arquivar(quando);
        Assert.Equal(EstadoDaRotina.Arquivada, nunca.Estado);
        Assert.Throws<ArgumentException>(() => new Rotina("Maiuscula", 1, quando));
        Assert.Throws<ArgumentException>(() => new Rotina("x", 1, quando));
    }

    [Fact]
    public void ConfiguracaoDaVersaoNaoTemSetterPublico() =>
        Assert.All(typeof(VersaoDaRotina).GetProperties(BindingFlags.Public | BindingFlags.Instance),
            propriedade => Assert.False(propriedade.SetMethod?.IsPublic ?? false, propriedade.Name));
}
