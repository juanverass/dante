using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Worker;
using Microsoft.Extensions.Configuration;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #369 (AD-96): vagas, cota e credencial por conta, compartilhadas por todas as execuções. Sem CLI, rede ou banco.
public sealed class ControleDeContasTests
{
    private static readonly DateTimeOffset Inicio = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private readonly RelogioManual relogio = new(Inicio);
    private readonly Cotas cotas;

    public ControleDeContasTests() => cotas = new Cotas(relogio);

    // #403 (AD-133): quem já tem a vaga confere a conta de novo logo antes de a etapa iniciar. Um limite recebido depois da
    // admissão fecha a conta para ela também: com a leitura do reset pendente e, depois, com o prazo gravado. A outra conta segue.
    [Fact]
    public async Task ContaAbertaEhExigidaDeNovoDepoisDaAdmissao()
    {
        using var reset = new ContaComResetPreso();
        var contas = reset.Contas;
        using var vaga = await contas.OcuparAsync(AgentKind.Codex, false, false, default);
        contas.ExigirContaAberta(AgentKind.Codex);

        var registro = contas.RegistrarLimiteAsync(AgentKind.Codex, CancellationToken.None);
        var pendente = Assert.Throws<ContaIndisponivelException>(() => contas.ExigirContaAberta(AgentKind.Codex));
        Assert.Contains("limite do provider", pendente.Message);
        Assert.False(registro.IsCompleted);
        contas.ExigirContaAberta(AgentKind.Claude);

        // A leitura do reset falha: a conta fica fechada pela espera sem reset, e a exigência continua recusando.
        reset.Dispose();
        await registro;
        Assert.Contains("limite do provider",
            Assert.Throws<ContaIndisponivelException>(() => contas.ExigirContaAberta(AgentKind.Codex)).Message);
        Assert.Single(contas.Situacao(), c => c is { Conta: AgentKind.Codex, SessoesAtivas: 1, SaturadaAte: not null });
    }

    [Fact]
    public async Task VagasSaoDaContaEVoltamNoDescarte()
    {
        var contas = Contas(claude: 2);
        var primeira = await contas.OcuparAsync(AgentKind.Claude, true, true, default);
        using var segunda = await contas.OcuparAsync(AgentKind.Claude, true, true, default);
        var cheia = await Recusa(contas, AgentKind.Claude);
        Assert.Contains("vaga", cheia.Message);
        Assert.Equal(Inicio + ControleDeContas.EsperaPorVaga, cheia.DisponivelEm);
        // A outra conta não é afetada, e descartar duas vezes libera uma vaga só.
        using var revisor = await contas.OcuparAsync(AgentKind.Codex, false, true, default);
        primeira.Dispose();
        primeira.Dispose();
        using var terceira = await contas.OcuparAsync(AgentKind.Claude, true, true, default);
        Assert.Equal(2, contas.Situacao().Single(c => c.Conta == AgentKind.Claude).SessoesAtivas);
        await Recusa(contas, AgentKind.Claude);
    }

    [Fact]
    public async Task CotaNoLimiarOuDesconhecidaNaoComecaEDevolveAVaga()
    {
        var contas = Contas();
        cotas.Sessao[AgentKind.Codex] = 95;
        var saturada = await Recusa(contas, AgentKind.Codex);
        // Reset em 2 h, mas a espera é limitada para reconsultar antes.
        Assert.Equal(Inicio + ControleDeContas.EsperaMaxima, saturada.DisponivelEm);
        cotas.Sessao[AgentKind.Codex] = null;
        relogio.Avancar(TimeSpan.FromMinutes(1));
        Assert.Equal(relogio.GetUtcNow() + ControleDeContas.Reconsulta, (await Recusa(contas, AgentKind.Codex)).DisponivelEm);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        // Com continuidade na execução, quem lê a cota é ela.
        using var vaga = await contas.OcuparAsync(AgentKind.Codex, true, conferirCota: false, default);
    }

    [Fact]
    public async Task LimiteRealSaturaAContaParaTodasMesmoComLeituraDizendoOContrario()
    {
        var contas = Contas();
        Assert.Equal(Inicio + ControleDeContas.EsperaSemReset, await contas.RegistrarLimiteAsync(AgentKind.Codex, default));
        Assert.Contains("limite do provider", (await Recusa(contas, AgentKind.Codex)).Message);
        using (await contas.OcuparAsync(AgentKind.Claude, true, true, default)) { }
        relogio.Avancar(ControleDeContas.EsperaSemReset);
        using (await contas.OcuparAsync(AgentKind.Codex, false, true, default)) { }
    }

