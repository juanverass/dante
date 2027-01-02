using System.Reflection;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #511 (AD-168): a recusa da credencial pelo provider (HTTP 401, authentication_failed, token OAuth revogado) vira espera da conta,
// com diagnóstico e recuperação controlada, sem falhar a execução. Sem banco nem CLI: controle de contas real, relógio manual,
// credencial do host falsa e casos de uso falsos.
public sealed class RecusaDeCredencialTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Inicio = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    // Um token no texto do provider nunca chega ao motivo nem ao aviso.
    private const string Token = "sk-ant-oat01-SEGREDO-511";

    private readonly FilaDuravelPostgreSqlTests.RelogioManual relogio = new(Inicio);
    private readonly CredencialFalsa credencial = new() { Vencimento = Inicio.AddHours(8) };
    private readonly SessionRegistry sessoes = new(new FakeSessionDriverFactory(), NullLogger<SessionRegistry>.Instance);

    public ValueTask DisposeAsync() => sessoes.DisposeAsync();

    [Theory]
    [InlineData("HTTP 401 Unauthorized")]
    [InlineData("HTTP 401 OAuth token revoked")]
    [InlineData("API Error: 401 {\"type\":\"error\",\"error\":{\"type\":\"authentication_error\"}}")]
    [InlineData("authentication_failed")]
    [InlineData("Authentication failed")]
    [InlineData("OAuth token revoked. Please run /login.")]
    [InlineData("OAuth token has been revoked")]
    [InlineData("Please run /login. (recusa de credencial do provider: assistant error authentication_failed)")]
    // O status com pontuação final e nas formas comuns de erro HTTP/API.
    [InlineData("HTTP 401.")]
    [InlineData("Failed to authenticate: HTTP 401, retry with /login")]
    [InlineData("HTTP/1.1 401")]
    [InlineData("Request failed with status code 401.")]
    [InlineData("{\"status\":401}")]
    [InlineData("API Error: 401.")]
    [InlineData("401 Unauthorized.")]
    public void FormasDaRecusaDeCredencialSaoReconhecidasENaoViramLimite(string texto)
    {
        Assert.True(ErroDeCredencialDoProvedor.Parece(texto));
        Assert.False(ErroDeLimiteDoProvedor.Parece(texto));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Execution error")]
    [InlineData("Turno falhou.")]
    [InlineData("429 Too Many Requests: usage limit reached.")]
    [InlineData("You've hit your 5-hour limit")]
    [InlineData("erro na linha 4010")]
    [InlineData("Claude Code 2.1.401 encerrou")]
    [InlineData("O access token do Claude vence em 3 min")]
    // Um 401 solto, fora de contexto HTTP/API, não é recusa (e não fecha a conta).
    [InlineData("erro na linha 401")]
    [InlineData("error at line 401.")]
    [InlineData("401 testes passaram")]
    [InlineData("HTTP 4010")]
    [InlineData("processo 401 encerrou com erro")]
    public void OutrosErrosNaoSaoRecusaDeCredencial(string? texto) => Assert.False(ErroDeCredencialDoProvedor.Parece(texto));

    // O limite real continua limite; "limit" que não é limite não vira limite, nem recusa de credencial.
    [Theory]
    [InlineData("429 Too Many Requests: usage limit reached.", true)]
    [InlineData("You've hit your weekly Opus limit", true)]
    [InlineData("O Claude recusou o turno pelo limite de uso (five_hour). (limite de uso do provider: rate_limit_event rejected)", true)]
    [InlineData("The API has some limitations on file size.", false)]
    [InlineData("sublimit of the tool output", false)]
    [InlineData("no limit was set for this run", false)]
    public void LimiteRealContinuaLimite(string texto, bool limite)
    {
        Assert.Equal(limite, ErroDeLimiteDoProvedor.Parece(texto));
        Assert.False(ErroDeCredencialDoProvedor.Parece(texto));
    }

    // A recusa fecha a conta até a próxima conferência, com conta, sessão, instante e conferência no motivo (que começa como a espera
    // por credencial da AD-141); nada do texto do provider entra. Na conferência, uma admissão passa como teste e as demais esperam;
    // um turno concluído na conta reabre tudo.
    [Fact]
    public async Task RecusaViraEsperaComDiagnosticoEOTurnoConcluidoReabreAConta()
    {
        var contas = Contas(sessoes: 2);
        var limite = new LimiteDaConta(contas, AgentKind.Claude) { Sessao = "S000042" };
        limite.Recusa($"HTTP 401 OAuth token revoked ({Token})");
        var espera = Assert.IsType<EsperaPorCredencialDto>(limite.EsperaPorCredencial("Execution error"));

        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, espera.Motivo);
        Assert.Contains("conta Claude", espera.Motivo);
        Assert.Contains("sessão S000042", espera.Motivo);
        Assert.Contains($"{Inicio:u}", espera.Motivo);
        Assert.Contains($"próxima conferência em {Inicio.AddMinutes(5):u}", espera.Motivo);
        Assert.Equal(Inicio.AddMinutes(5), espera.DisponivelEm);
        Assert.Null(espera.AvisoAoDono);
        Assert.DoesNotContain(Token, espera.Motivo);
        Assert.DoesNotContain("401", espera.Motivo);

        // A conta espera, também para a leitura (a revisão) e para a outra execução; a outra conta segue.
        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
        Assert.Equal(espera.Motivo, recusa.Message);
        Assert.Equal(Inicio.AddMinutes(5), recusa.DisponivelEm);
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: false));
        (await contas.OcuparAsync(AgentKind.Codex, false, false, default)).Dispose();

        // Na conferência, uma admissão testa a credencial; as demais esperam a próxima.
        relogio.Avancar(TimeSpan.FromMinutes(5));
        using (var teste = await Ocupar(contas, escrita: true))
        {
            Assert.Equal(Inicio.AddMinutes(10),
                (await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true))).DisponivelEm);
            // O teste concluiu um turno: a credencial serve e a conta volta para todos.
            new LimiteDaConta(contas, AgentKind.Claude, teste).TurnoConcluido();
        }
        (await Ocupar(contas, escrita: true)).Dispose();
        Assert.Equal(0, credencial.Renovacoes);
    }

    // A credencial do host renovada (outro vencimento) reabre a conta na hora, sem esperar a conferência e sem abrir sessão de teste.
    [Fact]
    public async Task CredencialRenovadaRetomaAFilaSozinha()
    {
        var contas = Contas();
        contas.RegistrarRecusaDeCredencial(AgentKind.Claude, "S000001");
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));

        credencial.Vencimento = Inicio.AddHours(9);
        (await Ocupar(contas, escrita: true)).Dispose();
        (await Ocupar(contas, escrita: true)).Dispose();
    }

    // A renovação preventiva da AD-141 segue igual durante a espera: perto do vencimento, a admissão de escrita renova o login, e o
    // login renovado reabre a conta.
    [Fact]
    public async Task RenovacaoDaAd141ContinuaDuranteAEsperaEReabreAConta()
    {
        var contas = Contas();
        contas.RegistrarRecusaDeCredencial(AgentKind.Claude, "S000001");
        credencial.Insuficiente = new CredencialInsuficiente("O access token do Claude vence em 3 min", Inicio.AddMinutes(3));
        credencial.Renovado = Inicio.AddHours(8).AddMinutes(1);

        (await Ocupar(contas, escrita: true)).Dispose();
        Assert.Equal(1, credencial.Renovacoes);
    }

    // Recusas seguidas além do limite configurado avisam o dono uma vez e mantêm a espera sem novo teste: a conferência só relê a
    // credencial, e só a credencial trocada reabre a conta.
    [Fact]
    public async Task RecusasSeguidasAvisamODonoUmaVezEParamDeReabrirSessao()
    {
        var contas = Contas(recusasAteOAviso: 2);
        for (var recusa = 1; recusa <= 2; recusa++)
        {
            var espera = contas.RegistrarRecusaDeCredencial(AgentKind.Claude, $"S00000{recusa}");
            Assert.Equal(recusa, espera.Recusas);
            Assert.Null(espera.AvisoAoDono);
            relogio.Avancar(TimeSpan.FromMinutes(5));
            // A conferência deixa passar o teste.
            (await Ocupar(contas, escrita: true)).Dispose();
        }
        var terceira = contas.RegistrarRecusaDeCredencial(AgentKind.Claude, "S000003");
        var aviso = Assert.IsType<string>(terceira.AvisoAoDono);
        Assert.Contains("3 vezes seguidas", aviso);
        Assert.Contains("S000003", aviso);
        Assert.Contains("só volta com a credencial do host renovada", terceira.Motivo);

        // Passadas várias conferências, nenhuma admissão: sem laço de reabertura de sessão.
        for (var conferencia = 0; conferencia < 4; conferencia++)
        {
            relogio.Avancar(TimeSpan.FromMinutes(5));
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
        }
        // Outra recusa da mesma credencial não avisa de novo.
        Assert.Null(contas.RegistrarRecusaDeCredencial(AgentKind.Claude, "S000004").AvisoAoDono);

        credencial.Vencimento = Inicio.AddHours(9);
        (await Ocupar(contas, escrita: true)).Dispose();
        // Credencial nova, contagem nova.
        Assert.Equal(1, contas.RegistrarRecusaDeCredencial(AgentKind.Claude, "S000005").Recusas);
    }

    // Sem vencimento no host (o Codex guarda o próprio login), depois do limite a conta continua conferida no intervalo da AD-141,
    // sem abrir sessão: cada conferência só lê a conta no host. A leitura que volta a ser aceita depois de recusada deixa uma admissão
    // passar como teste, e o turno concluído nela retoma a fila.
    [Fact]
    public async Task SemVencimentoAContaContinuaConferidaSemAbrirSessaoERetomaQuandoALeituraVoltaASerAceita()
    {
        var cota = new CotaProgramada { Falha = new UsageQueryException(UsageQueryFailure.NotAuthenticated, "não autenticado") };
        var contas = Contas(recusasAteOAviso: 1, cotas: cota);
        Assert.Null(contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000101").AvisoAoDono);
        relogio.Avancar(TimeSpan.FromMinutes(5));
        // Antes do limite, a conferência ainda testa por sessão, sem ler a conta.
        (await OcuparCodex(contas)).Dispose();
        Assert.Equal(0, cota.Leituras);
        var segunda = contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000102");
        Assert.Contains("`codex login`", Assert.IsType<string>(segunda.AvisoAoDono));
        Assert.Equal(relogio.GetUtcNow().AddMinutes(5), segunda.DisponivelEm);

        // Várias conferências, sempre de 5 em 5 min, nenhuma admissão: a leitura recusada mantém a espera.
        for (var conferencia = 1; conferencia <= 4; conferencia++)
        {
            Assert.Equal(relogio.GetUtcNow().AddMinutes(5),
                (await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas))).DisponivelEm);
            relogio.Avancar(TimeSpan.FromMinutes(5));
            var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas));
            Assert.Equal(relogio.GetUtcNow().AddMinutes(5), espera.DisponivelEm);
            Assert.StartsWith(ControleDeContas.AguardandoRenovacao, espera.Message);
            Assert.Equal(conferencia, cota.Leituras);
        }
        // Uma leitura que não decide (falha comum) não muda nada.
        cota.Falha = new UsageQueryException(UsageQueryFailure.Timeout, "expirou");
        relogio.Avancar(TimeSpan.FromMinutes(5));
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas));

        // O dono fez login de novo: a próxima conferência vê a conta aceita e deixa uma admissão passar como teste; as demais esperam.
        cota.Falha = null;
        relogio.Avancar(TimeSpan.FromMinutes(5));
        using (var admitida = await OcuparCodex(contas))
        {
            var teste = new LimiteDaConta(contas, AgentKind.Codex, admitida);
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas));
            teste.TurnoConcluido();
        }
        (await OcuparCodex(contas)).Dispose();
        (await OcuparCodex(contas)).Dispose();
    }

    // Leitura aceita sem ter sido recusada antes não é mudança: com a conta lida normalmente mas as sessões recusadas, nenhuma sessão
    // é reaberta depois do aviso (sem laço de reabertura).
    [Fact]
    public async Task LeituraSempreAceitaNaoReabreSessaoDepoisDoAviso()
    {
        var cota = new CotaProgramada();
        var contas = Contas(recusasAteOAviso: 1, cotas: cota);
        contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000111");
        contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000112");
        for (var conferencia = 1; conferencia <= 3; conferencia++)
        {
            relogio.Avancar(TimeSpan.FromMinutes(5));
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas));
        }
        Assert.Equal(3, cota.Leituras);
    }

    // B já estava aberta quando A recebeu o 401: o sucesso de B vale para B, mas não libera a conta, nem antes nem depois do aviso. Só
    // a admissão de teste da conferência, ou uma admitida depois da renovação, libera.
    [Fact]
    public async Task SucessoDeUmaSessaoAbertaAntesDaRecusaNaoLiberaAConta()
    {
        var contas = Contas(sessoes: 3, recusasAteOAviso: 1);
        using var vagaA = await Ocupar(contas, escrita: true);
        using var vagaB = await Ocupar(contas, escrita: true);
        var limiteA = new LimiteDaConta(contas, AgentKind.Claude, vagaA) { Sessao = "S000201" };
        var limiteB = new LimiteDaConta(contas, AgentKind.Claude, vagaB) { Sessao = "S000202" };
        var b = new ObservadorDoRoteiro(sessoes, 1, limiteB);
        b.ProximoTurno();

        limiteA.Recusa("HTTP 401 OAuth token revoked");
        Assert.NotNull(limiteA.EsperaPorCredencial("Execution error"));
        await b.PublishAsync(Sessao("S000202"), new TurnCompletedEvent(AgentTurnOutcome.Completed), default);
        Assert.Equal(AgentTurnOutcome.Completed, (await b.Turno).Desfecho);
        Assert.Null(limiteB.EsperaPorCredencial());
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));

        // Segunda recusa (de outra sessão antiga): aviso ao dono. B conclui outro turno e a conta continua em espera.
        Assert.NotNull(limiteA.EsperaPorCredencial("HTTP 401 Unauthorized")!.AvisoAoDono);
        limiteB.TurnoConcluido();
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
        relogio.Avancar(TimeSpan.FromMinutes(5));
        limiteB.TurnoConcluido();
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));

        // A credencial renovada reabre. Numa recusa seguinte, B reabrir a sessão (AbrindoSessao) não muda a admissão dele: o sucesso
        // não libera; só a admissão de teste da conferência libera.
        credencial.Vencimento = Inicio.AddHours(9);
        (await Ocupar(contas, escrita: true)).Dispose();
        limiteB.EsperaPorCredencial("HTTP 401 Unauthorized");
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
        limiteB.AbrindoSessao();
        limiteB.TurnoConcluido();
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
        relogio.Avancar(TimeSpan.FromMinutes(5));
        using (var teste = await Ocupar(contas, escrita: true))
            new LimiteDaConta(contas, AgentKind.Claude, teste).TurnoConcluido();
        (await Ocupar(contas, escrita: true)).Dispose();
    }

    // B reservou a vaga antes da recusa de A, preparou a worktree e só cria o passo e abre a sessão depois da recusa (e depois do
    // aviso): a marca é a da admissão, então o sucesso de B vale para B, e uma terceira sessão continua esperando. A admissão de
    // teste da conferência, essa sim, libera.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmissaoAnteriorQueAbreASessaoDepoisDaRecusaNaoLiberaAConta(bool depoisDoAviso)
    {
        var contas = Contas(sessoes: 3, recusasAteOAviso: depoisDoAviso ? 1 : OpcoesDaConta.RecusasDeCredencialPadrao);
        using var vagaB = await Ocupar(contas, escrita: true);
        using (var vagaA = await Ocupar(contas, escrita: true))
        {
            var limiteA = new LimiteDaConta(contas, AgentKind.Claude, vagaA) { Sessao = "S000301" };
            limiteA.Recusa("HTTP 401 OAuth token revoked");
            Assert.NotNull(limiteA.EsperaPorCredencial("Execution error"));
            if (depoisDoAviso) Assert.NotNull(limiteA.EsperaPorCredencial("HTTP 401 Unauthorized")!.AvisoAoDono);
        }

        var limiteB = new LimiteDaConta(contas, AgentKind.Claude, vagaB);
        var b = new ObservadorDoRoteiro(sessoes, 1, limiteB);
        limiteB.AbrindoSessao();
        limiteB.Sessao = "S000302";
        b.ProximoTurno();
        await b.PublishAsync(Sessao("S000302"), new TurnCompletedEvent(AgentTurnOutcome.Completed), default);
        Assert.Equal(AgentTurnOutcome.Completed, (await b.Turno).Desfecho);
        Assert.Null(limiteB.EsperaPorCredencial());
        var terceira = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
        Assert.Contains("sessão S000301", terceira.Message);
        Assert.Equal(contas.MarcaDaCredencial(AgentKind.Claude) - (depoisDoAviso ? 2 : 1),
            contas.MarcaDaAdmissao(AgentKind.Claude, vagaB));

        if (depoisDoAviso)
        {
            // Depois do aviso, nem a conferência abre sessão sem mudança no host.
            relogio.Avancar(TimeSpan.FromMinutes(5));
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
            return;
        }
        relogio.Avancar(TimeSpan.FromMinutes(5));
        using (var teste = await Ocupar(contas, escrita: true))
        {
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
            new LimiteDaConta(contas, AgentKind.Claude, teste).TurnoConcluido();
        }
        (await Ocupar(contas, escrita: true)).Dispose();
    }

    // #498 (AD-164) com #511 (AD-168): o passo devolve a vaga ao fim da sessão e é readmitido para a de correção. A marca passa a ser a da
    // readmissão: sendo ela a de teste da conferência, o turno concluído libera a conta. Sem a readmissão, a marca antiga não libera.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PassoReadmitidoUsaAMarcaDaAdmissaoNova(bool readmitido)
    {
        var contas = Contas(sessoes: 3);
        LimiteDaConta limite;
        using (var primeira = await Ocupar(contas, escrita: true))
        {
            limite = new LimiteDaConta(contas, AgentKind.Claude, primeira);
            limite.TurnoConcluido();
        }
        contas.RegistrarRecusaDeCredencial(AgentKind.Claude, "S000401");
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));

        relogio.Avancar(TimeSpan.FromMinutes(5));
        using (var teste = await Ocupar(contas, escrita: true))
        {
            if (readmitido) limite.Readmitido(teste);
            limite.AbrindoSessao();
            limite.TurnoConcluido();
        }

        if (readmitido) (await Ocupar(contas, escrita: true)).Dispose();
        else await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
    }

    // Com a conferência de cota na admissão (tarefa, revisão), a leitura recusada acontece ali, antes da conferência da credencial, e
    // ainda conta: depois do aviso, o novo login (cota válida) deixa uma admissão passar como teste, mesmo que a primeira conferência
    // venha só depois do login. Um novo 401 no teste mantém a espera, sem reabrir em laço enquanto a leitura segue aceita.
    [Fact]
    public async Task ComConferenciaDeCotaOLeituraRecusadaNaAdmissaoContaEONovoLoginRetoma()
    {
        var cota = new CotaProgramada { Agora = relogio.GetUtcNow };
        var contas = Contas(recusasAteOAviso: 1, cotas: cota);
        contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000401");
        Assert.NotNull(contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000402").AvisoAoDono);

        // O login do Codex no host está recusado: a admissão por cota para na leitura, antes da conferência da credencial.
        cota.Falha = new UsageQueryException(UsageQueryFailure.NotAuthenticated, "não autenticado");
        for (var tentativa = 0; tentativa < 3; tentativa++)
        {
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodexComCota(contas));
            relogio.Avancar(TimeSpan.FromMinutes(1));
        }

        // O dono fez login de novo antes da primeira conferência: na conferência, a cota válida deixa passar um teste; as demais esperam.
        cota.Falha = null;
        relogio.Avancar(TimeSpan.FromMinutes(5));
        using (var teste = await OcuparCodexComCota(contas))
        {
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodexComCota(contas));
            // O teste recebeu 401 de novo: a espera continua, sem novo aviso.
            Assert.Null(new LimiteDaConta(contas, AgentKind.Codex, teste) { Sessao = "S000403" }
                .EsperaPorCredencial("HTTP 401 Unauthorized")!.AvisoAoDono);
        }
        // Leitura aceita sem nova recusa no meio não é mudança: várias conferências, nenhuma sessão.
        for (var conferencia = 0; conferencia < 4; conferencia++)
        {
            relogio.Avancar(TimeSpan.FromMinutes(5));
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodexComCota(contas));
        }

        // A conta é recusada na leitura e aceita de novo: outro teste, e o turno concluído nele retoma a fila.
        cota.Falha = new UsageQueryException(UsageQueryFailure.NotAuthenticated, "não autenticado");
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodexComCota(contas));
        cota.Falha = null;
        relogio.Avancar(TimeSpan.FromMinutes(5));
        using (var teste = await OcuparCodexComCota(contas))
            new LimiteDaConta(contas, AgentKind.Codex, teste).TurnoConcluido();
        (await OcuparCodexComCota(contas)).Dispose();
        (await OcuparCodexComCota(contas)).Dispose();
    }

    // Com a conferência de cota na admissão (tarefa, revisão), a leitura recusada durante a espera não troca o diagnóstico pelo motivo
    // da cota: a espera continua dizendo a conta, a sessão, o instante e a próxima conferência, com o prefixo que a esteira reconhece,
    // antes e depois do limite de recusas. Na conferência vencida, a leitura recusada conta como a conferência e o prazo avança no
    // mesmo intervalo; a cota saturada, limite real, continua falando por si.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeituraDeCotaRecusadaNaEsperaPreservaODiagnosticoComOPrazoAtualizado(bool depoisDoAviso)
    {
        var cota = new CotaProgramada { Agora = relogio.GetUtcNow };
        var contas = Contas(recusasAteOAviso: 1, cotas: cota);
        var registrada = contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000601");
        if (depoisDoAviso) Assert.NotNull((registrada = contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000601")).AvisoAoDono);
        cota.Falha = new UsageQueryException(UsageQueryFailure.NotAuthenticated, $"não autenticado ({Token})");

        relogio.Avancar(TimeSpan.FromMinutes(1));
        var antes = await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodexComCota(contas));
        Assert.Equal(registrada.Motivo, antes.Message);
        Assert.Equal(registrada.DisponivelEm, antes.DisponivelEm);

        for (var conferencia = 1; conferencia <= 3; conferencia++)
        {
            relogio.Avancar(TimeSpan.FromMinutes(5));
            var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodexComCota(contas));
            var proxima = relogio.GetUtcNow().AddMinutes(5);
            Assert.StartsWith(ControleDeContas.AguardandoRenovacao, espera.Message);
            Assert.Contains("conta Codex na sessão S000601", espera.Message);
            Assert.Contains($"em {Inicio:u}", espera.Message);
            Assert.Contains($"próxima conferência em {proxima:u}", espera.Message);
            Assert.DoesNotContain("NotAuthenticated", espera.Message);
            Assert.DoesNotContain(Token, espera.Message);
            Assert.Equal(proxima, espera.DisponivelEm);
            // Até a próxima conferência, o mesmo prazo.
            relogio.Avancar(TimeSpan.FromMinutes(2));
            Assert.Equal(proxima, (await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodexComCota(contas))).DisponivelEm);
            relogio.Avancar(TimeSpan.FromMinutes(-2));
        }

        // A cota saturada é limite real: o motivo é o da cota.
        cota.Falha = null;
        cota.Usado = 99;
        relogio.Avancar(TimeSpan.FromMinutes(5));
        Assert.StartsWith("conta Codex:", (await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodexComCota(contas))).Message);

        // A conta é aceita de novo na leitura: a conferência deixa passar um teste, e o turno concluído nele retoma a fila.
        cota.Usado = 10;
        relogio.Avancar(TimeSpan.FromMinutes(5));
        using (var teste = await OcuparCodexComCota(contas))
            new LimiteDaConta(contas, AgentKind.Codex, teste).TurnoConcluido();
        (await OcuparCodexComCota(contas)).Dispose();
    }

    // Depois do aviso, a conferência espera a leitura da conta. Se durante a leitura chega outra recusa (de um login novo, que reabriu a
    // conta e logo foi recusado, ou da mesma credencial somando na mesma espera), a leitura antiga é anterior a ela: na volta, a
    // admissão espera a conferência da recusa nova, e a nova espera continua para todos.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecusaDuranteALeituraDaConferenciaNaoLiberaAAdmissaoAntesDoPrazo(bool loginNovo)
    {
        var cota = new CotaProgramada { Falha = new UsageQueryException(UsageQueryFailure.NotAuthenticated, "não autenticado") };
        credencial.LoginDoCodex = "login-1";
        var contas = Contas(sessoes: 3, recusasAteOAviso: 1, cotas: cota);
        contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000701");
        Assert.NotNull(contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000702").AvisoAoDono);
        relogio.Avancar(TimeSpan.FromMinutes(5));
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas));

        // Na conferência seguinte a leitura seria aceita depois de uma recusada (um teste), mas fica suspensa.
        cota.Falha = null;
        var pausa = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cota.Pausa = pausa;
        cota.NovaLeitura();
        relogio.Avancar(TimeSpan.FromMinutes(5));
        var suspensa = OcuparCodex(contas);
        await cota.Iniciada.Task.WaitAsync(TimeSpan.FromSeconds(10));

        string sessaoNova;
        if (loginNovo)
        {
            // Login novo: outra admissão passa na hora, e a sessão dela recebe 401.
            credencial.LoginDoCodex = "login-2";
            using var nova = await OcuparCodex(contas);
            new LimiteDaConta(contas, AgentKind.Codex, nova) { Sessao = sessaoNova = "S000703" }.EsperaPorCredencial("HTTP 401 Unauthorized");
        }
        else
            // A mesma credencial recusada de novo, por uma sessão admitida antes: soma na mesma espera.
            contas.RegistrarRecusaDeCredencial(AgentKind.Codex, sessaoNova = "S000704");
        var registrada = relogio.GetUtcNow().AddMinutes(5);

        pausa.SetResult();
        var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() => suspensa);
        Assert.Contains($"sessão {sessaoNova}", espera.Message);
        Assert.Equal(registrada, espera.DisponivelEm);
        // A espera nova vale para todos até a conferência dela.
        relogio.Avancar(TimeSpan.FromMinutes(1));
        Assert.Contains($"sessão {sessaoNova}",
            (await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas))).Message);
    }

    // A leitura recusada só é evidência para a recusa em vigor quando começou depois dela. Uma leitura antiga (da admissão por cota ou
    // da própria conferência), suspensa enquanto chega um novo 401, termina recusada sem marcar a espera nova: na conferência seguinte,
    // a leitura aceita não libera sessão. Só uma leitura recusada iniciada na geração nova, seguida de uma aceita, deixa passar o teste.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeituraAntigaRecusadaDepoisDeUmNovo401NaoMarcaAEsperaNova(bool pelaConferencia)
    {
        var cota = new CotaProgramada { Agora = relogio.GetUtcNow };
        var contas = Contas(sessoes: 3, recusasAteOAviso: 1, cotas: cota);
        contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000801");
        Assert.NotNull(contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000802").AvisoAoDono);
        if (pelaConferencia) relogio.Avancar(TimeSpan.FromMinutes(5));

        // A leitura antiga começa antes do novo 401 e fica suspensa; termina recusada depois dele.
        cota.Falha = new UsageQueryException(UsageQueryFailure.NotAuthenticated, "não autenticado");
        var pausa = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cota.Pausa = pausa;
        cota.NovaLeitura();
        var suspensa = pelaConferencia ? OcuparCodex(contas) : OcuparCodexComCota(contas);
        await cota.Iniciada.Task.WaitAsync(TimeSpan.FromSeconds(10));
        contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000803");
        pausa.SetResult();
        Assert.Contains("sessão S000803", (await Assert.ThrowsAsync<ContaIndisponivelException>(() => suspensa)).Message);

        // Na conferência da recusa nova, a leitura aceita não é mudança: nenhuma sessão, em várias conferências.
        cota.Falha = null;
        for (var conferencia = 0; conferencia < 3; conferencia++)
        {
            relogio.Avancar(TimeSpan.FromMinutes(5));
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas));
        }

        // Uma leitura recusada iniciada depois da recusa nova, e depois uma aceita: um teste, e o turno concluído nele retoma a fila.
        cota.Falha = new UsageQueryException(UsageQueryFailure.NotAuthenticated, "não autenticado");
        await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodexComCota(contas));
        cota.Falha = null;
        relogio.Avancar(TimeSpan.FromMinutes(5));
        using (var teste = await OcuparCodex(contas))
        {
            await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas));
            new LimiteDaConta(contas, AgentKind.Codex, teste).TurnoConcluido();
        }
        (await OcuparCodex(contas)).Dispose();
    }

    // Depois de um 401, a espera da reserva da escrita (AD-141) mantém o diagnóstico da recusa: com a renovação frustrada e com a
    // renovação adiada por uma escrita em andamento, o motivo diz a conta, a sessão, o instante e a próxima conferência efetiva (o
    // maior prazo entre a AD-141 e a conferência da recusa), sem credencial. As proteções da AD-141 seguem: nenhuma renovação com
    // escrita em andamento, nenhuma nova tentativa antes do prazo da que falhou; a renovação bem-sucedida reabre a conta.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EsperaDaReservaDaEscritaDepoisDo401PreservaODiagnosticoComOPrazoEfetivo(bool escritaEmAndamento)
    {
        var contas = Contas(sessoes: 2);
        var emAndamento = escritaEmAndamento ? await Ocupar(contas, escrita: true) : null;
        contas.RegistrarRecusaDeCredencial(AgentKind.Claude, "S000901");
        credencial.Insuficiente = new CredencialInsuficiente($"O access token do Claude vence em 3 min", Inicio.AddMinutes(3));
        credencial.ResultadoDaRenovacao = false;
        credencial.Renovado = Inicio.AddHours(9);

        var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
        // Escrita em andamento: a AD-141 espera 1 min, mas a conferência da recusa é em 5. Renovação frustrada: a próxima em 15.
        var efetivo = Inicio.AddMinutes(escritaEmAndamento ? 5 : 15);
        Assert.Equal(efetivo, espera.DisponivelEm);
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, espera.Message);
        Assert.Contains("conta Claude na sessão S000901", espera.Message);
        Assert.Contains($"em {Inicio:u}", espera.Message);
        Assert.Contains($"próxima conferência em {efetivo:u}", espera.Message);
        Assert.Contains(escritaEmAndamento ? "escrita ou revisão em andamento" : "O access token do Claude vence em 3 min", espera.Message);
        Assert.DoesNotContain(Token, espera.Message);
        Assert.Equal(escritaEmAndamento ? 0 : 1, credencial.Renovacoes);

        // Antes do prazo, o mesmo diagnóstico, sem nova renovação.
        relogio.Avancar(TimeSpan.FromMinutes(2));
        var depois = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Ocupar(contas, escrita: true));
        Assert.Contains("sessão S000901", depois.Message);
        Assert.Equal(efetivo, depois.DisponivelEm);
        Assert.Equal(escritaEmAndamento ? 0 : 1, credencial.Renovacoes);

        // A escrita termina (ou o prazo da renovação frustrada passa) e a renovação funciona: o login renovado reabre a conta.
        emAndamento?.Dispose();
        relogio.Avancar(efetivo - relogio.GetUtcNow());
        credencial.ResultadoDaRenovacao = true;
        (await Ocupar(contas, escrita: true)).Dispose();
        (await Ocupar(contas, escrita: true)).Dispose();
        Assert.Equal(escritaEmAndamento ? 1 : 2, credencial.Renovacoes);
    }

    // A marca do login lida fora do gate só vale para a geração em que foi lida. Uma leitura do login A suspensa enquanto o host
    // troca para B e outra sessão recebe 401 com B é antiga: não é renovação, não apaga a espera de B nem o diagnóstico dela e não
    // admite antes do prazo; o registro de uma recusa que leu A antes da recusa com B soma na espera de B, sem recomeçá-la com A.
    // Vale para a conferência da admissão, para a espera da leitura de cota e para o registro da recusa.
    [Theory]
    [InlineData("conferencia")]
    [InlineData("cota")]
    [InlineData("registro")]
    public async Task MarcaDoLoginLidaAntesDeUmaRecusaNovaNaoReabreAConta(string quem)
    {
        var cota = new CotaProgramada { Falha = new UsageQueryException(UsageQueryFailure.NotAuthenticated, "não autenticado") };
        credencial.LoginDoCodex = "login-A";
        var contas = Contas(sessoes: 3, cotas: cota);
        contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S001001");
        relogio.Avancar(TimeSpan.FromMinutes(1));

        // A leitura da marca começa com o login A e fica suspensa.
        var suspensa = credencial.SuspenderProximaLeitura();
        var antiga = Task.Run(async () =>
        {
            if (quem == "registro") contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S001003");
            else (await (quem == "cota" ? OcuparCodexComCota(contas) : OcuparCodex(contas))).Dispose();
        });
        await suspensa.Iniciada.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // O host troca para B e outra sessão recebe 401 com B.
        credencial.LoginDoCodex = "login-B";
        Assert.Equal(1, contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S001002").Recusas);
        var prazoDeB = relogio.GetUtcNow() + ControleDeContas.ConferenciaDaCredencialRecusada;
        suspensa.Liberada.SetResult();

        string sessao;
        if (quem == "registro")
        {
            await antiga;
            sessao = "S001003";
        }
        else
        {
            var espera = await Assert.ThrowsAsync<ContaIndisponivelException>(() => antiga);
            Assert.Contains("conta Codex na sessão S001002", espera.Message);
            Assert.Equal(prazoDeB, espera.DisponivelEm);
            sessao = "S001002";
        }

        // A espera de B continua para todos até a conferência dela, com o diagnóstico de B.
        var depois = await Assert.ThrowsAsync<ContaIndisponivelException>(() => OcuparCodex(contas));
        Assert.Contains($"sessão {sessao}", depois.Message);
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, depois.Message);
        Assert.Equal(quem == "registro" ? 3 : 2, contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S001004").Recusas);
    }

    // O novo login do Codex muda a marca do login no host (o arquivo de login regravado): a conta volta na hora, antes de qualquer
    // conferência e sem depender da leitura de cota, com e sem conferência de cota na admissão.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NovoLoginDoCodexReabreAContaSemDependerDaLeitura(bool conferirCota)
    {
        var cota = new CotaProgramada { Agora = relogio.GetUtcNow };
        credencial.LoginDoCodex = "login-1";
        var contas = Contas(recusasAteOAviso: 1, cotas: cota);
        contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000501");
        Assert.NotNull(contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000502").AvisoAoDono);
        Task<IDisposable> Admitir() => contas.OcuparAsync(AgentKind.Codex, escrita: false, conferirCota, default);
        await Assert.ThrowsAsync<ContaIndisponivelException>(Admitir);
        var leituras = cota.Leituras;

        credencial.LoginDoCodex = "login-2";
        (await Admitir()).Dispose();
        (await Admitir()).Dispose();
        if (!conferirCota) Assert.Equal(leituras, cota.Leituras);
        // Login novo, contagem nova.
        Assert.Equal(1, contas.RegistrarRecusaDeCredencial(AgentKind.Codex, "S000503").Recusas);
    }

    // A recusa é da sessão que a recebeu: com duas escritas abertas na mesma conta, só o passo da sessão recusada espera; o outro
    // termina como terminaria, e o motivo nomeia a sessão certa.
    [Fact]
    public async Task RecusaNumaDeDuasEscritasAbertasNaoAlteraAOutra()
    {
        var contas = Contas(sessoes: 2);
        var (limiteA, limiteB) = (new LimiteDaConta(contas, AgentKind.Claude) { Sessao = "S000010" },
            new LimiteDaConta(contas, AgentKind.Claude) { Sessao = "S000011" });
        var (a, b) = (new ObservadorDoRoteiro(sessoes, 1, limiteA), new ObservadorDoRoteiro(sessoes, 1, limiteB));
        a.ProximoTurno();
        b.ProximoTurno();

        a.ProviderRefusal("HTTP 401 OAuth token revoked");
        await b.PublishAsync(Sessao("S000011"), new TurnCompletedEvent(AgentTurnOutcome.Failed, "stream disconnected"), default);
        await a.PublishAsync(Sessao("S000010"), new TurnCompletedEvent(AgentTurnOutcome.Failed, "Execution error"), default);

        Assert.False(limiteB.CredencialRecusada((await b.Turno).Erro));
        Assert.Null(limiteB.EsperaPorCredencial((await b.Turno).Erro));
        var espera = Assert.IsType<EsperaPorCredencialDto>(limiteA.EsperaPorCredencial((await a.Turno).Erro));
        Assert.Contains("sessão S000010", espera.Motivo);
        Assert.DoesNotContain("S000011", espera.Motivo);

        // Um turno concluído depois de um 401 com nova tentativa não é recusa: a causa é do turno.
        var limiteC = new LimiteDaConta(contas, AgentKind.Claude) { Sessao = "S000012" };
        var c = new ObservadorDoRoteiro(sessoes, 1, limiteC);
        c.ProximoTurno();
        c.ProviderRefusal("HTTP 401 Unauthorized");
        await c.PublishAsync(Sessao("S000012"), new TurnCompletedEvent(AgentTurnOutcome.Completed), default);
        c.ProximoTurno();
        await c.PublishAsync(Sessao("S000012"), new TurnCompletedEvent(AgentTurnOutcome.Failed, "Turno falhou."), default);
        Assert.Null(limiteC.EsperaPorCredencial((await c.Turno).Erro));
    }

    // A recusa que chega só pelo erro do registro ou da sessão (sem turno) também conta, e a da tarefa também.
    [Fact]
    public async Task RecusaPeloErroDaSessaoValeParaTarefaERoteiro()
    {
        var contas = Contas(sessoes: 2);
        var tarefa = new LimiteDaConta(contas, AgentKind.Claude) { Sessao = "S000020" };
        var observadorDaTarefa = new ObservadorDaTarefa(sessoes, 1, tarefa);
        await observadorDaTarefa.PublishAsync(Sessao("S000020"), new ErrorEvent("API Error: 401 authentication_error"), default);
        Assert.Contains("sessão S000020", tarefa.EsperaPorCredencial((await observadorDaTarefa.Turno).Erro)!.Motivo);

        var roteiro = new LimiteDaConta(contas, AgentKind.Claude);
        new ObservadorDoRoteiro(sessoes, 1, roteiro).ProviderError("authentication_failed");
        // Sem sessão aberta, a recusa veio na abertura.
        Assert.Contains("sessão em abertura", roteiro.EsperaPorCredencial()!.Motivo);
    }

    // A etapa iniciada volta a pronta e a execução a pendente, na mesma gravação sob posse, sem falhar: o trabalho continua
    // reivindicado para o processador devolvê-lo sem contar tentativa, e o evento guarda só o motivo.
    [Fact]
    public async Task EtapaIniciadaVoltaAProntaSemFalharNemEncerrarOTrabalho()
    {
        var execucao = new Execucao(89, TipoDeExecucao.Tarefa, "telegram", 1001, "{}", "Pedido.", Inicio, idVersaoDoAgente: Guid.NewGuid());
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, true, PoliticaDeRetomada.ComConfirmacao, Inicio);
        etapa.TornarPronta([]);
        execucao.Iniciar(Inicio);
        etapa.Iniciar(Inicio);
        var (tentativa, chave) = (etapa.Tentativa, etapa.ChaveDeIdempotencia);
        var eventos = new List<EventoDeOrquestracao>();
        EstadoDoTrabalho? encerrado = EstadoDoTrabalho.Descartado;
        var gravacoes = 0;
        var fila = Falso<IFilaDeTrabalho>.Criar((metodo, argumentos) => metodo.Name switch
        {
            "get_Agora" => Inicio,
            nameof(IFilaDeTrabalho.GravarComPosseAsync) => Gravar(argumentos),
            _ => throw new NotSupportedException(metodo.Name)
        });
        Task Gravar(object?[] argumentos)
        {
            gravacoes++;
            encerrado = (EstadoDoTrabalho?)argumentos[2];
            return ((Func<CancellationToken, Task>)argumentos[1]!)(CancellationToken.None);
        }
        var servico = new FilaDeExecucoesAppService(fila.Servico, Nenhum<ILedgerDeExecucoesAppService>(),
            Falso<IExecucaoRepository>.Criar((m, _) => m.Name == "ObterPorIdAsync" ? Task.FromResult<Execucao?>(execucao)
                : throw new NotSupportedException(m.Name)).Servico,
            Falso<IEtapaDaExecucaoRepository>.Criar((m, _) => m.Name == "ObterPorIdAsync" ? Task.FromResult<EtapaDaExecucao?>(etapa)
                : throw new NotSupportedException(m.Name)).Servico,
            Nenhum<IDependenciaDeEtapaRepository>(),
            Falso<IEventoDeOrquestracaoRepository>.Criar((m, a) =>
            {
                if (m.Name != "AdicionarAsync") throw new NotSupportedException(m.Name);
                eventos.Add((EventoDeOrquestracao)a[0]!);
                return Task.CompletedTask;
            }).Servico,
            Falso<IUnitOfWorkDaOrquestracao>.Criar((m, _) => Neutro(m)).Servico,
            Nenhum<ISessaoDeAgenteRepository>(), Nenhum<IReservaDeWorktreeRepository>(), Nenhum<IDelegacaoRepository>(),
            Nenhum<IPlanoDaCoordenacaoRepository>());
        var motivo = $"{ControleDeContas.AguardandoRenovacao}: o provider recusou a credencial da conta Claude na sessão S000001";

        await servico.AguardarCredencialAsync(new PosseDoTrabalho(Guid.NewGuid(), 1, "teste", Guid.NewGuid()), etapa.Id, motivo);

        Assert.Equal(1, gravacoes);
        Assert.Null(encerrado);
        Assert.Equal(EstadoDaEtapa.Pronta, etapa.Estado);
        // A espera não consome tentativa: a etapa segue na mesma tentativa e com a mesma chave.
        Assert.Equal((tentativa, chave), (etapa.Tentativa, etapa.ChaveDeIdempotencia));
        Assert.Equal(EstadoDaExecucao.Pendente, execucao.Estado);
        Assert.Null(etapa.Erro);
        Assert.Null(execucao.Erro);
        var recusada = Assert.Single(eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.CredencialRecusada);
        Assert.Equal(etapa.Id, recusada.IdEtapa);
        Assert.Contains("S000001", recusada.Dados);
        Assert.DoesNotContain(eventos, e => e.Dados?.Contains("Falhou") == true);

        // Já fora de execução: nada muda.
        await servico.AguardarCredencialAsync(new PosseDoTrabalho(Guid.NewGuid(), 1, "teste", Guid.NewGuid()), etapa.Id, motivo);
        Assert.Single(eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.CredencialRecusada);

        // A retomada inicia a mesma tentativa; uma segunda recusa também não a consome.
        execucao.Iniciar(Inicio);
        etapa.Iniciar(Inicio);
        await servico.AguardarCredencialAsync(new PosseDoTrabalho(Guid.NewGuid(), 1, "teste", Guid.NewGuid()), etapa.Id, motivo);
        Assert.Equal((EstadoDaEtapa.Pronta, tentativa, chave), (etapa.Estado, etapa.Tentativa, etapa.ChaveDeIdempotencia));
    }

    // VoltarAFila só vale para a etapa interrompida, e não muda a tentativa (a retomada comum, Retomar, continua contando).
    [Fact]
    public void VoltarAFilaSoDaInterrompidaESemNovaTentativa()
    {
        var execucao = new Execucao(90, TipoDeExecucao.Tarefa, "telegram", 1001, "{}", "Pedido.", Inicio, idVersaoDoAgente: Guid.NewGuid());
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, true, PoliticaDeRetomada.ComConfirmacao, Inicio);
        etapa.TornarPronta([]);
        Assert.Throws<TransicaoInvalidaException>(etapa.VoltarAFila);
        etapa.Iniciar(Inicio);
        Assert.Throws<TransicaoInvalidaException>(etapa.VoltarAFila);
        etapa.Interromper("recusa");
        etapa.VoltarAFila();
        Assert.Equal((EstadoDaEtapa.Pronta, 1), (etapa.Estado, etapa.Tentativa));
        etapa.Iniciar(Inicio);
        etapa.Interromper("posse perdida");
        etapa.Retomar();
        Assert.Equal(2, etapa.Tentativa);
    }

    // O controle da etapa grava a volta à fila e lança a espera da conta: o processador devolve o trabalho no instante da
    // conferência, sem contar tentativa, e nada é concluído.
    [Fact]
    public async Task ControleDaEtapaDevolveAEsperaSemConcluir()
    {
        var fila = Falso<IFilaDeExecucoesAppService>.Criar((m, _) => Neutro(m));
        await using var provider = new ServiceCollection().AddSingleton(fila.Servico).BuildServiceProvider();
        var alvo = new AlvoDoTrabalhoDto(Guid.NewGuid(), 89, "E89", TipoDeExecucao.Tarefa, EstadoDaExecucao.EmExecucao, "telegram", 1001,
            Guid.NewGuid(), 1, EstadoDaEtapa.Pendente, true, PoliticaDeRetomada.ComConfirmacao, 1);
        var controle = new ExecucaoSobPosse(provider.GetRequiredService<IServiceScopeFactory>(), new TrabalhoReivindicado(Guid.NewGuid(),
            TipoDeTrabalho.AvancarExecucao, alvo.IdExecucao, alvo.IdEtapa, null, "credencial:" + Guid.NewGuid().ToString("N"), 1, 3, 4,
            DateTimeOffset.UtcNow.AddMinutes(5), "teste", Guid.NewGuid()), alvo, CancellationToken.None, () => Task.CompletedTask);
        await controle.IniciarAsync(CancellationToken.None);
        var espera = Contas().RegistrarRecusaDeCredencial(AgentKind.Claude, "S000030");

        var lancada = await Assert.ThrowsAsync<ContaIndisponivelException>(() =>
            controle.AguardarCredencialAsync(espera, CancellationToken.None));

        Assert.Equal(espera.Motivo, lancada.Message);
        Assert.Equal(espera.DisponivelEm, lancada.DisponivelEm);
        Assert.False(controle.Iniciada);
        Assert.False(controle.Concluida);
        Assert.Contains(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.AguardarCredencialAsync) &&
                                            (Guid)c.Argumentos[1]! == alvo.IdEtapa && (string)c.Argumentos[2]! == espera.Motivo);
        Assert.DoesNotContain(fila.Chamadas, c => c.Metodo == nameof(IFilaDeExecucoesAppService.ConcluirEtapaAsync));
    }

    // O aviso ao dono roda depois da gravação, e nenhuma falha dele muda a devolução: nem o timeout do HTTP, que chega como
    // TaskCanceledException sem cancelamento pedido, nem outra exceção.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AvisoQueExpiraOuFalhaNaoImpedeADevolucaoSemTentativa(bool timeout)
    {
        var ordem = new List<string>();
        var fila = Falso<IFilaDeExecucoesAppService>.Criar((m, _) =>
        {
            ordem.Add(m.Name);
            return Neutro(m);
        });
        await using var provider = new ServiceCollection().AddSingleton(fila.Servico).BuildServiceProvider();
        var alvo = new AlvoDoTrabalhoDto(Guid.NewGuid(), 89, "E89", TipoDeExecucao.Tarefa, EstadoDaExecucao.EmExecucao, "telegram", 1001,
            Guid.NewGuid(), 1, EstadoDaEtapa.Pendente, true, PoliticaDeRetomada.ComConfirmacao, 1);
        var controle = new ExecucaoSobPosse(provider.GetRequiredService<IServiceScopeFactory>(), new TrabalhoReivindicado(Guid.NewGuid(),
            TipoDeTrabalho.AvancarExecucao, alvo.IdExecucao, alvo.IdEtapa, null, "credencial:" + Guid.NewGuid().ToString("N"), 1, 3, 4,
            DateTimeOffset.UtcNow.AddMinutes(5), "teste", Guid.NewGuid()), alvo, CancellationToken.None, () => Task.CompletedTask);
        await controle.IniciarAsync(CancellationToken.None);
        var espera = Contas().RegistrarRecusaDeCredencial(AgentKind.Claude, "S000031");

        var lancada = await Assert.ThrowsAsync<ContaIndisponivelException>(() => controle.AguardarCredencialAsync(espera,
            CancellationToken.None, () =>
            {
                ordem.Add("aviso");
                return timeout
                    ? Task.FromException(new TaskCanceledException("O envio ao Telegram expirou."))
                    : Task.FromException(new HttpRequestException("Telegram fora do ar"));
            }));

        Assert.Equal(espera.DisponivelEm, lancada.DisponivelEm);
        Assert.Equal([nameof(IFilaDeExecucoesAppService.AguardarCredencialAsync), "aviso"],
            ordem.Where(m => m is "aviso" or nameof(IFilaDeExecucoesAppService.AguardarCredencialAsync)));
        Assert.False(controle.Iniciada);
        Assert.False(controle.Concluida);
    }

    // #513 (AD-170): a falha ao preparar a credencial por descritor chega ao passo pelo erro da abertura, que o registro mantém, e vira
    // espera com o motivo seguro. Não é recusa do provider: a conta não conta recusa, não avisa o dono e não fecha para as outras
    // admissões; a próxima sessão refaz o preparo do zero.
    [Fact]
    public async Task FalhaNoPreparoDaCredencialViraEsperaSemRegistrarRecusaNaConta()
    {
        var contas = Contas();
        var drivers = new FakeSessionDriverFactory
        {
            Configure = driver => driver.StartFailure = new PreparoDaCredencialDoSandboxException(
                "referência do token de longa duração recusada: arquivo ausente")
        };
        await using var registro = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance);
        var limite = new LimiteDaConta(contas, AgentKind.Claude);
        var iniciada = await registro.StartAsync(new SessionStartRequest(123, AgentKind.Claude, JobExecutionContext.General("/g"),
            Profile: AgentPermissionProfile.Plan, Observer: new ObservadorDoRoteiro(registro, 123, limite)));

        Assert.False(iniciada.Accepted);
        Assert.Equal(PreparoDaCredencialDoSandboxException.Prefixo + "referência do token de longa duração recusada: arquivo ausente",
            iniciada.Error);
        limite.Receber(iniciada.Error);
        Assert.False(limite.CredencialRecusada(iniciada.Error));
        var espera = Assert.IsType<EsperaPorCredencialDto>(limite.EsperaPorCredencial(iniciada.Error));
        Assert.Equal($"{ControleDeContas.AguardandoRenovacao} da conta Claude: referência do token de longa duração recusada: " +
            "arquivo ausente", espera.Motivo);
        Assert.Equal(0, espera.Recusas);
        Assert.Null(espera.AvisoAoDono);
        Assert.InRange(espera.DisponivelEm - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30), ControleDeContas.ReleituraDaReferencia);
        (await Ocupar(contas, escrita: true)).Dispose();
        Assert.Equal(0, credencial.Renovacoes);

        // Só a exceção tipada da abertura conta: um erro do turno que imita o texto, ou outra falha de abertura, não vira espera.
        Assert.Null(new LimiteDaConta(contas, AgentKind.Claude).EsperaPorCredencial(iniciada.Error));
        Assert.Null(new LimiteDaConta(contas, AgentKind.Claude).EsperaPorCredencial("Não foi possível iniciar a sessão do Claude."));
        // A próxima abertura do passo refaz o preparo do zero: a falha anterior não decide o desfecho dela.
        limite.AbrindoSessao();
        Assert.Null(limite.EsperaPorCredencial("Turno falhou."));
    }

    // ---- apoio ----

    private ControleDeContas Contas(int sessoes = 1, int recusasAteOAviso = OpcoesDaConta.RecusasDeCredencialPadrao,
        IUsageQuotaReader? cotas = null) => new(
        new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(sessoes, RecusasDeCredencialAteOAviso: recusasAteOAviso),
            [AgentKind.Codex] = new(sessoes, RecusasDeCredencialAteOAviso: recusasAteOAviso)
        }, cotas ?? new SemCota(), credencial, relogio);

    private static Task<IDisposable> Ocupar(ControleDeContas contas, bool escrita) =>
        contas.OcuparAsync(AgentKind.Claude, escrita, conferirCota: false, default);

    private static Task<IDisposable> OcuparCodex(ControleDeContas contas) =>
        contas.OcuparAsync(AgentKind.Codex, escrita: false, conferirCota: false, default);

    private static Task<IDisposable> OcuparCodexComCota(ControleDeContas contas) =>
        contas.OcuparAsync(AgentKind.Codex, escrita: false, conferirCota: true, default);

    // A leitura da conta no host: aceita (devolve um relatório) ou recusada com a falha programada.
    private sealed class CotaProgramada : IUsageQuotaReader
    {
        public Exception? Falha { get; set; }
        public int Leituras { get; private set; }
        // Com relógio, a leitura aceita traz cota disponível (para a admissão que confere a cota); sem ele, sem janela.
        public Func<DateTimeOffset>? Agora { get; init; }
        // O uso das janelas na leitura aceita com relógio (99: cota saturada).
        public int Usado { get; set; } = 10;

        // Com pausa, a leitura começa (conta) e só responde quando o teste a libera.
        public TaskCompletionSource? Pausa { get; set; }
        public TaskCompletionSource Iniciada { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            Leituras++;
            Iniciada.TrySetResult();
            if (Pausa is { } pausa)
            {
                Pausa = null;
                await pausa.Task;
            }
            return await Responder(agent);
        }

        public void NovaLeitura() => Iniciada = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Task<UsageReport> Responder(AgentKind agent)
        {
            if (Falha is { } falha) return Task.FromException<UsageReport>(falha);
            if (Agora is { } agora)
                return Task.FromResult(new UsageReport(agent, agora(),
                    QuotaMetric.Of(new QuotaWindow(Usado, agora().AddHours(2), TimeSpan.FromHours(5))),
                    QuotaMetric.Of(new QuotaWindow(Usado, agora().AddDays(3), TimeSpan.FromDays(7))), []));
            return Task.FromResult(new UsageReport(agent,
                DateTimeOffset.UtcNow, QuotaMetric.Unavailable("sem janela"), QuotaMetric.Unavailable("sem janela"), []));
        }
    }

    private static AgentSessionSnapshot Sessao(string id) => new(id, AgentKind.Claude, 1, JobExecutionContext.General("/tmp"),
        AgentPermissionProfile.Auto, AgentSessionState.Running, "T000001", 0, [], true, DateTimeOffset.UtcNow, null, null);

    private static T Nenhum<T>() where T : class =>
        Dante.Tests.Falso<T>.Criar((metodo, _) => throw new NotSupportedException(metodo.Name)).Servico;

    private static object? Neutro(MethodInfo metodo)
    {
        if (metodo.ReturnType == typeof(Task)) return Task.CompletedTask;
        var tipo = metodo.ReturnType.GetGenericArguments()[0];
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(tipo)
            .Invoke(null, [tipo.IsValueType ? Activator.CreateInstance(tipo) : null]);
    }

    private sealed class SemCota : IUsageQuotaReader
    {
        public Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Nenhuma leitura de cota é esperada aqui.");
    }

    private sealed class CredencialFalsa : ICredencialDoAgente
    {
        public DateTimeOffset? Vencimento { get; set; }
        public CredencialInsuficiente? Insuficiente { get; set; }
        public DateTimeOffset? Renovado { get; set; }
        public int Renovacoes { get; private set; }

        public CredencialInsuficiente? Conferir(AgentKind agente) => agente == AgentKind.Claude ? Insuficiente : null;

        // Falso: a renovação foi tentada e falhou (a credencial continua como estava).
        public bool ResultadoDaRenovacao { get; set; } = true;

        public Task<bool?> RenovarAsync(AgentKind agente, CancellationToken cancellationToken)
        {
            Renovacoes++;
            if (!ResultadoDaRenovacao) return Task.FromResult<bool?>(false);
            Insuficiente = null;
            Vencimento = Renovado;
            return Task.FromResult<bool?>(true);
        }

        public DateTimeOffset? VencimentoAtual(AgentKind agente) => agente == AgentKind.Claude ? Vencimento : null;

        // O login do Codex no host, sem vencimento: só a marca do arquivo regravado.
        public string? LoginDoCodex { get; set; }

        public string? MarcaDoLogin(AgentKind agente)
        {
            var marca = agente == AgentKind.Codex ? LoginDoCodex
                : Vencimento?.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // Uma leitura suspensa: lê a marca de agora e só a devolve quando o teste libera (o host pode trocar no meio).
            if (Interlocked.Exchange(ref leituraSuspensa, null) is { } suspensa)
            {
                suspensa.Iniciada.TrySetResult();
                suspensa.Liberada.Task.Wait(TimeSpan.FromSeconds(10));
            }
            return marca;
        }

        private LeituraSuspensa? leituraSuspensa;

        // A próxima leitura da marca fica suspensa até Liberada.
        public LeituraSuspensa SuspenderProximaLeitura() => leituraSuspensa = new LeituraSuspensa();
    }

    private sealed class LeituraSuspensa
    {
        public TaskCompletionSource Iniciada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Liberada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
