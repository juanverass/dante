using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Tests;

// #344: continuidade por cota, sem banco. A decisão é pura e igual para qualquer provider: os papéis "claude" e
// "codex" aqui são só nomes de papel (a política nunca fixa provider a papel).
public sealed class ContinuidadePorCotaDominioTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly PoliticaDeContinuidade ClaudePrimeiro = PoliticaDeContinuidade.Normalizar(new(["impl-claude", "impl-codex"]));
    private static readonly PoliticaDeContinuidade CodexPrimeiro = PoliticaDeContinuidade.Normalizar(new(["impl-codex", "impl-claude"]));

    private static LeituraDeCota Leitura(decimal sessao, decimal semana = 10, DateTimeOffset? resetDaSessao = null,
        DateTimeOffset? resetDaSemana = null) =>
        LeituraDeCota.Avaliar([new JanelaDeCota("sessão", sessao, resetDaSessao ?? Agora.AddHours(2)),
            new JanelaDeCota("semana", semana, resetDaSemana ?? Agora.AddDays(3))], [], Agora, Agora, 98);

    private static CandidatoDaContinuidade C(string papel, LeituraDeCota leitura, string? recusa = null,
        DateTimeOffset? saturadoAte = null, bool saiu = false) => new(papel, recusa, leitura, saturadoAte, saiu);

    [Fact]
    public void ClaudeNoLimiarTransfereParaCodex()
    {
        var decisao = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-claude", 0,
            [C("impl-claude", Leitura(98)), C("impl-codex", Leitura(40))], Agora);
        Assert.Equal((TipoDeDecisaoDeContinuidade.Transferir, "impl-codex", "impl-claude"), (decisao.Tipo, decisao.Papel, decisao.De));
    }

    [Fact]
    public void CodexNoLimiarTransfereParaClaude()
    {
        var decisao = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-codex", 1,
            [C("impl-claude", Leitura(30)), C("impl-codex", Leitura(20, semana: 99))], Agora);
        Assert.Equal((TipoDeDecisaoDeContinuidade.Transferir, "impl-claude", "impl-codex"), (decisao.Tipo, decisao.Papel, decisao.De));
    }

    [Fact]
    public void InicioSegueAOrdemConfiguradaEPulaQuemEstaNoLimiar()
    {
        Assert.Equal("impl-claude", DecisaoDeContinuidade.Decidir(ClaudePrimeiro, null, 0,
            [C("impl-claude", Leitura(10)), C("impl-codex", Leitura(10))], Agora).Papel);
        Assert.Equal("impl-codex", DecisaoDeContinuidade.Decidir(CodexPrimeiro, null, 0,
            [C("impl-codex", Leitura(10)), C("impl-claude", Leitura(10))], Agora).Papel);
        var inicio = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, null, 0,
            [C("impl-claude", Leitura(99)), C("impl-codex", Leitura(10))], Agora);
        // Começar com o segundo não é troca: nada havia sido escrito.
        Assert.Equal((TipoDeDecisaoDeContinuidade.Executar, "impl-codex"), (inicio.Tipo, inicio.Papel));
    }

    [Fact]
    public void AmbosNoLimiarAguardamOResetMaisProximoInformado()
    {
        var decisao = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-claude", 0,
            [C("impl-claude", Leitura(99, resetDaSessao: Agora.AddMinutes(90))), C("impl-codex", Leitura(98, resetDaSessao: Agora.AddMinutes(30)))],
            Agora);
        Assert.Equal(TipoDeDecisaoDeContinuidade.Aguardar, decisao.Tipo);
        Assert.Equal(Agora.AddMinutes(30), decisao.AguardarAte);
        Assert.Null(decisao.Papel);
    }

    [Fact]
    public void ResetDistanteOuDesconhecidoReconsultaSemPassarDaEsperaMaxima()
    {
        var semanal = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-claude", 0,
            [C("impl-claude", Leitura(10, semana: 100, resetDaSemana: Agora.AddDays(4))),
             C("impl-codex", Leitura(10, semana: 100, resetDaSemana: Agora.AddDays(5)))], Agora);
        Assert.Equal(Agora + DecisaoDeContinuidade.EsperaMaxima, semanal.AguardarAte);
        var desconhecido = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-claude", 0,
            [C("impl-claude", LeituraDeCota.Indisponivel("Timeout")), C("impl-codex", LeituraDeCota.Indisponivel("Failed"))], Agora);
        Assert.Equal(Agora.AddMinutes(ClaudePrimeiro.ReconsultaEmMinutos), desconhecido.AguardarAte);
    }

    [Fact]
    public void RecuperacaoRetomaPelaOrdemEOAtivoQueSeRecuperaContinua()
    {
        // Pausado com claude ativo: claude recuperou primeiro → continua com ele, sem troca.
        var claude = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-claude", 0,
            [C("impl-claude", Leitura(5)), C("impl-codex", Leitura(99))], Agora);
        Assert.Equal((TipoDeDecisaoDeContinuidade.Executar, "impl-claude"), (claude.Tipo, claude.Papel));
        // Só codex recuperou → troca para ele.
        var codex = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-claude", 0,
            [C("impl-claude", Leitura(99)), C("impl-codex", Leitura(5))], Agora);
        Assert.Equal((TipoDeDecisaoDeContinuidade.Transferir, "impl-codex"), (codex.Tipo, codex.Papel));
    }

    [Fact]
    public void SemPingPongOAtivoElegivelContinuaMesmoComOPreferidoRecuperado()
    {
        var decisao = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-codex", 1,
            [C("impl-claude", Leitura(3), saiu: true), C("impl-codex", Leitura(60))], Agora);
        Assert.Equal((TipoDeDecisaoDeContinuidade.Executar, "impl-codex"), (decisao.Tipo, decisao.Papel));
    }

    [Fact]
    public void HistereseImpedeVoltarLogoAbaixoDoLimiar()
    {
        // Codex saturou; claude saiu por cota e está em 95% (< 98, mas acima do retorno de 93%): ninguém elegível.
        var decisao = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-codex", 1,
            [C("impl-claude", Leitura(95), saiu: true), C("impl-codex", Leitura(99))], Agora);
        Assert.Equal(TipoDeDecisaoDeContinuidade.Aguardar, decisao.Tipo);
        var abaixo = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-codex", 1,
            [C("impl-claude", Leitura(93), saiu: true), C("impl-codex", Leitura(99))], Agora);
        Assert.Equal((TipoDeDecisaoDeContinuidade.Transferir, "impl-claude"), (abaixo.Tipo, abaixo.Papel));
    }

    [Fact]
    public void TrocasEsgotadasBloqueiamEmVezDeAlternarSemFim()
    {
        var politica = PoliticaDeContinuidade.Normalizar(new(["impl-claude", "impl-codex"], MaximoDeTrocas: 2));
        var decisao = DecisaoDeContinuidade.Decidir(politica, "impl-claude", 2,
            [C("impl-claude", Leitura(99)), C("impl-codex", Leitura(10))], Agora);
        Assert.Equal(TipoDeDecisaoDeContinuidade.Bloquear, decisao.Tipo);
        Assert.Contains("limite de 2 troca(s)", decisao.Motivo);
    }

    [Fact]
    public void ErroRealDeLimiteValeMaisQueALeituraDivergente()
    {
        var decisao = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-claude", 0,
            [C("impl-claude", Leitura(40), saturadoAte: Agora.AddMinutes(20)), C("impl-codex", Leitura(10))], Agora);
        Assert.Equal((TipoDeDecisaoDeContinuidade.Transferir, "impl-codex"), (decisao.Tipo, decisao.Papel));
        // Saturação vencida volta a valer a leitura.
        Assert.Equal(TipoDeDecisaoDeContinuidade.Executar, DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-claude", 0,
            [C("impl-claude", Leitura(40), saturadoAte: Agora.AddMinutes(-1)), C("impl-codex", Leitura(10))], Agora).Tipo);
    }

    [Fact]
    public void DestinatarioSemCapacidadeOuSandboxNaoRecebeEscrita()
    {
        var decisao = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-codex", 0,
            [C("impl-claude", Leitura(1), recusa: "escrita do Claude não autorizada pelo host"), C("impl-codex", Leitura(99))], Agora);
        Assert.Equal(TipoDeDecisaoDeContinuidade.Aguardar, decisao.Tipo);
        Assert.Contains("não autorizada", decisao.Motivo);
        var nenhum = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, null, 0,
            [C("impl-claude", Leitura(1), recusa: "sem sandbox"), C("impl-codex", Leitura(1), recusa: "sem escrita")], Agora);
        Assert.Equal(TipoDeDecisaoDeContinuidade.SemCandidato, nenhum.Tipo);
    }

    [Fact]
    public void LeituraIndisponivelAntigaOuComResetVencidoNuncaAutoriza()
    {
        Assert.Equal(SituacaoDaCota.Indeterminada, LeituraDeCota.Avaliar([new JanelaDeCota("sessão", 10, null)], ["semana"],
            Agora, Agora, 98).Situacao);
        Assert.Equal(SituacaoDaCota.Indeterminada, LeituraDeCota.Avaliar([new JanelaDeCota("sessão", 10, null)], [],
            Agora.AddMinutes(-10), Agora, 98).Situacao);
        Assert.Equal(SituacaoDaCota.Indeterminada, LeituraDeCota.Avaliar([new JanelaDeCota("sessão", 99, Agora.AddMinutes(-1))], [],
            Agora, Agora, 98).Situacao);
        Assert.Equal(SituacaoDaCota.Indeterminada, LeituraDeCota.Avaliar([], [], Agora, Agora, 98).Situacao);
        // Reset parcial: a sessão reiniciou, a semana continua no limiar → saturado até o reset da semana.
        var parcial = LeituraDeCota.Avaliar([new JanelaDeCota("sessão", 1, Agora.AddHours(5)),
            new JanelaDeCota("semana", 98, Agora.AddDays(2))], [], Agora, Agora, 98);
        Assert.Equal((SituacaoDaCota.Saturada, Agora.AddDays(2)), (parcial.Situacao, parcial.LiberaEm));
        // Janela adicional (outra) também é relevante.
        Assert.Equal(SituacaoDaCota.Saturada, LeituraDeCota.Avaliar([new JanelaDeCota("sessão", 1, null),
            new JanelaDeCota("semana", 1, null), new JanelaDeCota("modelo", 99, Agora.AddDays(1))], [], Agora, Agora, 98).Situacao);
        // Indeterminado nunca é elegível: o ativo indeterminado troca para quem tem leitura confiável.
        var decisao = DecisaoDeContinuidade.Decidir(ClaudePrimeiro, "impl-claude", 0,
            [C("impl-claude", LeituraDeCota.Indisponivel("Timeout")), C("impl-codex", Leitura(10))], Agora);
        Assert.Equal((TipoDeDecisaoDeContinuidade.Transferir, "impl-codex"), (decisao.Tipo, decisao.Papel));
    }

    [Fact]
    public void PoliticaEntraNoHashSemMudarOHashDasVersoesSemEla()
    {
        ParticipanteDoGrupo[] participantes =
        [
            new(Guid.NewGuid(), "impl-claude", null, true), new(Guid.NewGuid(), "impl-codex", null, true),
            new(Guid.NewGuid(), "rev", null, false)
        ];
        PassoDoRoteiro[] roteiro =
        [
            new(TipoDePassoDoRoteiro.Implementar, "impl-claude"), new(TipoDePassoDoRoteiro.Revisar, "rev"),
            new(TipoDePassoDoRoteiro.Corrigir, "impl-claude"), new(TipoDePassoDoRoteiro.AprovacaoHumana)
        ];
        // Sem continuidade, impl-codex não executaria nenhum passo: só a política o admite.
        Assert.Throws<ArgumentException>(() => new ConfiguracaoDoGrupo(ModoDeCoordenacao.Roteiro, participantes, roteiro,
            new PoliticaDoGrupo(2)));
        var claude = new ConfiguracaoDoGrupo(ModoDeCoordenacao.Roteiro, participantes, roteiro, new PoliticaDoGrupo(2),
            continuidade: new PoliticaDeContinuidade(["impl-claude", "impl-codex"]));
        var codex = new ConfiguracaoDoGrupo(ModoDeCoordenacao.Roteiro, participantes, roteiro, new PoliticaDoGrupo(2),
            continuidade: new PoliticaDeContinuidade(["impl-codex", "impl-claude"]));
        Assert.Contains("\"formato\":\"3\"", claude.JsonCanonico());
        Assert.NotEqual(claude.Hash(), codex.Hash());
        Assert.Equal(claude.Continuidade, PoliticaDeContinuidade.Ler(claude.Continuidade!.Json()) with
        {
            Implementadores = claude.Continuidade.Implementadores
        });
        Assert.Equal(["impl-claude", "impl-codex"], PoliticaDeContinuidade.Ler(claude.Continuidade.Json()).Implementadores);
        // O revisor (sem escrita) nunca entra na continuidade; papel fora do grupo e lista curta, também não.
        foreach (var invalida in new[] { new[] { "impl-claude", "rev" }, ["impl-claude", "outro"], [] })
            Assert.Throws<ArgumentException>(() => new ConfiguracaoDoGrupo(ModoDeCoordenacao.Roteiro, participantes, roteiro,
                new PoliticaDoGrupo(2), continuidade: new PoliticaDeContinuidade(invalida)));
        Assert.Throws<ArgumentException>(() => PoliticaDeContinuidade.Normalizar(new(["impl-claude", "impl-codex"], LimiarPercentual: 101)));
        Assert.Throws<ArgumentException>(() => PoliticaDeContinuidade.Ler(
            claude.Continuidade.Json().Replace("\"limiarPercentual\"", "\"extra\":1,\"limiarPercentual\"")));
    }

    [Fact]
    public void EstadoDaContinuidadeRegistraTrocasSaturacoesEPausa()
    {
        var execucao = new Execucao(1, TipoDeExecucao.Roteiro, "telegram", 1, "{}", "x", Agora, idVersaoDoGrupo: Guid.NewGuid());
        var estado = new ContinuidadeDaExecucao(execucao, Agora);
        estado.Aplicar(new DecisaoDeContinuidade(TipoDeDecisaoDeContinuidade.Executar, "impl-claude", null, null, "início"), Agora);
        Assert.True(estado.MarcarTrocaPendente("impl-claude", Agora.AddHours(1), "no limiar", Agora));
        Assert.False(estado.MarcarTrocaPendente("impl-claude", Agora.AddHours(1), "no limiar", Agora));
        Assert.Equal(Agora.AddHours(1), estado.SaturadoAte("impl-claude"));
        estado.Aplicar(new DecisaoDeContinuidade(TipoDeDecisaoDeContinuidade.Transferir, "impl-codex", "impl-claude", null, "troca"), Agora);
        Assert.Equal(("impl-codex", 1, false, true), (estado.PapelAtivo, estado.Trocas, estado.TrocaPendente, estado.SaiuPorCota("impl-claude")));
        estado.Aplicar(new DecisaoDeContinuidade(TipoDeDecisaoDeContinuidade.Aguardar, null, "impl-codex", Agora.AddHours(2), "ambos"), Agora);
        Assert.Equal((EstadoDaContinuidade.AguardandoCota, Agora.AddHours(2)), (estado.Estado, estado.AguardandoAte));
        Assert.Throws<InvalidOperationException>(() => estado.MarcarTrocaPendente("impl-codex", Agora, "x", Agora));
        estado.Aplicar(new DecisaoDeContinuidade(TipoDeDecisaoDeContinuidade.Executar, "impl-claude", null, null, "retoma"), Agora);
        Assert.Equal((EstadoDaContinuidade.Ativa, "impl-claude", false), (estado.Estado, estado.PapelAtivo, estado.SaiuPorCota("impl-claude")));
    }

    [Theory]
    [InlineData("You've hit your usage limit. Upgrade or try again at 3:00 PM.", true)]
    [InlineData("Claude AI usage limit reached|1764597600", true)]
    [InlineData("stream error: 429 Too Many Requests", true)]
    [InlineData("rate_limit_exceeded", true)]
    [InlineData("Turno falhou.", false)]
    [InlineData("compilação falhou em 3 testes", false)]
    // #494 (AD-158): o Claude informa a janela no texto (mensagem real do piloto de 20/12/2026), às vezes com o modelo.
    [InlineData("You've hit your 5-hour limit · resets 2:30am (America/Sao_Paulo)", true)]
    [InlineData("You've hit your weekly limit · resets Dec 24, 9am (America/Sao_Paulo)", true)]
    [InlineData("You've hit your usage limit · resets 2:30am (America/Sao_Paulo)", true)]
    [InlineData("You've hit your weekly Opus limit · resets Dec 24, 9am", true)]
    [InlineData("You've hit your Opus 4.5 weekly limit", true)]
    [InlineData("Claude Code: you have hit your five-hour limit.", true)]
    [InlineData("429 rate_limit_error: usage limit reached.", true)]
    [InlineData("usage_limit_exceeded", true)]
    [InlineData("rate_limits", true)]
    [InlineData("anthropic.RateLimitError: overloaded", true)]
    // Parecidos que não são limite do provider: continuam falha comum.
    [InlineData("You've hit your usage limitations in the build", false)]
    [InlineData("You've hit your weekly limitations in the build", false)]
    [InlineData("You've hit your 10 limit on exports", false)]
    [InlineData("You've hit your 5-hour limitation", false)]
    [InlineData("usage limitations apply to this API", false)]
    [InlineData("rate limiting middleware configured", false)]
    [InlineData("You've hit your export limit for today", false)]
    [InlineData("the weekly limit of the report was changed", false)]
    // A palavra inteira é exigida em qualquer capitalização e nas duas pontas, em todos os ramos.
    [InlineData("YOU'VE HIT YOUR WEEKLY LIMITATIONS IN THE BUILD", false)]
    [InlineData("YOU'VE HIT YOUR USAGE LIMITATIONS IN THE BUILD", false)]
    [InlineData("USAGE LIMITATIONS APPLY", false)]
    [InlineData("Usage Limitations apply", false)]
    [InlineData("RATE LIMITING middleware", false)]
    [InlineData("You've hit your 5-hour Limitation", false)]
    [InlineData("sublimit exceeded", false)]
    [InlineData("SUBLIMIT EXCEEDED", false)]
    [InlineData("the sublimit reached zero", false)]
    [InlineData("limit exceededness", false)]
    [InlineData("accurate limit configured", false)]
    [InlineData("misusage limit configured", false)]
    [InlineData("UsageLimitations", false)]
    // Mudança de caixa ou dígito não separa palavras: limit colado a qualquer letra ou dígito segue falha comum.
    [InlineData("SubLimit exceeded", false)]
    [InlineData("SubLimitExceeded", false)]
    [InlineData("usage limitAtions in the build", false)]
    [InlineData("You've hit your weekly limitAtions", false)]
    [InlineData("usage limit2 is undefined", false)]
    [InlineData("rate limit2 is undefined", false)]
    [InlineData("rateLimitations", false)]
    [InlineData("misUsageLimit configured", false)]
    [InlineData("accurateLimit exceeded", false)]
    [InlineData("You've hit your weekly limit2", false)]
    [InlineData("limit2 reached", false)]
    [InlineData("rateLimitReachedType", false)]
    [InlineData("You are being rate limited", true)]
    [InlineData("usageLimitExceeded", true)]
    [InlineData("rate_limit_error", true)]
    [InlineData("YOU'VE HIT YOUR 5-HOUR LIMIT · RESETS 2:30AM", true)]
    [InlineData("YOU'VE HIT YOUR WEEKLY LIMIT", true)]
    [InlineData("USAGE LIMIT REACHED", true)]
    [InlineData("monthly limit exceeded", true)]
    [InlineData("Limit reached for this organization", true)]
    [InlineData("RATE_LIMIT_EXCEEDED", true)]
    [InlineData("ratelimit hit", true)]
    [InlineData("openai.RateLimitExceeded", true)]
    [InlineData("ApiRateLimitError", true)]
    [InlineData("UsageLimitReached", true)]
    public void ErroRealDeLimiteEClassificadoDeFormaConservadora(string erro, bool limite) =>
        Assert.Equal(limite, ErroDeLimiteDoProvedor.Parece(erro));
}