    // #494 (AD-158): a espera pelo limite do provider diz a cota e o reset lido, no próprio Worker que recebeu o limite, sem
    // depender de reinício. Enquanto o reset é lido, o motivo diz isso; sem reset lido, diz que não foi lido.
    [Fact]
    public async Task EsperaPeloLimiteMostraACotaEOResetLido()
    {
        var contas = Contas(claude: 4);
        var portao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cotas.Portao = portao;
        cotas.Sessao[AgentKind.Claude] = 100;
        var registro = contas.RegistrarLimiteAsync(AgentKind.Claude, default);
        Assert.Contains("leitura do reset em andamento", (await Recusa(contas, AgentKind.Claude)).Message);
        portao.SetResult();
        await registro;
        cotas.Portao = null;

        var espera = await Recusa(contas, AgentKind.Claude);
        Assert.Equal("a conta Claude atingiu o limite do provider: cota 100% em sessão (limiar 95%), reset em 2026-12-17 14:00:00Z",
            espera.Message);
        // A exigência antes de abrir a sessão mostra o mesmo motivo.
        Assert.Equal(espera.Message, Assert.Throws<ContaIndisponivelException>(() => contas.ExigirContaAberta(AgentKind.Claude)).Message);

        // Sem leitura da cota, a espera diz que o reset não foi lido.
        cotas.Sessao[AgentKind.Codex] = null;
        await contas.RegistrarLimiteAsync(AgentKind.Codex, default);
        Assert.Contains("atingiu o limite do provider: reset não lido",
            Assert.Throws<ContaIndisponivelException>(() => contas.ExigirContaAberta(AgentKind.Codex)).Message);
    }

    // #494 com a #490 (AD-158 e AD-157): com a distribuição justa, quem espera na fila recebe o motivo do retrato, e ele também traz a
    // cota e o reset lidos; enquanto o reset é lido, diz isso. Sem leitura da cota, diz que o reset não foi lido.
    [Fact]
    public async Task RetratoDaDistribuicaoJustaMostraACotaEOResetLido()
    {
        var contas = Contas(claude: 4);
        var portao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cotas.Portao = portao;
        cotas.Sessao[AgentKind.Claude] = 100;
        var registro = contas.RegistrarLimiteAsync(AgentKind.Claude, default);
        Assert.Contains("(leitura do reset em andamento)", Motivo(contas.Retratar(), AgentKind.Claude));
        portao.SetResult();
        var ate = await registro;
        cotas.Portao = null;

        Assert.Equal($"{ControleDeContas.AguardandoVaga}: a conta Claude atingiu o limite do provider até {ate:yyyy-MM-dd HH:mm} UTC " +
            "(cota 100% em sessão (limiar 95%), reset em 2026-12-17 14:00:00Z)", Motivo(contas.Retratar(), AgentKind.Claude));
        // A reivindicação vê o mesmo motivo que o registro de espera.
        using (var reserva = contas.ReservarParaReivindicacao())
            Assert.Equal(Motivo(contas.Retratar(), AgentKind.Claude), reserva.Retrato.Contas.Single(c => c.Conta == AgentKind.Claude).Motivo);

        cotas.Sessao[AgentKind.Codex] = null;
        await contas.RegistrarLimiteAsync(AgentKind.Codex, default);
        Assert.Contains("atingiu o limite do provider até", Motivo(contas.Retratar(), AgentKind.Codex));
        Assert.Contains("(reset não lido", Motivo(contas.Retratar(), AgentKind.Codex));

        static string? Motivo(RetratoDasContas retrato, AgentKind conta) => retrato.Contas.Single(c => c.Conta == conta).Motivo;
    }

    [Fact]
    public async Task LimiteFechaAContaNaHoraEEnquantoOResetEstaSendoLido()
    {
        var contas = Contas(claude: 4);
        var portao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cotas.Portao = portao;
        cotas.Sessao[AgentKind.Claude] = 100;
        var registro = contas.RegistrarLimiteAsync(AgentKind.Claude, default);
        Assert.False(registro.IsCompleted);
        // Sem prazo ainda: a conta fica fechada e reconsulta em pouco tempo; tentativas simultâneas também são recusadas.
        var recusas = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Recusa(contas, AgentKind.Claude)));
        Assert.All(recusas, r => Assert.Equal(Inicio + ControleDeContas.EsperaPorVaga, r.DisponivelEm));
        Assert.Equal(Inicio + ControleDeContas.EsperaPorVaga, contas.Situacao().Single(c => c.Conta == AgentKind.Claude).SaturadaAte);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        portao.SetResult();
        Assert.Equal(Inicio.AddHours(2), await registro);
        Assert.Equal(Inicio + ControleDeContas.EsperaMaxima, (await Recusa(contas, AgentKind.Claude)).DisponivelEm);
    }

    [Fact]
    public async Task DoisLimitesSeguidosNuncaEncurtamOPrazoValido()
    {
        var contas = Contas();
        cotas.Sessao[AgentKind.Codex] = 100;
        Assert.Equal(Inicio.AddHours(2), await contas.RegistrarLimiteAsync(AgentKind.Codex, default));
        // A segunda leitura não mostra reset: a espera curta não substitui o prazo já conhecido.
        cotas.Sessao[AgentKind.Codex] = 10;
        relogio.Avancar(TimeSpan.FromMinutes(1));
        Assert.Equal(Inicio.AddHours(2), await contas.RegistrarLimiteAsync(AgentKind.Codex, default));
        // Um segundo limite com a leitura pendente também não reabre a conta quando o primeiro termina.
        var portao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cotas.Portao = portao;
        var pendente = contas.RegistrarLimiteAsync(AgentKind.Codex, default);
        relogio.Avancar(TimeSpan.FromHours(2));
        Assert.Contains("limite do provider", (await Recusa(contas, AgentKind.Codex)).Message);
        portao.SetResult();
        Assert.Equal(relogio.GetUtcNow() + ControleDeContas.EsperaSemReset, await pendente);
        await Recusa(contas, AgentKind.Codex);
    }

    // #403 (AD-133): cada recusa vista pelo driver é um limite novo do passo. O segundo 429 depois de expirado o prazo do primeiro
    // (o Codex recebe 429, tenta de novo e recebe outro) fecha a conta de novo e relê o reset; as repetições da mesma recusa
    // (evento do turno, falha do registro, texto final) não abrem outra leitura.
    [Fact]
    public async Task SegundaRecusaDoPassoComOPrimeiroPrazoExpiradoFechaAContaDeNovo()
    {
        const string limite429 = "429 Too Many Requests: usage limit reached.";
        var contas = Contas(codex: 4);
        var limite = new Dante.Worker.Execucoes.LimiteDaConta(contas, AgentKind.Codex);
        cotas.Sessao[AgentKind.Codex] = 100;
        limite.Recusa(limite429);
        Assert.Equal(Inicio.AddHours(2), await limite.Registrar(null)!);
        // Repetições da mesma recusa: nenhuma leitura nova.
        limite.Receber(limite429);
        Assert.Equal(Inicio.AddHours(2), await limite.Registrar(limite429)!);
        Assert.Equal(1, cotas.Leituras);

        // O prazo passa e a conta volta a admitir.
        relogio.Avancar(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
        cotas.Sessao[AgentKind.Codex] = 10;
        using (await contas.OcuparAsync(AgentKind.Codex, false, true, default)) { }
        var leiturasAntes = cotas.Leituras;

        // Segunda recusa real no mesmo passo, com a leitura do reset presa: a conta fecha já na chamada.
        var portao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cotas.Portao = portao;
        cotas.Sessao[AgentKind.Codex] = 100;
        limite.Recusa(limite429);
        Assert.Contains("limite do provider", (await SemCota(contas, AgentKind.Codex)).Message);
        var registro = limite.Registrar(null)!;
        Assert.False(registro.IsCompleted);
        portao.SetResult();
        Assert.Equal(relogio.GetUtcNow().AddHours(2), await registro);
        Assert.Equal(1, cotas.Leituras - leiturasAntes);
        await Recusa(contas, AgentKind.Codex);
    }

    // #403 (AD-133): uma recusa nova com o prazo anterior ainda válido relê o reset, e um reset posterior mais longo vale; um mais
    // curto nunca encurta o prazo. O registro do passo devolve o maior prazo de todas as leituras.
    [Fact]
    public async Task RecusaNovaComPrazoValidoGuardaOResetMaisLongo()
    {
        const string limite429 = "429 Too Many Requests: usage limit reached.";
        var contas = Contas(codex: 4);
        var limite = new Dante.Worker.Execucoes.LimiteDaConta(contas, AgentKind.Codex);
        cotas.Sessao[AgentKind.Codex] = 100;
        cotas.Reset = TimeSpan.FromMinutes(30);
        limite.Recusa(limite429);
        Assert.Equal(Inicio.AddMinutes(30), await limite.Registrar(null)!);

        relogio.Avancar(TimeSpan.FromMinutes(5));
        cotas.Reset = TimeSpan.FromHours(3);
        limite.Recusa(limite429);
        Assert.Equal(relogio.GetUtcNow().AddHours(3), await limite.Registrar(null)!);
        Assert.Equal(relogio.GetUtcNow().AddHours(3), contas.Situacao().Single(c => c.Conta == AgentKind.Codex).SaturadaAte);

        // Uma terceira recusa com reset curto não encurta o prazo.
        cotas.Reset = TimeSpan.FromMinutes(10);
        limite.Recusa(limite429);
        Assert.Equal(relogio.GetUtcNow().AddHours(3), await limite.Registrar(null)!);
        Assert.Equal(3, cotas.Leituras);
        // Texto que não é limite não registra nada.
        limite.Recusa("stream disconnected");
        Assert.Equal(3, cotas.Leituras);
    }

    // #403 (AD-133): com o leitor compartilhado real, dois limites sobrepostos leem o reset duas vezes. A primeira leitura, presa,
    // começou antes do segundo limite: seu resultado (reset curto) não serve à segunda, que lê de novo e guarda o reset mais longo.
    // A conta nunca reabre no primeiro prazo.
    [Fact]
    public async Task DoisLimitesSobrepostosComOLeitorCompartilhadoGuardamOSegundoResetMaisLongo()
    {
        var leitor = new LeitorDeCotaCompartilhado(cotas, relogio);
        var contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(4), [AgentKind.Codex] = new(4)
        }, leitor, relogio: relogio);
        var portao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cotas.Portao = portao;
        cotas.Sessao[AgentKind.Codex] = 100;
        cotas.Resets.Enqueue(TimeSpan.FromMinutes(30));
        cotas.Resets.Enqueue(TimeSpan.FromHours(3));
        var primeiro = contas.RegistrarLimiteAsync(AgentKind.Codex, default);
        await Eventually(async () => cotas.Leituras == 1);
        // O segundo limite chega com a primeira leitura ainda presa e espera a vez no leitor compartilhado.
        var segundo = contas.RegistrarLimiteAsync(AgentKind.Codex, default);
        Assert.Contains("limite do provider", (await SemCota(contas, AgentKind.Codex)).Message);
        portao.SetResult();

        // O leitor libera a vez antes de cada registro gravar o prazo, então a segunda leitura pode gravar as 3 horas antes da
        // primeira: o primeiro registro devolve o prazo da conta depois da sua leitura, 30 minutos ou já as 3 horas. O segundo e
        // a conta ficam sempre com as 3 horas.
        Assert.Contains(await primeiro.WaitAsync(TimeSpan.FromSeconds(10)), new[] { Inicio.AddMinutes(30), Inicio.AddHours(3) });
        Assert.Equal(Inicio.AddHours(3), await segundo.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, cotas.Leituras);
        Assert.Equal(Inicio.AddHours(3), contas.Situacao().Single(c => c.Conta == AgentKind.Codex).SaturadaAte);
        relogio.Avancar(TimeSpan.FromMinutes(31));
        Assert.Contains("limite do provider", (await SemCota(contas, AgentKind.Codex)).Message);
    }

    // #403 (AD-133): uma leitura em curso quando Esquecer é chamado responde a quem a pediu, mas não é guardada para a seguinte.
    [Fact]
    public async Task LeituraEmCursoDuranteEsquecerNaoServeAQuemVemDepois()
    {
        var leitor = new LeitorDeCotaCompartilhado(cotas, relogio);
        var portao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cotas.Portao = portao;
        var antiga = leitor.ReadAsync(AgentKind.Claude);
        await Eventually(async () => cotas.Leituras == 1);
        leitor.Esquecer(AgentKind.Claude);
        var nova = leitor.ReadAsync(AgentKind.Claude);
        portao.SetResult();
        await antiga;
        await nova;
        Assert.Equal(2, cotas.Leituras);
        // Depois dela, a leitura nova é compartilhada como antes.
        await leitor.ReadAsync(AgentKind.Claude);
        Assert.Equal(2, cotas.Leituras);
    }

    // #403 (AD-133): uma repetição vista fora do driver (evento, registro, texto final) depois de expirado o prazo do limite anterior
    // do passo é outro limite: fecha a conta de novo e relê o reset, também no mesmo turno.
    [Fact]
    public async Task LimiteRecebidoComOPrazoAnteriorExpiradoFechaAContaDeNovo()
    {
        const string limite429 = "429 Too Many Requests: usage limit reached.";
        var contas = Contas(codex: 4);
        var limite = new Dante.Worker.Execucoes.LimiteDaConta(contas, AgentKind.Codex);
        cotas.Sessao[AgentKind.Codex] = 100;
        limite.Recusa(limite429);
        Assert.Equal(Inicio.AddHours(2), await limite.Registrar(null)!);
        relogio.Avancar(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
        Assert.Null(contas.LimiteDoProviderAte(AgentKind.Codex));

        limite.Receber(limite429);
        Assert.Contains("limite do provider", (await SemCota(contas, AgentKind.Codex)).Message);
        Assert.Equal(relogio.GetUtcNow().AddHours(2), await limite.Registrar(null)!);
        Assert.Equal(2, cotas.Leituras);
    }

    // #403 (AD-133): a saturação da conta e a causa da falha atual são coisas separadas. Um 429 num turno que terminou bem (o
    // provider tentou de novo) deixa a conta fechada, mas a falha comum do turno seguinte não é limite; o erro genérico no turno
    // que trouxe o limite continua sendo.
    [Fact]
    public async Task LimiteDeUmTurnoConcluidoNaoEhACausaDaFalhaSeguinte()
    {
        const string limite429 = "429 Too Many Requests: usage limit reached.";
        var contas = Contas(codex: 4);
        var limite = new Dante.Worker.Execucoes.LimiteDaConta(contas, AgentKind.Codex);
        cotas.Sessao[AgentKind.Codex] = 100;
        limite.Recusa(limite429);
        await limite.Registrar(null)!;
        // O turno terminou bem; outro turno (ou a validação) falha por outra causa.
        limite.IniciarTurno();
        Assert.Null(limite.Registrar("stream disconnected before completion"));
        Assert.Null(limite.Registrar("Turno falhou."));
        Assert.Null(limite.Erro);
        Assert.NotNull(contas.LimiteDoProviderAte(AgentKind.Codex));
        Assert.Equal(1, cotas.Leituras);

        // No turno seguinte, o limite chega e o fim do turno é genérico: o desfecho é o do limite, que relê o reset.
        limite.IniciarTurno();
        limite.Receber(limite429);
        Assert.Equal(limite429, limite.Erro);
        Assert.NotNull(limite.Registrar("Turno falhou."));
        Assert.Equal(2, cotas.Leituras);
    }

    [Fact]
    public async Task LeituraDoResetQueFalhaOuEhCanceladaFechaAContaPelaEsperaSemReset()
    {
        var contas = Contas();
        cotas.Sessao[AgentKind.Codex] = null;
        Assert.Equal(Inicio + ControleDeContas.EsperaSemReset, await contas.RegistrarLimiteAsync(AgentKind.Codex, default));
        relogio.Avancar(ControleDeContas.EsperaSemReset);
        cotas.Sessao[AgentKind.Codex] = 10;
        using (await contas.OcuparAsync(AgentKind.Codex, false, true, default)) { }
        cotas.Portao = new TaskCompletionSource();
        using var cancelada = new CancellationTokenSource();
        var registro = contas.RegistrarLimiteAsync(AgentKind.Codex, cancelada.Token);
        await cancelada.CancelAsync();
        Assert.Equal(relogio.GetUtcNow() + ControleDeContas.EsperaSemReset, await registro);
        await Recusa(contas, AgentKind.Codex);
    }

    [Fact]
    public async Task LimiteRecebidoDuranteALeituraDaAdmissaoRecusaAAdmissao()
    {
        var contas = Contas(claude: 2);
        Task<DateTimeOffset>? registro = null;
        // Outra execução recebe o limite enquanto esta admissão ainda lê a cota, que diz haver folga.
        cotas.AoLer = () =>
        {
            cotas.AoLer = null;
            registro = contas.RegistrarLimiteAsync(AgentKind.Claude, default);
        };
        Assert.Contains("limite do provider", (await Recusa(contas, AgentKind.Claude)).Message);
        await registro!;
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    // A continuidade decide a cota da escrita (conferirCota falso), mas não o limite real do provider: com o reset ainda em
    // leitura, com prazo válido e com o limite chegando durante a renovação da credencial, a admissão é recusada.
    [Fact]
    public async Task LimiteRealRecusaTambemQuandoAContinuidadeDecideACota()
    {
        var credencial = new Credencial();
        var contas = Contas(claude: 4, credencial: credencial);
        var portao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cotas.Portao = portao;
        cotas.Sessao[AgentKind.Claude] = 100;
        var registro = contas.RegistrarLimiteAsync(AgentKind.Claude, default);
        foreach (var escrita in new[] { true, false })
        {
            var pendente = await SemCota(contas, escrita);
            Assert.Contains("limite do provider", pendente.Message);
            Assert.Equal(Inicio + ControleDeContas.EsperaPorVaga, pendente.DisponivelEm);
        }
        portao.SetResult();
        Assert.Equal(Inicio.AddHours(2), await registro);
        cotas.Portao = null;
        Assert.Equal(Inicio + ControleDeContas.EsperaMaxima, (await SemCota(contas, escrita: true)).DisponivelEm);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));

        // O limite chega durante a renovação da credencial de uma escrita sem conferência de cota.
        relogio.Avancar(TimeSpan.FromHours(2));
        cotas.Sessao[AgentKind.Claude] = 10;
        Task<DateTimeOffset>? outro = null;
        credencial.VenceEm = Inicio.AddHours(2).AddMinutes(20);
        credencial.AoRenovar = c =>
        {
            c.VenceEm = null;
            outro = contas.RegistrarLimiteAsync(AgentKind.Claude, default);
            return true;
        };
        Assert.Contains("limite do provider", (await SemCota(contas, escrita: true)).Message);
        Assert.Equal(1, credencial.Renovacoes);
        await outro!;
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    [Fact]
    public async Task LeituraDeCotaEhCompartilhadaPorPoucoTempoEFalhaNaoEhGuardada()
    {
        var leitor = new LeitorDeCotaCompartilhado(cotas, relogio);
        var leituras = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => leitor.ReadAsync(AgentKind.Claude)));
        Assert.Single(leituras.Distinct());
        Assert.Equal(1, cotas.Leituras);
        leitor.Esquecer(AgentKind.Claude);
        await leitor.ReadAsync(AgentKind.Claude);
        relogio.Avancar(LeitorDeCotaCompartilhado.ValidadePadrao);
        cotas.Sessao[AgentKind.Claude] = null;
        await Assert.ThrowsAsync<UsageQueryException>(() => leitor.ReadAsync(AgentKind.Claude));
        cotas.Sessao[AgentKind.Claude] = 10;
        await leitor.ReadAsync(AgentKind.Claude);
        Assert.Equal(4, cotas.Leituras);
    }

    [Fact]
    public async Task CredencialPertoDoVencimentoEsperaARenovacaoDoHost()
    {
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(40) };
        var contas = Contas(credencial: credencial);
        var longe = await Recusa(contas, AgentKind.Claude);
        Assert.Equal(Inicio.AddMinutes(40) - ControleDeContas.JanelaDeRenovacao, longe.DisponivelEm);
        // A revisão não recebe credencial do host: não espera por ela.
        using (await contas.OcuparAsync(AgentKind.Claude, escrita: false, true, default)) { }
        // Na janela de renovação, a leitura de cota usa a CLI do host, que renova o login.
        relogio.Avancar(TimeSpan.FromMinutes(37));
        cotas.AoLer = () => credencial.VenceEm = null;
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        credencial.VenceEm = relogio.GetUtcNow().AddMinutes(-1);
        cotas.AoLer = null;
        Assert.Equal(relogio.GetUtcNow() + ControleDeContas.Reconsulta, (await Recusa(contas, AgentKind.Claude)).DisponivelEm);
    }

    [Fact]
    public async Task CredencialCurtaEhRenovadaNoHostAntesDeDespacharASessao()
    {
        // AD-141: 40 min de validade não cobrem a sessão; o host renova antes, sem esperar a janela da CLI.
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(40), AoRenovar = c => { c.VenceEm = null; return true; } };
        var contas = Contas(credencial: credencial);
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(1, credencial.Renovacoes);
        Assert.Equal(0, cotas.Leituras);
        // Credencial válida não renova de novo.
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(1, credencial.Renovacoes);
    }

    [Fact]
    public async Task RenovacoesConcorrentesDaMesmaContaSaoSerializadasEUmaSoTrocaORefreshToken()
    {
        var liberar = new TaskCompletionSource();
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(10) };
        var emCurso = 0;
        var maximo = 0;
        credencial.AoRenovarAsync = async c =>
        {
            maximo = Math.Max(maximo, Interlocked.Increment(ref emCurso));
            await liberar.Task;
            c.VenceEm = null;
            Interlocked.Decrement(ref emCurso);
            return true;
        };
        var contas = Contas(claude: 4, credencial: credencial);
        var pedidos = Enumerable.Range(0, 4).Select(_ => contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)).ToArray();
        await Task.Delay(50);
        liberar.SetResult();
        foreach (var vaga in await Task.WhenAll(pedidos)) vaga.Dispose();
        Assert.Equal((1, 1), (credencial.Renovacoes, maximo));
    }

    [Fact]
    public async Task RenovacaoEsperaAsEscritasAtivasPorqueATrocaRevogaOTokenDelas()
    {
        var credencial = new Credencial { AoRenovar = c => { c.VenceEm = null; return true; } };
        var contas = Contas(claude: 3, credencial: credencial);
        var ativa = await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default);
        // A revisão não leva a credencial do host e não segura a renovação.
        using var revisao = await contas.OcuparAsync(AgentKind.Claude, escrita: false, conferirCota: false, default);
        credencial.VenceEm = Inicio.AddMinutes(20);
        var espera = await Recusa(contas, AgentKind.Claude);
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, espera.Message);
        Assert.Contains("1 sessão(ões) de escrita", espera.Message);
        Assert.Equal(Inicio + ControleDeContas.EsperaPorSessoesAtivas, espera.DisponivelEm);
        Assert.Equal(0, credencial.Renovacoes);
        // Escrita recusada não conta como ativa; terminada a ativa, a próxima renova e começa.
        ativa.Dispose();
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(1, credencial.Renovacoes);
    }

    [Fact]
    public async Task ConferenciaEReservaDaEscritaSaoAtomicasDianteDaRenovacao()
    {
        // O intervalo exato do TOCTOU: a primeira aquisição conferiu uma credencial que ainda serve e para antes de devolver a
        // resposta. A credencial cruza o limiar, e a segunda chega querendo renovar.
        using var conferiu = new SemaphoreSlim(0);
        using var seguir = new ManualResetEventSlim();
        var conferencias = 0;
        var credencial = new Credencial { AoRenovar = c => { c.VenceEm = null; return true; } };
        credencial.AposConferir = () =>
        {
            if (Interlocked.Increment(ref conferencias) != 1) return;
            conferiu.Release();
            Assert.True(seguir.Wait(TimeSpan.FromSeconds(30)));
        };
        var contas = Contas(claude: 2, credencial: credencial);
        var primeira = Task.Run(() => contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default));
        Assert.True(await conferiu.WaitAsync(TimeSpan.FromSeconds(30)));
        credencial.VenceEm = Inicio.AddMinutes(20);
        // Sem cota a ler, a chamada roda até o semáforo da conta antes de devolver a tarefa.
        var segunda = contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default);
        Assert.False(segunda.IsCompleted);
        Assert.Equal((1, 0), (Volatile.Read(ref conferencias), credencial.Renovacoes));
        seguir.Set();
        var escrita = await primeira;
        // A escrita reservada primeiro segura a renovação até o descarte.
        Assert.Contains("1 sessão(ões) de escrita", (await Assert.ThrowsAsync<ContaIndisponivelException>(() => segunda)).Message);
        Assert.Equal(0, credencial.Renovacoes);
        escrita.Dispose();
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(1, credencial.Renovacoes);
    }

    [Fact]
    public async Task NenhumaEscritaComecaDuranteARenovacaoMesmoComACredencialJaServindo()
    {
        var renovando = new TaskCompletionSource();
        var terminar = new TaskCompletionSource();
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(20) };
        credencial.AoRenovarAsync = async c =>
        {
            // O arquivo já tem o login novo, mas a troca ainda não terminou.
            c.VenceEm = null;
            renovando.SetResult();
            await terminar.Task;
            return true;
        };
        var contas = Contas(claude: 3, credencial: credencial);
        var primeira = contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default);
        await renovando.Task;
        var segunda = contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default);
        // Quem desiste da espera devolve a vaga e não fica contado como escrita.
        using var desistencia = new CancellationTokenSource();
        var cancelada = contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, desistencia.Token);
        await desistencia.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelada);
        Assert.False(primeira.IsCompleted);
        Assert.False(segunda.IsCompleted);
        terminar.SetResult();
        (await primeira).Dispose();
        (await segunda).Dispose();
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        // Sem reserva esquecida: a próxima credencial curta volta a renovar.
        credencial.AoRenovarAsync = c => { c.VenceEm = null; return Task.FromResult(true); };
        credencial.VenceEm = Inicio.AddMinutes(20);
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(2, credencial.Renovacoes);
    }

    [Fact]
    public async Task RenovacaoCanceladaOuComErroNaoDeixaReservaNemTravaAConta()
    {
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(20) };
        var contas = Contas(credencial: credencial);
        foreach (Exception erro in new Exception[] { new OperationCanceledException(), new InvalidOperationException("falha") })
        {
            credencial.AoRenovarAsync = _ => Task.FromException<bool>(erro);
            Assert.Same(erro, await Record.ExceptionAsync(() => contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)));
            Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        }
        credencial.AoRenovarAsync = c => { c.VenceEm = null; return Task.FromResult(true); };
        using (await contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, default)) { }
        Assert.Equal(3, credencial.Renovacoes);
    }

    [Fact]
    public async Task RenovacaoQueFalhaEsperaComMotivoDeCredencialSemRepetirATroca()
    {
        var credencial = new Credencial { VenceEm = Inicio.AddMinutes(30), AoRenovar = _ => false };
        var contas = Contas(credencial: credencial);
        var recusa = await Recusa(contas, AgentKind.Claude);
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, recusa.Message);
        Assert.Equal(Inicio + ControleDeContas.EsperaAposFalhaDaRenovacao, recusa.DisponivelEm);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        // Dentro da espera, ninguém troca o refresh token de novo; depois dela, tenta outra vez.
        relogio.Avancar(TimeSpan.FromMinutes(5));
        await Recusa(contas, AgentKind.Claude);
        Assert.Equal(1, credencial.Renovacoes);
        relogio.Avancar(ControleDeContas.EsperaAposFalhaDaRenovacao);
        credencial.AoRenovar = c => { c.VenceEm = null; return true; };
        using (await contas.OcuparAsync(AgentKind.Claude, true, true, default)) { }
        Assert.Equal(2, credencial.Renovacoes);
    }

    [Fact]
    public void CredencialDoSandboxInformaOVencimentoSemOToken()
    {
        if (!OperatingSystem.IsLinux()) return;
        var pasta = Directory.CreateTempSubdirectory("dante-conta-").FullName;
        try
        {
            var origem = Path.Combine(pasta, "credencial.json");
            File.WriteAllText(origem, "{\"claudeAiOauth\":{\"accessToken\":\"segredo-de-teste\",\"expiresAt\":" +
                Inicio.AddMinutes(30).ToUnixTimeMilliseconds() + "}}");
            var sandbox = new SandboxDeSo(new OpcoesSandboxDeSo
            {
                RaizDoEstado = "/tmp/dante-sb", HomeDoHost = pasta,
                Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor>
                {
                    [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude(pasta) with { OrigemDaCredencial = origem }
                }
            }, new SemExecutavel(), relogio);
            var recusa = sandbox.Conferir(AgentKind.Claude)!;
            Assert.Equal(Inicio.AddMinutes(30), recusa.VenceEm);
            Assert.DoesNotContain("segredo-de-teste", recusa.Motivo);
            Assert.Null(sandbox.Conferir(AgentKind.Codex));
        }
        finally
        {
            Directory.Delete(pasta, true);
        }
    }

    [Fact]
    public void OpcoesDasContasSaoConservadorasERecusamValorInvalido()
    {
        var padrao = WorkerComposition.OpcoesDasContas(new ConfigurationBuilder().Build());
        Assert.All(padrao.Values, o => Assert.Equal(new OpcoesDaConta(1, 95), o));
        var lidas = WorkerComposition.OpcoesDasContas(Configuracao(("Orquestracao:Contas:Claude:SessoesSimultaneas", "4"),
            ("Orquestracao:Contas:Codex:LimiarPercentual", "90")));
        Assert.Equal((new OpcoesDaConta(4), new OpcoesDaConta(1, 90)), (lidas[AgentKind.Claude], lidas[AgentKind.Codex]));
        foreach (var (chave, valor) in new[] { ("Claude:SessoesSimultaneas", "0"), ("Claude:SessoesSimultaneas", "17"),
                     ("Codex:LimiarPercentual", "101"), ("claude:SessoesSimultaneas", "2"), ("Outro:SessoesSimultaneas", "2") })
            Assert.Throws<ArgumentException>(() => WorkerComposition.OpcoesDasContas(Configuracao(("Orquestracao:Contas:" + chave, valor))));
    }

    // #511 (AD-168): RecusasDeCredencialAteOAviso é lida por conta, com padrão 3, e aceita só de 1 a 100.
    [Fact]
    public void RecusasDeCredencialAteOAvisoELidaPorContaComPadraoEFaixa()
    {
        Assert.Equal(3, OpcoesDaConta.RecusasDeCredencialPadrao);
        Assert.All(WorkerComposition.OpcoesDasContas(new ConfigurationBuilder().Build()).Values,
            o => Assert.Equal(3, o.RecusasDeCredencialAteOAviso));
        Assert.Equal(3, new OpcoesDaConta().RecusasDeCredencialAteOAviso);

        var lidas = WorkerComposition.OpcoesDasContas(Configuracao(("Orquestracao:Contas:Claude:RecusasDeCredencialAteOAviso", "7")));
        Assert.Equal((7, 3), (lidas[AgentKind.Claude].RecusasDeCredencialAteOAviso, lidas[AgentKind.Codex].RecusasDeCredencialAteOAviso));
        Assert.Equal(new OpcoesDaConta(RecusasDeCredencialAteOAviso: 7), lidas[AgentKind.Claude]);
        lidas = WorkerComposition.OpcoesDasContas(Configuracao(("Orquestracao:Contas:Codex:RecusasDeCredencialAteOAviso", "5"),
            ("Orquestracao:Contas:Codex:SessoesSimultaneas", "2")));
        Assert.Equal((3, new OpcoesDaConta(2, RecusasDeCredencialAteOAviso: 5)), (lidas[AgentKind.Claude].RecusasDeCredencialAteOAviso,
            lidas[AgentKind.Codex]));

        foreach (var extremo in new[] { 1, 100 })
        foreach (var conta in new[] { "Claude", "Codex" })
        {
            var opcoes = WorkerComposition.OpcoesDasContas(Configuracao(
                ($"Orquestracao:Contas:{conta}:RecusasDeCredencialAteOAviso", extremo.ToString())));
            Assert.Equal(extremo, opcoes[Enum.Parse<AgentKind>(conta)].RecusasDeCredencialAteOAviso);
            new OpcoesDaConta(RecusasDeCredencialAteOAviso: extremo).Validar();
        }

        foreach (var invalido in new[] { 0, 101, -1 })
        {
            foreach (var conta in new[] { "Claude", "Codex" })
                Assert.Contains("RecusasDeCredencialAteOAviso", Assert.Throws<ArgumentException>(() => WorkerComposition.OpcoesDasContas(
                    Configuracao(($"Orquestracao:Contas:{conta}:RecusasDeCredencialAteOAviso", invalido.ToString())))).Message);
            Assert.Throws<ArgumentException>(() => new OpcoesDaConta(RecusasDeCredencialAteOAviso: invalido).Validar());
        }
    }

    private ControleDeContas Contas(int claude = 1, int codex = 1, ICredencialDoAgente? credencial = null) =>
        new(new Dictionary<AgentKind, OpcoesDaConta> { [AgentKind.Claude] = new(claude), [AgentKind.Codex] = new(codex) }, cotas,
            credencial, relogio);

    // Com prazo: uma admissão que esperaria a leitura presa falha em vez de travar o teste.
    private static Task<ContaIndisponivelException> Recusa(ControleDeContas contas, AgentKind conta) =>
        Assert.ThrowsAsync<ContaIndisponivelException>(() => contas.OcuparAsync(conta, true, true, default)
            .WaitAsync(TimeSpan.FromSeconds(10)));

    private static Task<ContaIndisponivelException> SemCota(ControleDeContas contas, bool escrita) =>
        Assert.ThrowsAsync<ContaIndisponivelException>(() => contas.OcuparAsync(AgentKind.Claude, escrita, conferirCota: false,
            default).WaitAsync(TimeSpan.FromSeconds(10)));

    // Sem conferir cota: a recusa só pode vir do limite real (ou da vaga), nunca de uma leitura presa.
    private static Task<ContaIndisponivelException> SemCota(ControleDeContas contas, AgentKind conta) =>
        Assert.ThrowsAsync<ContaIndisponivelException>(() => contas.OcuparAsync(conta, false, conferirCota: false,
            default).WaitAsync(TimeSpan.FromSeconds(10)));

    private static IConfiguration Configuracao(params (string, string)[] valores) => new ConfigurationBuilder()
        .AddInMemoryCollection(valores.Select(v => KeyValuePair.Create<string, string?>(v.Item1, v.Item2))).Build();

    private sealed class Credencial : ICredencialDoAgente
    {
        private int renovacoes;
        public DateTimeOffset? VenceEm { get; set; }
        // Nulos: o host não renova (padrão da interface).
        public Func<Credencial, bool>? AoRenovar { get; set; }
        public Func<Credencial, Task<bool>>? AoRenovarAsync { get; set; }
        public int Renovacoes => renovacoes;

        // Roda depois de ler a credencial e antes de devolver a resposta.
        public Action? AposConferir { get; set; }

        public CredencialInsuficiente? Conferir(AgentKind agente)
        {
            var resposta = agente == AgentKind.Claude && VenceEm is { } em
                ? new CredencialInsuficiente("O access token vence em breve.", em) : null;
            AposConferir?.Invoke();
            return resposta;
        }

        public async Task<bool?> RenovarAsync(AgentKind agente, CancellationToken cancellationToken)
        {
            if (AoRenovar is null && AoRenovarAsync is null) return null;
            Interlocked.Increment(ref renovacoes);
            return AoRenovarAsync is not null ? await AoRenovarAsync(this) : AoRenovar!(this);
        }
    }

    private sealed class SemExecutavel : Dante.Infrastructure.Agentes.IAgentExecutableResolver
    {
        public string? Resolve(AgentKind agent) => null;
    }

    private sealed class Cotas(TimeProvider relogio) : IUsageQuotaReader
    {
        private int leituras;
        public Dictionary<AgentKind, decimal?> Sessao { get; } = new() { [AgentKind.Claude] = 10, [AgentKind.Codex] = 10 };
        public Action? AoLer { get; set; }
        // Segura a leitura até ser concluído (leitura do reset em curso).
        public TaskCompletionSource? Portao { get; set; }
        // Quanto falta para a janela da sessão voltar, a partir da leitura.
        public TimeSpan Reset { get; set; } = TimeSpan.FromHours(2);
        // Resets das próximas leituras, um por leitura, na ordem em que terminam; vazia, vale Reset.
        public System.Collections.Concurrent.ConcurrentQueue<TimeSpan> Resets { get; } = new();
        public int Leituras => leituras;

        public async Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref leituras);
            await Task.Yield();
            if (Portao is { } portao) await portao.Task.WaitAsync(cancellationToken);
            AoLer?.Invoke();
            var agora = relogio.GetUtcNow();
            var reset = Resets.TryDequeue(out var proximo) ? proximo : Reset;
            return Sessao[agent] is { } uso
                ? new UsageReport(agent, agora, QuotaMetric.Of(new(uso, agora + reset, TimeSpan.FromHours(5))),
                    QuotaMetric.Of(new(5, agora.AddDays(3), TimeSpan.FromDays(7))), [])
                : throw new UsageQueryException(UsageQueryFailure.Timeout, "sem leitura");
        }
    }
}
