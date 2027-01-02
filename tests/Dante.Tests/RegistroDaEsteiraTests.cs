using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Tests.RelatorioDaEsteiraTests;
using EstadoDaExecucao = Dante.Domain.Execucoes.EstadoDaExecucao;

namespace Dante.Tests;

// #478 (AD-153): o que alimenta o relatório. Os motivos vêm das saídas reais dos produtores; só a mudança é gravada, e só depois de
// gravada ela conta; a gravação que falhou é refeita na volta seguinte. Sem banco: o ledger é um dublê que separa o gravado do pendente.
public sealed class RegistroDaEsteiraTests
{
    private const string Credencial = ControleDeContas.AguardandoRenovacao;
    private const string Vaga = ControleDeContas.AguardandoVaga;

    public static TheoryData<string?, string?, MotivoDaOciosidade, AgentKind?> Andamentos => new()
    {
        // A espera pela credencial chega sem o prefixo "na fila:"; o provedor vem do último erro do trabalho na fila.
        { Credencial, $"{Credencial} da conta Claude: a credencial vence em 10 min", MotivoDaOciosidade.Credencial, AgentKind.Claude },
        { Credencial, null, MotivoDaOciosidade.Credencial, null },
        { $"na fila: {Vaga}: a conta Codex atingiu o limite do provider até 2026-12-20 10:00 UTC", null, MotivoDaOciosidade.Cota, AgentKind.Codex },
        { "na fila: a conta Claude atingiu o limite do provider na revisão", null, MotivoDaOciosidade.Cota, AgentKind.Claude },
        { "na fila: conta Claude: janela de 5 h em 97%", null, MotivoDaOciosidade.Cota, AgentKind.Claude },
        // Vaga ocupada ou reservada não é cota.
        { $"na fila: {Vaga}: as 2 vaga(s) da conta Codex estão ocupadas", null, MotivoDaOciosidade.Vaga, AgentKind.Codex },
        { $"na fila: {Vaga}: 1 vaga(s) da conta Claude reservada(s) para pedidos de pessoas", null, MotivoDaOciosidade.Vaga, AgentKind.Claude },
        { "na fila: @app já usa 3 sessão(ões) de agente, e o limite do projeto é 3", null, MotivoDaOciosidade.Vaga, null },
        { "na fila: capacidade de worktrees", null, MotivoDaOciosidade.Vaga, null },
        { "na fila: Limite global de execuções de escrita atingido (4).", null, MotivoDaOciosidade.Vaga, null },
        { "na fila: Sem espaço em disco para worktrees: 1,2 GiB livres, mínimo 5,0 GiB", null, MotivoDaOciosidade.Disco, null },
        { $"na fila: {Credencial} da conta Codex: renovação falhou", null, MotivoDaOciosidade.Credencial, AgentKind.Codex },
        { "na fila: processo do agente saiu com código 1", null, MotivoDaOciosidade.Outro, null },
        { "agentes trabalhando", null, MotivoDaOciosidade.Nenhum, null },
        { "autorização pausada", null, MotivoDaOciosidade.Nenhum, null },
        { "o resultado espera a sua decisão", null, MotivoDaOciosidade.Nenhum, null },
        { null, null, MotivoDaOciosidade.Nenhum, null }
    };

    [Theory]
    [MemberData(nameof(Andamentos))]
    public void EsperaVemDoTextoQueOProdutorGrava(string? andamento, string? erro, MotivoDaOciosidade motivo, AgentKind? provedor) =>
        Assert.Equal(new EsperaDaIssue(motivo, provedor), ClassificacaoDaEspera.DoAndamento(andamento, erro));

    [Fact]
    public void AndamentoDaDecisaoDaEsteiraEhClassificado()
    {
        var fatos = new FatosDaEsteira
        {
            Execucao = EstadoDaExecucao.EmExecucao, AguardandoClaim = false, Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.ToHashSet(),
            Acoes = new Dictionary<string, SituacaoDaAcao>
            {
                [CatalogoDeAcoes.ReivindicarIssue.Nome] = new(Guid.NewGuid(), EstadoDaAprovacaoDeAcao.Executada, null, 0)
            }
        };
        var credencial = DecisaoDaEsteira.Decidir(fatos with { AguardandoCredencial = true }).Motivo;
        Assert.Equal(new EsperaDaIssue(MotivoDaOciosidade.Credencial, AgentKind.Codex),
            ClassificacaoDaEspera.DoAndamento(credencial, $"{Credencial} da conta Codex: expira em 5 min"));
        var fila = DecisaoDaEsteira.Decidir(fatos with { EsperaNaFila = $"{Vaga}: as 3 vaga(s) da conta Claude estão ocupadas" }).Motivo;
        Assert.Equal(new EsperaDaIssue(MotivoDaOciosidade.Vaga, AgentKind.Claude), ClassificacaoDaEspera.DoAndamento(fila));
        Assert.Equal(EsperaDaIssue.Nenhuma, ClassificacaoDaEspera.DoAndamento(DecisaoDaEsteira.Decidir(fatos).Motivo));
    }

    [Fact]
    public void RecusaDeCapacidadeOuConfinamentoNaoEhCota()
    {
        var semCota = new LeituraDeCota(SituacaoDaCota.Saturada, 100, "5h", null, Dia, "janela de 5 h em 100%");
        var comCota = new LeituraDeCota(SituacaoDaCota.Disponivel, 10, "5h", null, Dia, "ok");
        AgenteDoPlanoDto Agente(string papel, AgentKind driver, LeituraDeCota? cota, string? recusa = null) =>
            new(papel, papel, driver, 1, new string('a', 64), papel == "dev", [], papel == "dev", null, recusa, cota);
        PlanoDaEsteiraDto Plano(AgenteDoPlanoDto dev, AgenteDoPlanoDto rev, params GateDaEsteira[] bloqueados) => new()
        {
            Pedido = new("@app", "eng", 7), ObtidoEm = Dia, Situacao = SituacaoDoPlanoDaEsteira.Bloqueado,
            Selecao = new SelecaoDeCandidatasDto { Alias = "@app", Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = Dia },
            Agentes = [dev, rev], Implementador = "dev", Revisor = "rev", HashDaIdentidade = new string('b', 64),
            Gates = Enum.GetValues<GateDaEsteira>().Select(g => new GateDaEsteiraDto(g,
                bloqueados.Contains(g) ? SituacaoDoGateDaEsteira.Bloqueado : SituacaoDoGateDaEsteira.Satisfeito, "x")).ToArray()
        };

        // O escritor sem cota: é cota, só do provedor dele.
        Confere(Plano(Agente("dev", AgentKind.Claude, semCota), Agente("rev", AgentKind.Codex, comCota), GateDaEsteira.AgenteEscritor),
            MotivoDaOciosidade.Cota, AgentKind.Claude);
        // O revisor sem cota barra a revisão independente: cota do provedor do revisor.
        Confere(Plano(Agente("dev", AgentKind.Claude, comCota), Agente("rev", AgentKind.Codex, semCota), GateDaEsteira.RevisorIndependente),
            MotivoDaOciosidade.Cota, AgentKind.Codex);
        // Recusa de capacidade ou de confinamento, mesmo com a cota baixa: o plano recusou, não é cota.
        Confere(Plano(Agente("dev", AgentKind.Claude, semCota, "sem capacidade de escrita"), Agente("rev", AgentKind.Codex, comCota),
            GateDaEsteira.AgenteEscritor), MotivoDaOciosidade.PlanoRecusado, AgentKind.Claude, AgentKind.Codex);
        Confere(Plano(Agente("dev", AgentKind.Claude, comCota, "revisão sem confinamento"), Agente("rev", AgentKind.Codex, comCota),
            GateDaEsteira.AgenteEscritor), MotivoDaOciosidade.PlanoRecusado, AgentKind.Claude, AgentKind.Codex);
        // Revisor sem independência, com cota: recusa do plano.
        Confere(Plano(Agente("dev", AgentKind.Claude, semCota), Agente("rev", AgentKind.Codex, comCota), GateDaEsteira.AgenteEscritor,
            GateDaEsteira.RevisorIndependente), MotivoDaOciosidade.PlanoRecusado, AgentKind.Claude, AgentKind.Codex);
        // Outro gate barrando junto: não é só cota.
        Confere(Plano(Agente("dev", AgentKind.Claude, semCota), Agente("rev", AgentKind.Codex, comCota), GateDaEsteira.AgenteEscritor,
            GateDaEsteira.AutorizacaoOperacional), MotivoDaOciosidade.PlanoRecusado, AgentKind.Claude, AgentKind.Codex);

        static void Confere(PlanoDaEsteiraDto plano, MotivoDaOciosidade motivo, params AgentKind[] provedores)
        {
            var causa = EsteiraAppService.CausaDoPlano(plano);
            Assert.Equal(motivo, causa.Motivo);
            Assert.Equal(provedores.Order(), causa.Provedores.Order());
        }
    }

    [Fact]
    public async Task SelecaoSoGravaAMudancaEARefazAGravacaoQueFalhou()
    {
        var ledger = new LedgerDeMarcos();
        var registro = new RegistroDaEsteira(ledger, ledger);
        var id = Guid.NewGuid();
        Assert.True(await registro.RegistrarSelecaoAsync("@app", id, MotivoDaOciosidade.SemIssueElegivel, false, [], H(1)));
        // Cada volta igual não grava nada.
        Assert.False(await registro.RegistrarSelecaoAsync("@app", id, MotivoDaOciosidade.SemIssueElegivel, false, [], H(1, 1)));
        // Mudou o provedor da cota: é outra mudança.
        Assert.True(await registro.RegistrarSelecaoAsync("@app", id, MotivoDaOciosidade.Cota, true, [AgentKind.Claude], H(2)));
        Assert.True(await registro.RegistrarSelecaoAsync("@app", id, MotivoDaOciosidade.Cota, true, [AgentKind.Codex], H(3)));
        Assert.False(await registro.RegistrarSelecaoAsync("@app", id, MotivoDaOciosidade.Cota, true, [AgentKind.Codex], H(3, 1)));

        // A mudança que não foi gravada não conta: a volta seguinte, com outro escopo, a grava.
        ledger.Falhas = 1;
        await Assert.ThrowsAsync<IOException>(() => registro.RegistrarSelecaoAsync("@app", id, MotivoDaOciosidade.Nenhum, false, [], H(4)));
        ledger.NovaVolta();
        Assert.Equal(MotivoDaOciosidade.Cota, (await ledger.UltimoAsync(TipoDeMarcoDaEsteira.MotivoDaSelecao, "@app", null))!.Motivo);
        Assert.True(await registro.RegistrarSelecaoAsync("@app", id, MotivoDaOciosidade.Nenhum, false, [], H(4, 1)));
        Assert.Equal([MotivoDaOciosidade.SemIssueElegivel, MotivoDaOciosidade.Cota, MotivoDaOciosidade.Cota, MotivoDaOciosidade.Nenhum],
            ledger.Gravados.Select(m => m.Motivo!.Value));
        // Nenhum nunca tem trabalho esperando: a Issue foi assumida.
        Assert.False(ledger.Gravados[^1].ComTrabalho);

        // O projeto que saiu da operação passa a sem autorização, uma vez.
        Assert.True(await registro.RegistrarSelecaoAsync("@lib", null, MotivoDaOciosidade.Vaga, false, [], H(5)));
        await registro.EncerrarSelecoesAsync(["@app"], H(6));
        await registro.EncerrarSelecoesAsync(["@app"], H(7));
        var lib = Assert.Single(ledger.Gravados, m => m is { Alias: "@lib", Motivo: MotivoDaOciosidade.SemAutorizacao });
        Assert.Equal(H(6), lib.Quando);
        Assert.DoesNotContain(ledger.Gravados, m => m is { Alias: "@app", Motivo: MotivoDaOciosidade.SemAutorizacao });
    }

    [Fact]
    public async Task CiVerdeContaUmaVezPorHeadEOQueFalhouVoltaNaProximaLeitura()
    {
        var ledger = new LedgerDeMarcos();
        var registro = new RegistroDaEsteira(ledger, ledger);
        var issue = Issue(Autorizacao("@app"), 7);
        var head = new string('A', 40);
        ledger.Falhas = 1;
        await Assert.ThrowsAsync<IOException>(() => registro.RegistrarCiVerdeAsync(issue, 12, head, H(1)));
        // Descartado no mesmo escopo: a gravação seguinte não leva o marco que falhou.
        Assert.Empty(ledger.Pendentes);
        Assert.True(await registro.RegistrarCiVerdeAsync(issue, 12, head, H(2)));
        Assert.False(await registro.RegistrarCiVerdeAsync(issue, 12, head.ToLowerInvariant(), H(3)));
        Assert.True(await registro.RegistrarCiVerdeAsync(issue, 12, new string('b', 64), H(4)));
        Assert.Equal([H(2), H(4)], ledger.Gravados.Select(m => m.Quando));
        Assert.Equal(new string('a', 40), ledger.Gravados[0].Head);
        Assert.Throws<ArgumentException>(() => MarcoDaEsteira.CiVerde(issue, 12, "main", H(5)));
    }

    [Fact]
    public async Task VidaDaEsteiraGravaInicioCapacidadeSinalEFim()
    {
        var ledger = new LedgerDeMarcos();
        var registro = new RegistroDaEsteira(ledger, ledger);
        var boot = Guid.NewGuid();
        await registro.IniciarAsync(boot, [new(AgentKind.Claude, 3), new(AgentKind.Codex, 1)], H(1));
        await registro.PresencaAsync(boot, H(1, 2));
        await registro.EncerrarAsync(boot, H(2));
        Assert.Equal([TipoDeMarcoDaEsteira.WorkerIniciado, TipoDeMarcoDaEsteira.Capacidade, TipoDeMarcoDaEsteira.Capacidade,
            TipoDeMarcoDaEsteira.WorkerAtivo, TipoDeMarcoDaEsteira.WorkerEncerrado], ledger.Gravados.Select(m => m.Tipo));
        Assert.All(ledger.Gravados, m => Assert.Equal(boot, m.Boot));
        var claude = ledger.Gravados[1];
        Assert.Equal((3, true, false), (claude.Valor, claude.AplicaSe(AgentKind.Claude), claude.AplicaSe(AgentKind.Codex)));
        Assert.Throws<ArgumentException>(() => MarcoDaEsteira.Inicio(Guid.Empty, H(1)));
        // Os motivos só do relatório nunca são gravados.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MarcoDaEsteira.Selecao("@app", null, MotivoDaOciosidade.OutroProvedor, true, null, H(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MarcoDaEsteira.Espera(Issue(Autorizacao("@app"), 1), MotivoDaOciosidade.SemMotivoRegistrado, null, H(1)));
    }

    [Fact]
    public void TodaMudancaDeEstadoDaIssueViraMarcoNaMesmaGravacao()
    {
        using var contexto = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(
            "Host=127.0.0.1;Port=1;Database=ficticio;Username=x;Password=y"));
        var issue = Issue(Autorizacao("@app"), 9);
        contexto.Add(issue);
        contexto.RegistrarTransicoesDaEsteira();
        var assumida = Assert.Single(Pendentes(contexto));
        Assert.Equal((null, EstadoDaIssueDaEsteira.EmAndamento, issue.Id, 9, "@app"),
            (assumida.De, assumida.Para, assumida.IdIssueDaEsteira, assumida.Issue, assumida.Alias));
        Gravar(contexto);

        // Só o andamento mudou: nenhum marco.
        issue.Anotar("agentes trabalhando", H(1));
        contexto.RegistrarTransicoesDaEsteira();
        Assert.Empty(Pendentes(contexto));
        Gravar(contexto);

        issue.AguardarPessoa("CI", H(2));
        contexto.RegistrarTransicoesDaEsteira();
        // A gravação que falhou é refeita, nunca duplicada.
        contexto.RegistrarTransicoesDaEsteira();
        var parada = Assert.Single(Pendentes(contexto));
        Assert.Equal((EstadoDaIssueDaEsteira.EmAndamento, EstadoDaIssueDaEsteira.AguardandoPessoa, H(2)), (parada.De, parada.Para, parada.Quando));
        Gravar(contexto);

        // Toda retomada grava quem a fez: o dono, a troca de autorização ou a própria esteira.
        foreach (var origem in new[] { OrigemDaTransicao.Pessoa, OrigemDaTransicao.TrocaDeAutorizacao, OrigemDaTransicao.Esteira })
        {
            issue.Retomar(H(3), origem);
            contexto.RegistrarTransicoesDaEsteira();
            var retomada = Assert.Single(Pendentes(contexto));
            Assert.Equal((EstadoDaIssueDaEsteira.AguardandoPessoa, EstadoDaIssueDaEsteira.EmAndamento, origem),
                (retomada.De, retomada.Para, retomada.Origem));
            Gravar(contexto);
            issue.AguardarPessoa("CI", H(4));
            contexto.RegistrarTransicoesDaEsteira();
            Gravar(contexto);
        }

        static MarcoDaEsteira[] Pendentes(DbContext contexto) =>
            contexto.ChangeTracker.Entries<MarcoDaEsteira>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToArray();

        // O que o SaveChanges faria ao gravar, sem banco.
        static void Gravar(DbContext contexto) => contexto.ChangeTracker.AcceptAllChanges();
    }

    [Fact]
    public async Task EsperaDaIssueEhGravadaSoQuandoMudaEDepoisDeGravada()
    {
        var agora = H(12);
        var autorizacao = Autorizacao("@app");
        var execucao = new Execucao(1, TipoDeExecucao.Avulsa, AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, "{}", null,
            agora.AddHours(-1));
        execucao.Iniciar(agora.AddHours(-1));
        var issue = new IssueDaEsteira(autorizacao, execucao, 7, agora.AddHours(-1));
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.ProcessoAvulso, true, PoliticaDeRetomada.ComConfirmacao, agora.AddHours(-1));
        var trabalho = TrabalhoDaFila.AvancarExecucao(execucao, etapa, "esteira:7", agora.AddHours(-1));
        void Erro(string? texto) => typeof(TrabalhoDaFila).GetProperty(nameof(TrabalhoDaFila.UltimoErro))!.SetValue(trabalho, texto);
        var ledger = new LedgerDeMarcos();
        var servico = Servico(autorizacao, execucao, issue, trabalho, ledger, () => agora);

        async Task<MarcoDaEsteira[]> Volta(string? erro)
        {
            Erro(erro);
            agora = agora.AddMinutes(1);
            ledger.NovaVolta();
            await servico.AvancarAsync(issue.Id);
            return ledger.Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.EsperaDaIssue).ToArray();
        }

        var esperas = await Volta($"{Credencial} da conta Claude: a credencial vence em 10 min");
        Assert.Equal(Credencial, issue.Motivo);
        Assert.Equal((MotivoDaOciosidade.Credencial, true, false), (esperas[^1].Motivo, esperas[^1].AplicaSe(AgentKind.Claude),
            esperas[^1].AplicaSe(AgentKind.Codex)));
        Assert.Single(await Volta($"{Credencial} da conta Claude: a credencial vence em 9 min"));
        esperas = await Volta($"{Vaga}: as 2 vaga(s) da conta Codex estão ocupadas");
        Assert.Equal((2, MotivoDaOciosidade.Vaga, true), (esperas.Length, esperas[^1].Motivo, esperas[^1].AplicaSe(AgentKind.Codex)));

        // A gravação falhou: a espera nova não existe para o relatório, e a volta seguinte a grava mesmo sem mudança no andamento.
        ledger.Falhas = 1;
        Erro("Sem espaço em disco para worktrees: 1,2 GiB livres, mínimo 5,0 GiB");
        await Assert.ThrowsAsync<IOException>(() => servico.AvancarAsync(issue.Id));
        Assert.Equal(MotivoDaOciosidade.Vaga, ledger.Gravados[^1].Motivo);
        esperas = await Volta("Sem espaço em disco para worktrees: 1,2 GiB livres, mínimo 5,0 GiB");
        Assert.Equal((3, MotivoDaOciosidade.Disco), (esperas.Length, esperas[^1].Motivo));

        // Os agentes voltaram a trabalhar: Nenhum, uma vez.
        esperas = await Volta(null);
        Assert.Equal((4, MotivoDaOciosidade.Nenhum, "agentes trabalhando"), (esperas.Length, esperas[^1].Motivo, issue.Motivo));
        Assert.Equal(4, (await Volta(null)).Length);
        Assert.All(esperas, m => Assert.Equal((issue.Id, 7, "@app"), (m.IdIssueDaEsteira!.Value, m.Issue!.Value, m.Alias!)));
    }

    [Fact]
    public async Task AEsteiraDoWorkerGravaAVidaESoAMudancaDaSelecao()
    {
        var operacao = Autorizacao("@app");
        var escolha = new EscolhaDaEsteiraDto("nenhuma Issue elegível") { Causas = [CausaDaSelecao.Sem(MotivoDaOciosidade.SemIssueElegivel)] };
        var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([operacao]));
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>([]));
        var servico = Falso<IEsteiraAppService>.Criar((metodo, _) =>
            metodo.Name == nameof(IEsteiraAppService.EscolherAsync) ? Task.FromResult(escolha) : Task.CompletedTask);
        var ledger = new LedgerDeMarcos();
        await using var provedor = new ServiceCollection().AddSingleton(autorizacoes.Servico).AddSingleton(issues.Servico)
            .AddSingleton(servico.Servico).AddSingleton<IRegistroDaEsteira>(new RegistroDaEsteira(ledger, ledger)).BuildServiceProvider();
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(H(10));
        using var esteira = new Dante.Worker.Execucoes.EsteiraContinua(provedor.GetRequiredService<IServiceScopeFactory>(), null!, null!,
            null!, new Dante.Worker.Execucoes.OpcoesDaEsteira(true, 1, 1), NullLogger<Dante.Worker.Execucoes.EsteiraContinua>.Instance, relogio);

        async Task Volta()
        {
            await esteira.VoltaAsync(CancellationToken.None);
            relogio.Avancar(TimeSpan.FromSeconds(61));
        }

        await Volta();
        await Volta();
        await Volta();
        // A cota do Claude segura a Issue elegível; a primeira gravação falha e não conta.
        escolha = new EscolhaDaEsteiraDto("cota") { Causas = [new(MotivoDaOciosidade.Cota, true, [AgentKind.Claude])] };
        ledger.Falhas = 1;
        await Volta();
        ledger.NovaVolta();
        Assert.Equal(MotivoDaOciosidade.SemIssueElegivel, ledger.Gravados.Last(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao).Motivo);
        await Volta();
        await esteira.StopAsync(CancellationToken.None);

        Assert.Equal([TipoDeMarcoDaEsteira.WorkerIniciado, TipoDeMarcoDaEsteira.MotivoDaSelecao, TipoDeMarcoDaEsteira.WorkerAtivo,
            TipoDeMarcoDaEsteira.WorkerAtivo, TipoDeMarcoDaEsteira.MotivoDaSelecao, TipoDeMarcoDaEsteira.WorkerEncerrado],
            ledger.Gravados.Select(m => m.Tipo));
        Assert.Single(ledger.Gravados.Select(m => m.Boot).OfType<Guid>().Distinct());
        var cota = ledger.Gravados[4];
        Assert.Equal((MotivoDaOciosidade.Cota, true, true, false, operacao.Id),
            (cota.Motivo!.Value, cota.ComTrabalho!.Value, cota.AplicaSe(AgentKind.Claude), cota.AplicaSe(AgentKind.Codex), cota.IdAutorizacao!.Value));
    }

    // #478, revisão: as causas da seleção sem candidata são fechadas e distintas; a troca entre elas é gravada.
    [Fact]
    public async Task SelecaoSemCandidataGravaACausaFechadaEATrocaEntreElas()
    {
        var autorizacao = Autorizacao("@app");
        SelecaoDeCandidatasDto Lida(params ExclusaoDaCandidataDto[] excluidas) => new()
        {
            Alias = "@app", Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = Dia, Excluidas = excluidas
        };
        MotivoDaOciosidade Causa(SelecaoDeCandidatasDto lida, params IssueDaEsteira[] assumidas) =>
            ExplicacaoDaSelecao.Causa(autorizacao, assumidas, assumidas.Select(i => i.Issue).ToHashSet(), lida);

        Assert.Equal(MotivoDaOciosidade.SemIssueElegivel, Causa(Lida()));
        var dependencia = Lida(new ExclusaoDaCandidataDto(7, MotivoDaExclusaoDaCandidata.DependenciaNaoConcluida, 3));
        Assert.Equal(MotivoDaOciosidade.DependenciaPendente, Causa(dependencia));
        Assert.Equal(MotivoDaOciosidade.MarcacoesImpeditivas, Causa(Lida(new ExclusaoDaCandidataDto(8, MotivoDaExclusaoDaCandidata.LabelBloqueante))));
        var humana = Lida(new ExclusaoDaCandidataDto(9, MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano));
        Assert.Equal(MotivoDaOciosidade.SemAutorizacaoHumana, Causa(humana));
        Assert.Equal(MotivoDaOciosidade.SemAutorizacaoHumana, Causa(Lida(new ExclusaoDaCandidataDto(9, MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp))));
        Assert.Equal(MotivoDaOciosidade.NaoAvaliadas, Causa(Lida(new ExclusaoDaCandidataDto(9, MotivoDaExclusaoDaCandidata.NaoAvaliada))));
        Assert.Equal(MotivoDaOciosidade.DependenciaInvalida, Causa(Lida(new ExclusaoDaCandidataDto(9, MotivoDaExclusaoDaCandidata.AutoDependencia))));
        // O que pede ação do dono vem antes do que só espera outra Issue.
        Assert.Equal(MotivoDaOciosidade.SemAutorizacaoHumana, Causa(Lida(new ExclusaoDaCandidataDto(7, MotivoDaExclusaoDaCandidata.DependenciaNaoConcluida, 3),
            new ExclusaoDaCandidataDto(9, MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano))));
        var parada = Issue(autorizacao, 4);
        parada.AguardarPessoa("pendência", Dia);
        Assert.Equal(MotivoDaOciosidade.IssuesParadas, Causa(dependencia, parada));
        // A explicação em texto continua a mesma, sem texto de Issue.
        Assert.Equal("nenhuma Issue elegível; esperam outra Issue: #7 (#3)",
            ExplicacaoDaSelecao.SemCandidata(autorizacao, [], new HashSet<int>(), dependencia));

        // A troca entre causas sem candidata é uma mudança: vai ao ledger.
        var ledger = new LedgerDeMarcos();
        var registro = new RegistroDaEsteira(ledger, ledger);
        Assert.True(await registro.RegistrarSelecaoAsync("@app", autorizacao.Id, MotivoDaOciosidade.DependenciaPendente, false, [], H(1)));
        Assert.False(await registro.RegistrarSelecaoAsync("@app", autorizacao.Id, MotivoDaOciosidade.DependenciaPendente, false, [], H(2)));
        Assert.True(await registro.RegistrarSelecaoAsync("@app", autorizacao.Id, MotivoDaOciosidade.SemAutorizacaoHumana, false, [], H(3)));
        Assert.Equal([MotivoDaOciosidade.DependenciaPendente, MotivoDaOciosidade.SemAutorizacaoHumana],
            ledger.Gravados.Select(m => m.Motivo!.Value));
    }

    // #478, revisão: cada provedor fica com a recusa dos grupos que ele poderia atender; o que nenhum grupo usa não entra.
    [Fact]
    public async Task RecusasDeGruposPreservamACausaPorProvedor()
    {
        CausaDaSelecao Cota(AgentKind p) => new(MotivoDaOciosidade.Cota, true, [p]);
        // Um grupo sem cota do Claude e outro sem cota do Codex: cota dos dois.
        var duas = EsteiraAppService.Juntar([Cota(AgentKind.Claude), Cota(AgentKind.Codex)], MotivoDaOciosidade.SemIssueElegivel);
        var cota = Assert.Single(duas);
        Assert.Equal((MotivoDaOciosidade.Cota, true), (cota.Motivo, cota.ComTrabalho));
        Assert.Equal(new[] { AgentKind.Claude, AgentKind.Codex }.Order(), cota.Provedores.Order());
        // Cota do Claude num grupo e o plano do Codex recusado em outro: uma causa para cada.
        var mistas = EsteiraAppService.Juntar([new(MotivoDaOciosidade.PlanoRecusado, true, [AgentKind.Codex]), Cota(AgentKind.Claude)],
            MotivoDaOciosidade.SemIssueElegivel);
        Assert.Equal([(MotivoDaOciosidade.Cota, AgentKind.Claude), (MotivoDaOciosidade.PlanoRecusado, AgentKind.Codex)],
            mistas.Select(c => (c.Motivo, Assert.Single(c.Provedores))));
        // O mesmo provedor com cota num grupo e plano recusado em outro: fica a cota.
        Assert.Equal(MotivoDaOciosidade.Cota, Assert.Single(EsteiraAppService.Juntar(
            [new(MotivoDaOciosidade.PlanoRecusado, true, [AgentKind.Claude]), Cota(AgentKind.Claude)], MotivoDaOciosidade.SemIssueElegivel)).Motivo);
        // Só candidatas recusadas, ou grupo que não se resolve: nenhuma vaga é apta, sem trabalho.
        Assert.Equal(CausaDaSelecao.Sem(MotivoDaOciosidade.CandidataRecusada).Motivo, Assert.Single(EsteiraAppService.Juntar(
            [CausaDaSelecao.Sem(MotivoDaOciosidade.CandidataRecusada)], MotivoDaOciosidade.SemIssueElegivel)).Motivo);
        Assert.False(CausaDaSelecao.DoGrupo(MotivoDaOciosidade.GrupoIndisponivel, new Dante.Application.Grupos.ResolucaoDeGrupoDto()).ComTrabalho);
        Assert.Equal(MotivoDaOciosidade.SemIssueElegivel, Assert.Single(EsteiraAppService.Juntar([], MotivoDaOciosidade.SemIssueElegivel)).Motivo);

        // O grupo de um provedor só (com outra versão, ou que não virou execução): com trabalho só para ele, nunca para todos.
        var soCodex = new Dante.Application.Grupos.ResolucaoDeGrupoDto
        {
            Nome = "eng",
            Participantes = [new("dev", "codex-dev", true, null, new Dante.Application.Agentes.VersaoDoAgenteDto
            {
                Configuracao = new ConfiguracaoDoAgente(AgentKind.Codex, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false)
            })]
        };
        var grupo = CausaDaSelecao.DoGrupo(MotivoDaOciosidade.GrupoIndisponivel, soCodex);
        Assert.Equal((true, AgentKind.Codex), (grupo.ComTrabalho, Assert.Single(grupo.Provedores)));

        // As duas causas vão juntas ao ledger, e o relatório dá a cada vaga a sua: nenhuma é ociosa por outro provedor.
        var ledger = new LedgerDeMarcos();
        var registro = new RegistroDaEsteira(ledger, ledger);
        Assert.True(await registro.RegistrarSelecaoAsync("@app", null, mistas, H(10)));
        Assert.False(await registro.RegistrarSelecaoAsync("@app", null, mistas.Reverse().ToArray(), H(10, 1)));
        Assert.Equal(2, ledger.Gravados.Count);
        var boot = Guid.NewGuid();
        var r = RelatorioDaEsteira.Calcular(new FatosDoRelatorio
        {
            InicioDaMedicao = H(10),
            Marcos = [.. Vida(boot, H(10), H(11), true, (AgentKind.Claude, 1), (AgentKind.Codex, 1)), .. ledger.Gravados]
        }, H(10), H(11));
        Assert.Equal(1d, r.Vagas.Single(v => v.Provedor == AgentKind.Claude).ComTrabalho.Single(h => h.Motivo == MotivoDaOciosidade.Cota).Horas, 6);
        Assert.Equal(1d, r.Vagas.Single(v => v.Provedor == AgentKind.Codex).ComTrabalho.Single(h => h.Motivo == MotivoDaOciosidade.PlanoRecusado).Horas, 6);
        Assert.Equal(2d, r.OciosoComTrabalho, 6);
    }

    // #478, revisão: o passo que anda encerra a espera, e a espera de antes de a Issue sair do andamento não vale depois da volta.
    [Fact]
    public async Task EsperaAcabaNoAvancoDiretoEPrecisaDeEvidenciaNovaNaRetomada()
    {
        var agora = H(12);
        var autorizacao = Autorizacao("@app");
        var execucao = new Execucao(1, TipoDeExecucao.Avulsa, AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, "{}", null,
            agora.AddHours(-1));
        execucao.Iniciar(agora.AddHours(-1));
        var issue = new IssueDaEsteira(autorizacao, execucao, 7, agora.AddHours(-1));
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.ProcessoAvulso, true, PoliticaDeRetomada.ComConfirmacao, agora.AddHours(-1));
        var trabalho = TrabalhoDaFila.AvancarExecucao(execucao, etapa, "esteira:7", agora.AddHours(-1));
        typeof(TrabalhoDaFila).GetProperty(nameof(TrabalhoDaFila.UltimoErro))!.SetValue(trabalho,
            "Sem espaço em disco para worktrees: 1,2 GiB livres, mínimo 5,0 GiB");
        var ledger = new LedgerDeMarcos();
        var servico = Servico(autorizacao, execucao, issue, trabalho, ledger, () => agora);
        MarcoDaEsteira[] Esperas() => ledger.Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.EsperaDaIssue).ToArray();

        await servico.AvancarAsync(issue.Id);
        Assert.Equal(MotivoDaOciosidade.Disco, Esperas()[^1].Motivo);

        // A Issue saiu do andamento e voltou a ele (o banco grava a transição): a mesma espera é gravada de novo, e não herdada.
        agora = agora.AddMinutes(5);
        ledger.Gravados.Add(MarcoDaEsteira.Transicao(issue, EstadoDaIssueDaEsteira.Encerrada, EstadoDaIssueDaEsteira.EmAndamento,
            OrigemDaTransicao.Esteira, agora));
        agora = agora.AddMinutes(1);
        ledger.NovaVolta();
        await servico.AvancarAsync(issue.Id);
        Assert.Equal([MotivoDaOciosidade.Disco, MotivoDaOciosidade.Disco], Esperas().Select(m => m.Motivo!.Value));
        Assert.Equal(agora, Esperas()[^1].Quando);

        // A execução falhou sem recuperação: a esteira encerra a Issue direto, sem passar por Aguardar; a espera acaba antes.
        agora = agora.AddMinutes(1);
        execucao.Falhar("falhou", agora);
        ledger.NovaVolta();
        var avanco = await servico.AvancarAsync(issue.Id);
        Assert.NotEqual(TipoDePassoDaEsteira.Aguardar, avanco.Passo);
        Assert.Equal((MotivoDaOciosidade.Nenhum, agora), (Esperas()[^1].Motivo!.Value, Esperas()[^1].Quando));
        Assert.NotEqual(EstadoDaIssueDaEsteira.EmAndamento, issue.Estado);
    }

    // #478, revisão: a gravação da seleção que falhou é refeita na volta seguinte, mesmo quando a próxima seleção só vem depois (ritmo
    // menor que o intervalo da seleção, ou espera longa do provedor), sem consultar a seleção de novo.
    [Fact]
    public async Task SelecaoQueNaoFoiGravadaEhRefeitaNaVoltaSeguinteSemNovaConsulta()
    {
        var operacao = Autorizacao("@app");
        var escolhas = 0;
        var escolha = new EscolhaDaEsteiraDto("nenhuma Issue elegível") { Causas = [CausaDaSelecao.Sem(MotivoDaOciosidade.SemIssueElegivel)] };
        var (ledger, esteira, relogio, provedor) = Esteira([operacao], () => { escolhas++; return escolha; }, ritmo: 1, selecao: 120);
        await using var _ = provedor;
        using var __ = esteira;
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Equal(1, escolhas);

        // Na próxima seleção, a cota do Claude, só por um instante, e o provedor só aceita consulta de novo daqui a uma hora.
        relogio.Avancar(TimeSpan.FromSeconds(121));
        escolha = new EscolhaDaEsteiraDto("cota") { Causas = [new(MotivoDaOciosidade.Cota, true, [AgentKind.Claude])], RepetirApos = TimeSpan.FromHours(1) };
        ledger.FalhasDaSelecao = 1;
        var vista = relogio.GetUtcNow();
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Equal(2, escolhas);
        Assert.Equal(MotivoDaOciosidade.SemIssueElegivel, ledger.Gravados.Last(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao).Motivo);

        // A volta seguinte, um segundo depois, grava a cota no instante em que foi vista, sem nova seleção.
        escolha = new EscolhaDaEsteiraDto("nenhuma Issue elegível") { Causas = [CausaDaSelecao.Sem(MotivoDaOciosidade.SemIssueElegivel)] };
        relogio.Avancar(TimeSpan.FromSeconds(1));
        ledger.NovaVolta();
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Equal(2, escolhas);
        var cota = ledger.Gravados.Last(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao);
        Assert.Equal((MotivoDaOciosidade.Cota, vista), (cota.Motivo!.Value, cota.Quando));
        // Gravada, não é gravada de novo.
        relogio.Avancar(TimeSpan.FromSeconds(1));
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Single(ledger.Gravados, m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao && m.Motivo == MotivoDaOciosidade.Cota);
        Assert.Equal(2, escolhas);
    }

    // #478, revisão: a autorização temporária vencida continua Ativa no banco, mas o projeto sai da operação; com uma substituta válida
    // do mesmo projeto, ele continua nela.
    [Fact]
    public async Task AutorizacaoVencidaDuranteAMedicaoTiraOProjetoDaOperacao()
    {
        var temporaria = new AutorizacaoPrevia("@app", AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, new string('a', 64),
            [AutorizacaoPreviaDominioTests.Grupo], AutorizacaoPrevia.AcoesAutorizaveis, [7], 1, 1, H(9), H(10, 30));
        temporaria.Confirmar(AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, temporaria.Hash, H(9));
        DateTimeOffset agora = H(10);
        EscolhaDaEsteiraDto Escolher() => temporaria.Vigente(agora)
            ? new("cota") { Causas = [new(MotivoDaOciosidade.Cota, true, [AgentKind.Claude])] }
            : new("autorização fora de vigor") { ForaDeVigor = true, Causas = [CausaDaSelecao.Sem(MotivoDaOciosidade.SemAutorizacao)] };

        var (ledger, esteira, relogio, provedor) = Esteira([temporaria], Escolher, ritmo: 1, selecao: 1, inicio: agora);
        await using (provedor)
        using (esteira)
        {
            await esteira.VoltaAsync(CancellationToken.None);
            Assert.Equal(MotivoDaOciosidade.Cota, ledger.Gravados.Last(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao).Motivo);
            relogio.Avancar(TimeSpan.FromHours(1));
            agora = relogio.GetUtcNow();
            Assert.Equal(EstadoDaAutorizacaoPrevia.Ativa, temporaria.Estado);
            await esteira.VoltaAsync(CancellationToken.None);
            var ultima = ledger.Gravados.Last(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao);
            Assert.Equal((MotivoDaOciosidade.SemAutorizacao, agora), (ultima.Motivo!.Value, ultima.Quando));
        }

        // Com a substituta permanente em vigor, o projeto continua na operação: o motivo é o dela.
        var substituta = Autorizacao("@app");
        agora = H(10);
        var (outro, esteira2, relogio2, provedor2) = Esteira([temporaria, substituta], Escolher, ritmo: 1, selecao: 1, inicio: agora,
            escolherPor: id => id == substituta.Id ? new("nenhuma Issue elegível") { Causas = [CausaDaSelecao.Sem(MotivoDaOciosidade.DependenciaPendente)] } : null);
        await using (provedor2)
        using (esteira2)
        {
            await esteira2.VoltaAsync(CancellationToken.None);
            relogio2.Avancar(TimeSpan.FromHours(1));
            agora = relogio2.GetUtcNow();
            await esteira2.VoltaAsync(CancellationToken.None);
            Assert.DoesNotContain(outro.Gravados, m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao && m.Motivo == MotivoDaOciosidade.SemAutorizacao);
            Assert.Equal(MotivoDaOciosidade.DependenciaPendente, outro.Gravados.Last(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao).Motivo);
        }
    }

    // #478, revisão 2: a seleção que não foi gravada não é substituída pela vista depois, nem quando já é hora de selecionar de novo
    // (ritmo e seleção iguais): as duas vão ao ledger, em ordem e cada uma no seu instante.
    [Fact]
    public async Task SelecaoTransitoriaQueFalhouNaoEhSobrescritaPelaSeguinte()
    {
        var operacao = Autorizacao("@app");
        var escolhas = 0;
        var escolha = new EscolhaDaEsteiraDto("nenhuma Issue elegível") { Causas = [CausaDaSelecao.Sem(MotivoDaOciosidade.SemIssueElegivel)] };
        var (ledger, esteira, relogio, provedor) = Esteira([operacao], () => { escolhas++; return escolha; }, ritmo: 1, selecao: 1);
        await using var _ = provedor;
        using var __ = esteira;
        MarcoDaEsteira[] Selecoes() => ledger.Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao).ToArray();
        var inicio = relogio.GetUtcNow();
        await esteira.VoltaAsync(CancellationToken.None);

        // A cota aparece por uma volta só, e a gravação dela falha.
        relogio.Avancar(TimeSpan.FromSeconds(1));
        var cota = relogio.GetUtcNow();
        escolha = new EscolhaDaEsteiraDto("cota") { Causas = [new(MotivoDaOciosidade.Cota, true, [AgentKind.Claude])] };
        ledger.FalhasDaSelecao = 1;
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Single(Selecoes());

        // Na volta seguinte já é hora de selecionar, e a seleção volta a não ter Issue elegível; o banco ainda recusa as duas gravações.
        relogio.Avancar(TimeSpan.FromSeconds(1));
        var semIssue = relogio.GetUtcNow();
        escolha = new EscolhaDaEsteiraDto("nenhuma Issue elegível") { Causas = [CausaDaSelecao.Sem(MotivoDaOciosidade.SemIssueElegivel)] };
        ledger.FalhasDaSelecao = 2;
        ledger.NovaVolta();
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Single(Selecoes());

        // Com o banco de volta, as duas mudanças entram, cada uma no instante em que foi vista; a mesma seleção depois não grava nada.
        relogio.Avancar(TimeSpan.FromSeconds(1));
        ledger.NovaVolta();
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Equal(4, escolhas);
        Assert.Equal([(MotivoDaOciosidade.SemIssueElegivel, inicio), (MotivoDaOciosidade.Cota, cota), (MotivoDaOciosidade.SemIssueElegivel, semIssue)],
            Selecoes().Select(m => (m.Motivo!.Value, m.Quando)));

        // O relatório vê a cota no intervalo dela.
        var r = RelatorioDaEsteira.Calcular(new FatosDoRelatorio
        {
            InicioDaMedicao = inicio,
            Marcos = [.. Vida(Guid.NewGuid(), inicio, inicio.AddSeconds(3), true, (AgentKind.Claude, 1)), .. Selecoes()]
        }, inicio, inicio.AddSeconds(3));
        Assert.Equal(1d / 3600, r.Vagas.Single(v => v.Provedor == AgentKind.Claude).ComTrabalho.Single(h => h.Motivo == MotivoDaOciosidade.Cota).Horas, 9);
    }

    // #478, revisão 5: o tempo esgotado do banco chega como TaskCanceledException sem que o host peça o fim. Na seleção pendente gravada no
    // início da volta e no sinal de vida, é falha de gravação como outra: a volta e o pulso seguem, e a próxima tentativa grava.
    [Fact]
    public async Task CancelamentoIndependenteNaGravacaoNaoParaAVoltaNemOPulso()
    {
        var operacao = Autorizacao("@app");
        var escolha = new EscolhaDaEsteiraDto("nenhuma Issue elegível") { Causas = [CausaDaSelecao.Sem(MotivoDaOciosidade.SemIssueElegivel)] };
        var (ledger, esteira, relogio, provedor) = Esteira([operacao], () => escolha, ritmo: 1, selecao: 1);
        await using var _ = provedor;
        using var __ = esteira;
        using var host = new CancellationTokenSource();
        ledger.Falha = () => new TaskCanceledException("tempo esgotado do comando");
        MarcoDaEsteira[] Selecoes() => ledger.Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao).ToArray();
        await esteira.VoltaAsync(host.Token);
        Assert.Single(Selecoes());

        // A cota é vista e não grava; na volta seguinte, a repetição pendente (no início da volta) falha de novo do mesmo jeito. A volta
        // não sai: segue até a seleção, que grava a pendente com o instante em que foi vista.
        relogio.Avancar(TimeSpan.FromSeconds(1));
        var cota = relogio.GetUtcNow();
        escolha = new EscolhaDaEsteiraDto("cota") { Causas = [new(MotivoDaOciosidade.Cota, true, [AgentKind.Claude])] };
        ledger.FalhasDaSelecao = 1;
        await esteira.VoltaAsync(host.Token);
        Assert.Single(Selecoes());
        relogio.Avancar(TimeSpan.FromSeconds(1));
        ledger.NovaVolta();
        ledger.FalhasDaSelecao = 1;
        await esteira.VoltaAsync(host.Token);
        Assert.Equal(0, ledger.FalhasDaSelecao);
        relogio.Avancar(TimeSpan.FromSeconds(1));
        ledger.NovaVolta();
        await esteira.VoltaAsync(host.Token);
        Assert.Equal([MotivoDaOciosidade.SemIssueElegivel, MotivoDaOciosidade.Cota], Selecoes().Select(m => m.Motivo!.Value));
        Assert.Equal(cota, Selecoes()[1].Quando);

        // O sinal de vida que esgota o tempo não encerra a presença: o pulso seguinte grava.
        relogio.Avancar(RelatorioDaEsteira.IntervaloDaPresenca);
        var sinais = ledger.Gravados.Count(m => m.Tipo == TipoDeMarcoDaEsteira.WorkerAtivo);
        ledger.NovaVolta();
        ledger.Falhas = 1;
        await esteira.PulsarAsync(host.Token);
        Assert.Equal(sinais, ledger.Gravados.Count(m => m.Tipo == TipoDeMarcoDaEsteira.WorkerAtivo));
        ledger.NovaVolta();
        await esteira.PulsarAsync(host.Token);
        Assert.Equal(sinais + 1, ledger.Gravados.Count(m => m.Tipo == TipoDeMarcoDaEsteira.WorkerAtivo));

        // O cancelamento pedido pelo host continua parando.
        await host.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => esteira.VoltaAsync(host.Token));
    }

    // #478, revisão 5: no Worker rodando, um TaskCanceledException que escapa da volta (a leitura das Issues em andamento esgota o tempo)
    // não encerra o laço: a volta seguinte acontece. E, parado o host, o sinal de vida para junto.
    [Fact]
    public async Task OLacoDoWorkerSegueDepoisDeUmCancelamentoIndependente()
    {
        var leituras = 0;
        var segunda = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([]));
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((_, _) =>
        {
            if (Interlocked.Increment(ref leituras) == 1)
                return Task.FromException<IReadOnlyList<IssueDaEsteira>>(new TaskCanceledException("tempo esgotado"));
            segunda.TrySetResult();
            return Task.FromResult<IReadOnlyList<IssueDaEsteira>>([]);
        });
        var ledger = new LedgerDeMarcos();
        await using var provedor = new ServiceCollection().AddSingleton(autorizacoes.Servico).AddSingleton(issues.Servico)
            .AddSingleton<IRegistroDaEsteira>(new RegistroDaEsteira(ledger, ledger)).BuildServiceProvider();
        using var esteira = new Dante.Worker.Execucoes.EsteiraContinua(provedor.GetRequiredService<IServiceScopeFactory>(), null!, null!,
            null!, new Dante.Worker.Execucoes.OpcoesDaEsteira(true, 1, 1), NullLogger<Dante.Worker.Execucoes.EsteiraContinua>.Instance);
        await esteira.StartAsync(CancellationToken.None);
        await segunda.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(esteira.ExecuteTask!.IsCompleted);
        await esteira.StopAsync(CancellationToken.None);
        Assert.True(esteira.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal(TipoDeMarcoDaEsteira.WorkerEncerrado, ledger.Gravados[^1].Tipo);
    }

    // #478, revisão 2: a falha ao gravar a espera não é falha do passo. A Issue avança no ritmo dela, e a espera vista (inclusive o fim
    // dela) é gravada na volta seguinte, com o instante em que foi vista.
    [Fact]
    public async Task EsperaQueNaoFoiGravadaPeloWorkerEhRefeitaComOInstanteVistoSemAtrasarOAvanco()
    {
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(H(12));
        var autorizacao = Autorizacao("@app");
        var inicio = relogio.GetUtcNow().AddHours(-1);
        var execucao = new Execucao(1, TipoDeExecucao.Avulsa, AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, "{}", null, inicio);
        execucao.Iniciar(inicio);
        var issue = new IssueDaEsteira(autorizacao, execucao, 7, inicio);
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, inicio, AgentKind.Claude);
        var trabalho = TrabalhoDaFila.AvancarExecucao(execucao, etapa, "esteira:7", inicio);
        void Erro(string? texto) => typeof(TrabalhoDaFila).GetProperty(nameof(TrabalhoDaFila.UltimoErro))!.SetValue(trabalho, texto);
        var ledger = new LedgerDeMarcos();
        var avancos = 0;
        var real = Servico(autorizacao, execucao, issue, trabalho, ledger, relogio.GetUtcNow, [etapa]);
        var servico = Falso<IEsteiraAppService>.Criar((m, a) =>
        {
            if (m.Name != nameof(IEsteiraAppService.AvancarAsync)) return Task.CompletedTask;
            avancos++;
            return real.AvancarAsync((Guid)a[0]!, a.Length == 3 && (bool)a[1]!, (CancellationToken)a[^1]!);
        });
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name switch
        {
            nameof(IIssueDaEsteiraRepository.ListarEmAndamentoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>(
                issue.Estado == EstadoDaIssueDaEsteira.EmAndamento ? [issue] : []),
            nameof(IIssueDaEsteiraRepository.ObterPorIdAsync) => Task.FromResult<IssueDaEsteira?>(issue),
            _ => throw new NotSupportedException(m.Name)
        });
        var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([]));
        await using var provedor = new ServiceCollection().AddSingleton(autorizacoes.Servico).AddSingleton(issues.Servico)
            .AddSingleton(servico.Servico).AddSingleton<IRegistroDaEsteira>(new RegistroDaEsteira(ledger, ledger)).BuildServiceProvider();
        using var esteira = new Dante.Worker.Execucoes.EsteiraContinua(provedor.GetRequiredService<IServiceScopeFactory>(), null!, null!,
            null!, new Dante.Worker.Execucoes.OpcoesDaEsteira(true, 10, 120), NullLogger<Dante.Worker.Execucoes.EsteiraContinua>.Instance, relogio);
        MarcoDaEsteira[] Esperas() => ledger.Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.EsperaDaIssue).ToArray();

        async Task<DateTimeOffset> Volta(string? erro, int falhas = 0)
        {
            relogio.Avancar(TimeSpan.FromSeconds(10));
            Erro(erro);
            ledger.FalhasDaEspera = falhas;
            ledger.NovaVolta();
            await esteira.VoltaAsync(CancellationToken.None);
            return relogio.GetUtcNow();
        }

        var vaga = await Volta($"{Vaga}: as 2 vaga(s) da conta Codex estão ocupadas");
        // A cota do Claude aparece por uma volta só, e a gravação dela falha: o passo não falha.
        var cota = await Volta("a conta Claude atingiu o limite do provider na revisão", falhas: 1);
        Assert.Single(Esperas());
        Assert.Equal(2, avancos);
        // Dez segundos depois a Issue avança de novo, sem o atraso de uma falha, e a cota entra antes do fim da espera.
        var fim = await Volta(null);
        Assert.Equal(3, avancos);
        Assert.Equal([(MotivoDaOciosidade.Vaga, vaga), (MotivoDaOciosidade.Cota, cota), (MotivoDaOciosidade.Nenhum, fim)],
            Esperas().Select(m => (m.Motivo!.Value, m.Quando)));
        Assert.True(Esperas()[1].AplicaSe(AgentKind.Claude) && !Esperas()[1].AplicaSe(AgentKind.Codex));

        // O fim da espera que falha ao gravar também é refeito no instante dele, mesmo com a Issue fora do andamento depois.
        var disco = await Volta("Sem espaço em disco para worktrees: 1,2 GiB livres, mínimo 5,0 GiB");
        var acabou = await Volta(null, falhas: 1);
        Assert.Equal(MotivoDaOciosidade.Disco, Esperas()[^1].Motivo);
        // A espera genérica é do provedor da etapa que espera.
        Assert.Equal((disco, true, false), (Esperas()[^1].Quando, Esperas()[^1].AplicaSe(AgentKind.Claude), Esperas()[^1].AplicaSe(AgentKind.Codex)));
        issue.EncerrarSemEntrega("devolvida", relogio.GetUtcNow());
        await Volta(null);
        Assert.Equal(5, avancos);
        Assert.Equal((MotivoDaOciosidade.Nenhum, acabou), (Esperas()[^1].Motivo!.Value, Esperas()[^1].Quando));
        Assert.Equal(5, Esperas().Length);
        await Volta(null);
        Assert.Equal(5, Esperas().Length);
    }

    // #478, revisão 3: a espera que falha ao gravar em duas voltas seguidas não perde o que foi visto depois dela. O fim visto enquanto a
    // cota ainda não está no banco entra na fila atrás dela, em vez de ser comparado com o banco sem ela e descartado como redundante:
    // gravadas as duas, a cota vale só do instante em que foi vista até o instante do fim, e o avanço não espera por isso.
    [Fact]
    public async Task EsperaQueFalhaDuasVezesSeguidasConservaOsInstantesDeInicioEFim()
    {
        foreach (var falhasNaVoltaDoFim in new[] { 1, 2 })
        {
            var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(H(12));
            var autorizacao = Autorizacao("@app");
            var inicio = relogio.GetUtcNow().AddHours(-1);
            var execucao = new Execucao(1, TipoDeExecucao.Avulsa, AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, "{}", null, inicio);
            execucao.Iniciar(inicio);
            var issue = new IssueDaEsteira(autorizacao, execucao, 7, inicio);
            var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, inicio, AgentKind.Claude);
            var trabalho = TrabalhoDaFila.AvancarExecucao(execucao, etapa, "esteira:7", inicio);
            var ledger = new LedgerDeMarcos();
            var avancos = 0;
            var real = Servico(autorizacao, execucao, issue, trabalho, ledger, relogio.GetUtcNow, [etapa]);
            var servico = Falso<IEsteiraAppService>.Criar((m, a) =>
            {
                if (m.Name != nameof(IEsteiraAppService.AvancarAsync)) return Task.CompletedTask;
                avancos++;
                return real.AvancarAsync((Guid)a[0]!, a.Length == 3 && (bool)a[1]!, (CancellationToken)a[^1]!);
            });
            var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name switch
            {
                nameof(IIssueDaEsteiraRepository.ListarEmAndamentoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>([issue]),
                nameof(IIssueDaEsteiraRepository.ObterPorIdAsync) => Task.FromResult<IssueDaEsteira?>(issue),
                _ => throw new NotSupportedException(m.Name)
            });
            var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([]));
            await using var provedor = new ServiceCollection().AddSingleton(autorizacoes.Servico).AddSingleton(issues.Servico)
                .AddSingleton(servico.Servico).AddSingleton<IRegistroDaEsteira>(new RegistroDaEsteira(ledger, ledger)).BuildServiceProvider();
            using var esteira = new Dante.Worker.Execucoes.EsteiraContinua(provedor.GetRequiredService<IServiceScopeFactory>(), null!, null!,
                null!, new Dante.Worker.Execucoes.OpcoesDaEsteira(true, 10, 120), NullLogger<Dante.Worker.Execucoes.EsteiraContinua>.Instance, relogio);
            MarcoDaEsteira[] Esperas() => ledger.Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.EsperaDaIssue).ToArray();

            async Task<DateTimeOffset> Volta(string? erro, int falhas = 0)
            {
                relogio.Avancar(TimeSpan.FromSeconds(10));
                typeof(TrabalhoDaFila).GetProperty(nameof(TrabalhoDaFila.UltimoErro))!.SetValue(trabalho, erro);
                ledger.FalhasDaEspera = falhas;
                ledger.NovaVolta();
                await esteira.VoltaAsync(CancellationToken.None);
                return relogio.GetUtcNow();
            }

            // A cota falha ao ser gravada na volta em que é vista e de novo na seguinte, em que a espera já acabou.
            var cota = await Volta("a conta Claude atingiu o limite do provider na revisão", falhas: 1);
            var fim = await Volta(null, falhas: falhasNaVoltaDoFim);
            Assert.Empty(Esperas());
            // A volta em que tudo é gravado vê de novo o fim: não duplica.
            await Volta(null);
            await Volta(null);
            Assert.Equal(4, avancos);
            Assert.Equal([(MotivoDaOciosidade.Cota, cota), (MotivoDaOciosidade.Nenhum, fim)], Esperas().Select(m => (m.Motivo!.Value, m.Quando)));

            // A cota infla o tempo com trabalho só pelos dez segundos em que valeu.
            var r = RelatorioDaEsteira.Calcular(new FatosDoRelatorio
            {
                InicioDaMedicao = H(12),
                Marcos = [.. Vida(Guid.NewGuid(), H(12), H(13), true, (AgentKind.Claude, 1)), .. Esperas()]
            }, H(12), H(13));
            Assert.Equal((fim - cota).TotalHours, r.OciosoComTrabalho, 6);
        }
    }

    // #478, revisão 4: a saída da operação é uma mudança da seleção como as outras. Pausada a autorização com Cota no banco, a gravação de
    // SemAutorizacao falha; retomada a autorização antes da repetição (e com a repetição falhando de novo na volta da retomada), a pausa
    // não desaparece: entra no instante em que foi vista, antes da Cota de depois, e a Cota só conta trabalho fora da pausa.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PausaQueFalhouAoGravarNaoSomeComARetomadaAntesDaRepeticao(int falhas)
    {
        var operacao = Autorizacao("@app");
        var ativas = new List<AutorizacaoPrevia> { operacao };
        var escolha = new EscolhaDaEsteiraDto("cota") { Causas = [new(MotivoDaOciosidade.Cota, true, [AgentKind.Claude])] };
        var (ledger, esteira, relogio, provedor) = Esteira(ativas, () => escolha, ritmo: 1, selecao: 1, inicio: H(10));
        await using var _ = provedor;
        using var __ = esteira;
        MarcoDaEsteira[] Selecoes() => ledger.Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao).ToArray();

        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Equal((MotivoDaOciosidade.Cota, H(10)), (Selecoes().Single().Motivo!.Value, Selecoes().Single().Quando));

        // Às 11h a autorização é pausada (sai das ativas) e a gravação da saída falha.
        relogio.Avancar(TimeSpan.FromHours(1));
        ativas.Clear();
        ledger.FalhasDaSelecao = 1;
        ledger.NovaVolta();
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Single(Selecoes());

        // Às 12h ela é retomada antes de qualquer repetição; com duas falhas, a volta da retomada também não grava nada.
        relogio.Avancar(TimeSpan.FromHours(1));
        ativas.Add(operacao);
        ledger.FalhasDaSelecao = falhas == 2 ? 100 : 0;
        ledger.NovaVolta();
        await esteira.VoltaAsync(CancellationToken.None);
        if (falhas == 2)
        {
            Assert.Single(Selecoes());
            ledger.FalhasDaSelecao = 0;
            relogio.Avancar(TimeSpan.FromSeconds(1));
            ledger.NovaVolta();
            await esteira.VoltaAsync(CancellationToken.None);
        }
        Assert.Equal([(MotivoDaOciosidade.Cota, H(10)), (MotivoDaOciosidade.SemAutorizacao, H(11)), (MotivoDaOciosidade.Cota, H(12))],
            Selecoes().Select(m => (m.Motivo!.Value, m.Quando)));
        // A saída gravada não é repetida, nem com o projeto de novo fora da operação e de volta.
        relogio.Avancar(TimeSpan.FromSeconds(1));
        ledger.NovaVolta();
        await esteira.VoltaAsync(CancellationToken.None);
        Assert.Equal(3, Selecoes().Length);

        // A Cota conta trabalho das 10h às 11h e das 12h às 13h: duas horas, não três.
        var r = RelatorioDaEsteira.Calcular(new FatosDoRelatorio
        {
            InicioDaMedicao = H(10),
            Marcos = [.. Vida(Guid.NewGuid(), H(10), H(13), true, (AgentKind.Claude, 1)), .. Selecoes()]
        }, H(10), H(13));
        Assert.Equal(2, r.Vagas.Single(v => v.Provedor == AgentKind.Claude).ComTrabalho.Single(h => h.Motivo == MotivoDaOciosidade.Cota).Horas, 6);
    }

    // #478, revisão 4: a mesma espera vista de novo depois de a Issue parar e ser retomada é outra mudança, mesmo com a primeira ainda por
    // gravar: a de antes não vale depois da retomada. As duas entram, cada uma no seu instante, e o fim da segunda também.
    [Fact]
    public async Task EsperaRepetidaDepoisDaRetomadaNaoEhDescartadaComoRepeticao()
    {
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(H(12));
        var autorizacao = Autorizacao("@app");
        var inicio = relogio.GetUtcNow().AddHours(-1);
        var execucao = new Execucao(1, TipoDeExecucao.Avulsa, AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, "{}", null, inicio);
        execucao.Iniciar(inicio);
        var issue = new IssueDaEsteira(autorizacao, execucao, 7, inicio);
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, inicio, AgentKind.Claude);
        var trabalho = TrabalhoDaFila.AvancarExecucao(execucao, etapa, "esteira:7", inicio);
        var ledger = new LedgerDeMarcos();
        var real = Servico(autorizacao, execucao, issue, trabalho, ledger, relogio.GetUtcNow, [etapa]);
        var servico = Falso<IEsteiraAppService>.Criar((m, a) => m.Name != nameof(IEsteiraAppService.AvancarAsync) ? Task.CompletedTask
            : real.AvancarAsync((Guid)a[0]!, a.Length == 3 && (bool)a[1]!, (CancellationToken)a[^1]!));
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name switch
        {
            nameof(IIssueDaEsteiraRepository.ListarEmAndamentoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>(
                issue.Estado == EstadoDaIssueDaEsteira.EmAndamento ? [issue] : []),
            nameof(IIssueDaEsteiraRepository.ObterPorIdAsync) => Task.FromResult<IssueDaEsteira?>(issue),
            _ => throw new NotSupportedException(m.Name)
        });
        var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([]));
        await using var provedor = new ServiceCollection().AddSingleton(autorizacoes.Servico).AddSingleton(issues.Servico)
            .AddSingleton(servico.Servico).AddSingleton<IRegistroDaEsteira>(new RegistroDaEsteira(ledger, ledger)).BuildServiceProvider();
        using var esteira = new Dante.Worker.Execucoes.EsteiraContinua(provedor.GetRequiredService<IServiceScopeFactory>(), null!, null!,
            null!, new Dante.Worker.Execucoes.OpcoesDaEsteira(true, 10, 120), NullLogger<Dante.Worker.Execucoes.EsteiraContinua>.Instance, relogio);
        MarcoDaEsteira[] Esperas() => ledger.Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.EsperaDaIssue).ToArray();
        const string cotaClaude = "a conta Claude atingiu o limite do provider na revisão";

        async Task<DateTimeOffset> Volta(string? erro, int falhas)
        {
            relogio.Avancar(TimeSpan.FromSeconds(10));
            typeof(TrabalhoDaFila).GetProperty(nameof(TrabalhoDaFila.UltimoErro))!.SetValue(trabalho, erro);
            ledger.FalhasDaEspera = falhas;
            ledger.NovaVolta();
            await esteira.VoltaAsync(CancellationToken.None);
            return relogio.GetUtcNow();
        }

        // O andamento muda como no banco: a transição é gravada com o estado da Issue.
        void Transitar(EstadoDaIssueDaEsteira de, Action mudar)
        {
            relogio.Avancar(TimeSpan.FromSeconds(10));
            mudar();
            ledger.Gravados.Add(MarcoDaEsteira.Transicao(issue, de, issue.Estado, OrigemDaTransicao.Pessoa, relogio.GetUtcNow()));
        }

        // A cota é vista e não gravada; a Issue para e é retomada com a gravação ainda falhando.
        var primeira = await Volta(cotaClaude, falhas: 100);
        Transitar(EstadoDaIssueDaEsteira.EmAndamento, () => issue.AguardarPessoa("pendência", relogio.GetUtcNow()));
        var parada = relogio.GetUtcNow();
        await Volta(cotaClaude, falhas: 100);
        Transitar(EstadoDaIssueDaEsteira.AguardandoPessoa, () => issue.Retomar(relogio.GetUtcNow(), OrigemDaTransicao.Pessoa));
        // Vista de novo no andamento novo, e a gravação ainda falha; na volta seguinte a espera acaba, e o banco ainda recusa.
        var segunda = await Volta(cotaClaude, falhas: 100);
        var fim = await Volta(null, falhas: 100);
        Assert.Empty(Esperas());
        await Volta(null, falhas: 0);
        await Volta(null, falhas: 0);
        Assert.Equal([(MotivoDaOciosidade.Cota, primeira), (MotivoDaOciosidade.Cota, segunda), (MotivoDaOciosidade.Nenhum, fim)],
            Esperas().Select(m => (m.Motivo!.Value, m.Quando)));

        // A cota conta trabalho do Claude da primeira vista até a parada, e da segunda até o fim.
        var r = RelatorioDaEsteira.Calcular(new FatosDoRelatorio
        {
            InicioDaMedicao = H(12),
            Marcos = [.. Vida(Guid.NewGuid(), H(12), H(13), true, (AgentKind.Claude, 1)), .. ledger.Gravados.Where(m =>
                m.Tipo is TipoDeMarcoDaEsteira.EsperaDaIssue or TipoDeMarcoDaEsteira.IssueTransitou)]
        }, H(12), H(13));
        Assert.Equal((parada - primeira + (fim - segunda)).TotalHours, r.OciosoComTrabalho, 6);
    }

    // #478, revisão 3: o sinal de vida tem relógio próprio. Com a volta a cada 300 s (o máximo aceito), mais que a folga do relatório, o
    // relatório cortado antes da volta seguinte não acusa queda do Worker que funciona; e o Worker que para de dar sinal ainda aparece
    // indisponível depois da folga.
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(300)]
    public async Task SinalDeVidaCabeNaFolgaEmQualquerRitmo(int ritmo)
    {
        Assert.True(Dante.Worker.Execucoes.EsteiraContinua.VerificacaoDaPresenca + RelatorioDaEsteira.IntervaloDaPresenca <
                    RelatorioDaEsteira.ToleranciaDaPresenca);
        var (ledger, esteira, relogio, provedor) = Esteira([], () => throw new NotSupportedException(), ritmo, 120, H(12));
        using var _ = esteira;
        await using var __ = provedor;
        var passo = Dante.Worker.Execucoes.EsteiraContinua.VerificacaoDaPresenca;
        var proximaVolta = H(12);
        // Trinta minutos de Worker funcionando, com uma gravação do sinal que falha no meio; depois ele cai sem marco de fim.
        while (relogio.GetUtcNow() < H(12, 30))
        {
            if (relogio.GetUtcNow() == H(12, 10)) ledger.Falhas = 1;
            if (relogio.GetUtcNow() >= proximaVolta)
            {
                await esteira.VoltaAsync(CancellationToken.None);
                proximaVolta = relogio.GetUtcNow() + TimeSpan.FromSeconds(ritmo);
            }
            else await esteira.PulsarAsync(CancellationToken.None);
            relogio.Avancar(passo);
        }
        var vida = ledger.Gravados.Where(m => m.Tipo is TipoDeMarcoDaEsteira.WorkerIniciado or TipoDeMarcoDaEsteira.WorkerAtivo)
            .Select(m => m.Quando).Order().ToArray();
        Assert.Equal(H(12), vida[0]);
        Assert.All(vida.Zip(vida.Skip(1)), par => Assert.True(par.Second - par.First < RelatorioDaEsteira.ToleranciaDaPresenca));

        // Cada corte, como a leitura do banco o faz: só os marcos até o fim pedido.
        RelatorioDaEsteiraDto Ate(DateTimeOffset fim) => RelatorioDaEsteira.Calcular(new FatosDoRelatorio
        {
            InicioDaMedicao = H(12), Marcos = ledger.Gravados.Where(m => m.Quando <= fim).ToArray()
        }, H(12), fim);
        for (var fim = H(12, 1); fim <= H(12, 30); fim += TimeSpan.FromSeconds(50))
            Assert.Equal(0, Ate(fim).HorasIndisponiveis, 9);
        var queda = Ate(H(13));
        Assert.True(queda.HorasIndisponiveis > 0.5 - RelatorioDaEsteira.ToleranciaDaPresenca.TotalHours - 1e-9);
        Assert.True(queda.HorasIndisponiveis < 0.5);
    }

    // #478, revisão 2: a espera genérica (sessões do projeto, worktrees, disco) fica com os provedores aptos ao trabalho da Issue: o da
    // etapa que espera, ou os do grupo. Uma Issue só do Claude não torna ociosa com trabalho a vaga livre do Codex.
    [Fact]
    public async Task EsperaGenericaSoOcupaComTrabalhoOsProvedoresAptosDaIssue()
    {
        var soClaude = new Dante.Application.Grupos.ResolucaoDeGrupoDto
        {
            Nome = "eng",
            Versao = new Dante.Application.Grupos.VersaoDoGrupoDto { HashDaConfiguracao = new string('c', 64) },
            Participantes = [new("dev", "claude-dev", true, null, new Dante.Application.Agentes.VersaoDoAgenteDto
            {
                Configuracao = new ConfiguracaoDoAgente(AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false)
            })]
        };
        const string Sessoes = "@app já usa 3 sessão(ões) de agente, e o limite do projeto é 3";
        const string Disco = "Sem espaço em disco para worktrees: 1,2 GiB livres, mínimo 5,0 GiB";

        // Pela etapa que espera, pelo grupo (sem etapa conhecida) e sem nenhum provedor conhecido.
        foreach (var (erro, comEtapa, grupo, comTrabalho) in new (string, bool, Dante.Application.Grupos.ResolucaoDeGrupoDto?, double)[]
                 {
                     (Sessoes, true, null, 1), (Disco, true, null, 1), (Sessoes, false, soClaude, 1), (Disco, false, soClaude, 1),
                     (Sessoes, false, null, 0),
                     // O grupo em outra versão não diz quem trabalharia nesta execução.
                     (Sessoes, false, soClaude with { Versao = new Dante.Application.Grupos.VersaoDoGrupoDto { HashDaConfiguracao = new string('d', 64) } }, 0)
                 })
        {
            var agora = H(10);
            var autorizacao = Autorizacao("@app");
            var execucao = new Execucao(1, TipoDeExecucao.Avulsa, AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, "{}", null,
                agora.AddHours(-1));
            execucao.Iniciar(agora.AddHours(-1));
            var issue = new IssueDaEsteira(autorizacao, execucao, 7, agora.AddHours(-1));
            var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, agora.AddHours(-1),
                AgentKind.Claude);
            var trabalho = TrabalhoDaFila.AvancarExecucao(execucao, etapa, "esteira:7", agora.AddHours(-1));
            typeof(TrabalhoDaFila).GetProperty(nameof(TrabalhoDaFila.UltimoErro))!.SetValue(trabalho, erro);
            var ledger = new LedgerDeMarcos();
            // A execução congelou o grupo na versão do soClaude.
            var servico = Servico(autorizacao, execucao, issue, trabalho, ledger, () => agora, comEtapa ? [etapa] : [], grupo,
                soClaude.Versao!.HashDaConfiguracao);
            await servico.AvancarAsync(issue.Id);
            var espera = Assert.Single(ledger.Gravados, m => m.Tipo == TipoDeMarcoDaEsteira.EsperaDaIssue);
            Assert.False(espera.AplicaSe(AgentKind.Codex) && espera.ComTrabalho == true);

            // As duas contas livres por uma hora: só a do Claude fica ociosa com trabalho; a do Codex, por outro provedor ou sem trabalho.
            var r = RelatorioDaEsteira.Calcular(new FatosDoRelatorio
            {
                InicioDaMedicao = H(10),
                Marcos = [.. Vida(Guid.NewGuid(), H(10), H(11), true, (AgentKind.Claude, 1), (AgentKind.Codex, 1)), .. ledger.Gravados]
            }, H(10), H(11));
            Assert.Equal(comTrabalho, r.OciosoComTrabalho, 6);
            Assert.Empty(r.Vagas.Single(v => v.Provedor == AgentKind.Codex).ComTrabalho.Where(h => h.Horas > 0));
            Assert.Equal(comTrabalho, r.Vagas.Single(v => v.Provedor == AgentKind.Claude).ComTrabalho.Sum(h => h.Horas), 6);
        }
    }

    // #478, revisão 5: a recusa de um grupo só deixa ociosa com trabalho a vaga do provedor dele quando há trabalho, isto é, quando
    // alguma candidata passa pela validação. Grupo utilizável do Claude e grupo do Codex em outra versão; ou só grupos indisponíveis.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task GrupoIndisponivelSoTemTrabalhoComCandidataApta(bool comGrupoUtilizavel, bool candidataApta)
    {
        const long Autorizador = 900;
        var agora = H(10);
        var hashClaude = new string('c', 64);
        var hashCodex = new string('d', 64);
        Dante.Application.Grupos.ResolucaoDeGrupoDto Grupo(string nome, AgentKind provedor, string hash) => new()
        {
            Nome = nome,
            Versao = new Dante.Application.Grupos.VersaoDoGrupoDto { HashDaConfiguracao = hash },
            Participantes = [new("dev", $"{nome}-dev", true, null, new Dante.Application.Agentes.VersaoDoAgenteDto
            {
                Configuracao = new ConfiguracaoDoAgente(provedor, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false)
            })]
        };
        var resolvidos = new Dictionary<string, Dante.Application.Grupos.ResolucaoDeGrupoDto>
        {
            // O do Claude resolve na versão autorizada só quando o cenário o quer utilizável; o do Codex tem sempre outra versão ativa.
            ["claude"] = Grupo("claude", AgentKind.Claude, comGrupoUtilizavel ? hashClaude : new string('e', 64)),
            ["codex"] = Grupo("codex", AgentKind.Codex, new string('f', 64))
        };
        var autorizacao = AutorizacaoPrevia.Permanente("@app", AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono,
            new string('a', 64), [new GrupoAutorizado("claude", hashClaude), new GrupoAutorizado("codex", hashCodex)],
            AutorizacaoPrevia.AcoesAutorizaveis, 4, 3, agora.AddDays(-1));
        autorizacao.Confirmar(AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, autorizacao.Hash, agora.AddDays(-1));
        var conexao = new ConexaoDeCodigo("dante", "secret://host/DANTE_GITHUB_APP_DANTE");
        var repositorio = new RepositorioDeCodigo("@app", "dono/app", 42, conexao);
        var atualizada = agora.AddHours(-2);
        var candidata = new CandidataDaEsteiraDto
        {
            Identidade = new IdentidadeDaCandidata(repositorio, 7, 700, atualizada, "main", new string('b', 40), 1, new string('a', 64)),
            Titulo = "Sete", UrlOficial = new Uri("https://github.com/dono/app/issues/7"), Labels = ["status:ready"]
        };
        var politica = new PoliticaDaEsteira("@app", "dono/app", 1, ["status:ready"], ["type:epic"], [Autorizador], 10, new string('a', 64));
        var lida = new IssueDeCodigoDto(repositorio, 7, 700, false, EstadoDoItemDeCodigo.Aberto, "Sete", "Faça.", ["status:ready"],
            new UsuarioDeCodigoDto(candidataApta ? Autorizador : 5, "autor", humano: true), atualizada,
            new Uri("https://github.com/dono/app/issues/7"));
        var ledger = new LedgerDeMarcos();
        var servico = new EsteiraAppService(
            Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name == nameof(IAutorizacaoPreviaRepository.ObterPorIdAsync)
                ? Task.FromResult<AutorizacaoPrevia?>(autorizacao) : throw new NotSupportedException(m.Name)).Servico,
            Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name is nameof(IIssueDaEsteiraRepository.ListarDaAutorizacaoAsync)
                or nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync)
                ? Task.FromResult<IReadOnlyList<IssueDaEsteira>>([]) : throw new NotSupportedException(m.Name)).Servico,
            Nenhum<IExecucaoRepository>(),
            Nenhum<IAprovacaoDeAcaoRepository>(),
            Falso<IFilaDeTrabalho>.Criar((m, _) => m.Name == "get_Agora" ? agora : throw new NotSupportedException(m.Name)).Servico,
            Nenhum<IReservaDeWorktreeRepository>(),
            Nenhum<IRoteirosAppService>(),
            Falso<Dante.Application.Grupos.ICadastroDeGruposAppService>.Criar((m, a) =>
                m.Name == nameof(Dante.Application.Grupos.ICadastroDeGruposAppService.ResolverParaExecucaoAsync)
                    ? Task.FromResult(resolvidos[(string)a[0]!]) : throw new NotSupportedException(m.Name)).Servico,
            Falso<ISelecaoDeCandidatasAppService>.Criar((m, _) => m.Name == nameof(ISelecaoDeCandidatasAppService.SelecionarAsync)
                ? Task.FromResult(new SelecaoDeCandidatasDto
                {
                    Alias = "@app", Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = agora, Candidatas = [candidata]
                }) : throw new NotSupportedException(m.Name)).Servico,
            // O plano só é pedido para uma candidata apta com grupo utilizável, caso que estes cenários não têm.
            Nenhum<IPlanoDaEsteiraAppService>(),
            Falso<IPoliticasDaEsteira>.Criar((m, _) => m.Name == nameof(IPoliticasDaEsteira.Obter)
                ? politica : throw new NotSupportedException(m.Name)).Servico,
            Falso<IProvedorDeCodigo>.Criar((m, _) => m.Name == nameof(IProvedorDeCodigo.ObterIssueAsync)
                ? Task.FromResult(lida) : throw new NotSupportedException(m.Name)).Servico,
            Nenhum<IMutacoesDeCodigoAppService>(),
            Nenhum<IEntregaDoArtefatoAppService>(),
            Nenhum<IAprovacoesDeAcaoAppService>(),
            Nenhum<IConsumidorDeAcoesAprovadas>(),
            Nenhum<ILiberacaoDoRoteiroAppService>(),
            ledger,
            validacao: Falso<IValidacaoDoArtefato>.Criar((m, _) => m.Name == nameof(IValidacaoDoArtefato.Configurada)
                ? true : throw new NotSupportedException(m.Name)).Servico,
            marcos: ledger);

        var escolha = await servico.EscolherAsync(autorizacao.Id);
        Assert.Null(escolha.Issue);
        var comTrabalho = escolha.Causas.Where(c => c.ComTrabalho).ToArray();
        if (!candidataApta)
        {
            // Nenhuma candidata passou: nenhum provedor fica ocioso com trabalho, nem o do grupo em outra versão.
            Assert.Empty(comTrabalho);
            Assert.Equal(MotivoDaOciosidade.CandidataRecusada, Assert.Single(escolha.Causas).Motivo);
        }
        else
        {
            // Com uma candidata apta e só grupos indisponíveis, cada provedor fica com a recusa do seu grupo.
            var grupo = Assert.Single(comTrabalho);
            Assert.Equal(MotivoDaOciosidade.GrupoIndisponivel, grupo.Motivo);
            Assert.Equal(new[] { AgentKind.Claude, AgentKind.Codex }.Order(), grupo.Provedores.Order());
        }

        // O relatório da hora seguinte, com as duas contas livres: o ocioso com trabalho é o que a seleção disse.
        var registro = new RegistroDaEsteira(ledger, ledger);
        Assert.True(await registro.RegistrarSelecaoAsync("@app", autorizacao.Id, escolha.Causas, agora));
        var r = RelatorioDaEsteira.Calcular(new FatosDoRelatorio
        {
            InicioDaMedicao = H(10),
            Marcos = [.. Vida(Guid.NewGuid(), H(10), H(11), true, (AgentKind.Claude, 1), (AgentKind.Codex, 1)), .. ledger.Gravados]
        }, H(10), H(11));
        Assert.Equal(candidataApta ? 2d : 0d, r.OciosoComTrabalho, 6);
    }

    // A esteira do Worker com as autorizações ativas dadas e um serviço da esteira que só escolhe.
    private static (LedgerDeMarcos Ledger, Dante.Worker.Execucoes.EsteiraContinua Esteira, FilaDuravelPostgreSqlTests.RelogioManual Relogio,
        ServiceProvider Provedor) Esteira(IReadOnlyList<AutorizacaoPrevia> ativas, Func<EscolhaDaEsteiraDto> escolher, int ritmo, int selecao,
            DateTimeOffset? inicio = null, Func<Guid, EscolhaDaEsteiraDto?>? escolherPor = null)
    {
        var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((_, _) => Task.FromResult(ativas));
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>([]));
        var servico = Falso<IEsteiraAppService>.Criar((metodo, argumentos) =>
            metodo.Name == nameof(IEsteiraAppService.EscolherAsync)
                ? Task.FromResult(escolherPor?.Invoke((Guid)argumentos[0]!) ?? escolher())
                : Task.CompletedTask);
        var ledger = new LedgerDeMarcos();
        var provedor = new ServiceCollection().AddSingleton(autorizacoes.Servico).AddSingleton(issues.Servico)
            .AddSingleton(servico.Servico).AddSingleton<IRegistroDaEsteira>(new RegistroDaEsteira(ledger, ledger)).BuildServiceProvider();
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(inicio ?? H(10));
        var esteira = new Dante.Worker.Execucoes.EsteiraContinua(provedor.GetRequiredService<IServiceScopeFactory>(), null!, null!,
            null!, new Dante.Worker.Execucoes.OpcoesDaEsteira(true, ritmo, selecao), NullLogger<Dante.Worker.Execucoes.EsteiraContinua>.Instance,
            relogio);
        return (ledger, esteira, relogio, provedor);
    }

    private static EsteiraAppService Servico(AutorizacaoPrevia autorizacao, Execucao execucao, IssueDaEsteira issue, TrabalhoDaFila trabalho,
        LedgerDeMarcos ledger, Func<DateTimeOffset> agora, IReadOnlyList<EtapaDaExecucao>? etapas = null,
        Dante.Application.Grupos.ResolucaoDeGrupoDto? grupo = null, string? hashDoRoteiro = null) => new(
        Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name == nameof(IAutorizacaoPreviaRepository.ObterPorIdAsync)
            ? Task.FromResult<AutorizacaoPrevia?>(autorizacao) : throw new NotSupportedException(m.Name)).Servico,
        Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ObterPorIdAsync)
            ? Task.FromResult<IssueDaEsteira?>(issue) : throw new NotSupportedException(m.Name)).Servico,
        Falso<IExecucaoRepository>.Criar((m, _) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
            ? Task.FromResult<Execucao?>(execucao) : throw new NotSupportedException(m.Name)).Servico,
        Falso<IAprovacaoDeAcaoRepository>.Criar((m, _) => m.Name == nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync)
            ? Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>([]) : throw new NotSupportedException(m.Name)).Servico,
        Falso<IFilaDeTrabalho>.Criar((m, _) => m.Name switch
        {
            "get_Agora" => agora(),
            nameof(IFilaDeTrabalho.ListarAtivosAsync) => Task.FromResult<IReadOnlyList<TrabalhoDaFila>>([trabalho]),
            _ => throw new NotSupportedException(m.Name)
        }).Servico,
        Nenhum<IReservaDeWorktreeRepository>(),
        Falso<IRoteirosAppService>.Criar((m, _) => m.Name switch
        {
            nameof(IRoteirosAppService.ObterAsync) => Task.FromResult<RoteiroDaExecucaoDto?>(new RoteiroDaExecucaoDto
            {
                IdExecucao = execucao.Id, Codigo = execucao.Codigo, Estado = execucao.Estado, NomeDoGrupo = grupo?.Nome ?? "",
                HashDaVersaoDoGrupo = hashDoRoteiro ?? grupo?.Versao?.HashDaConfiguracao ?? ""
            }),
            nameof(IRoteirosAppService.ObterRecuperacaoAsync) => Task.FromResult<RecuperacaoPossivelDto?>(null),
            _ => throw new NotSupportedException(m.Name)
        }).Servico,
        Falso<Dante.Application.Grupos.ICadastroDeGruposAppService>.Criar((m, _) =>
            m.Name == nameof(Dante.Application.Grupos.ICadastroDeGruposAppService.ResolverParaExecucaoAsync) && grupo is not null
                ? Task.FromResult(grupo) : throw new NotSupportedException(m.Name)).Servico,
        Nenhum<ISelecaoDeCandidatasAppService>(),
        Nenhum<IPlanoDaEsteiraAppService>(),
        Nenhum<IPoliticasDaEsteira>(),
        Nenhum<IProvedorDeCodigo>(),
        Nenhum<IMutacoesDeCodigoAppService>(),
        Nenhum<IEntregaDoArtefatoAppService>(),
        Nenhum<IAprovacoesDeAcaoAppService>(),
        Nenhum<IConsumidorDeAcoesAprovadas>(),
        Nenhum<ILiberacaoDoRoteiroAppService>(),
        ledger,
        marcos: ledger,
        etapas: etapas is null ? null : Falso<IEtapaDaExecucaoRepository>.Criar((m, _) => m.Name == nameof(IEtapaDaExecucaoRepository.ListarDaExecucaoAsync)
            ? Task.FromResult(etapas) : throw new NotSupportedException(m.Name)).Servico);

    private static T Nenhum<T>() where T : class => Falso<T>.Criar((m, _) => throw new NotSupportedException(m.Name)).Servico;

    // O ledger de marcos como o banco o vê: o que foi gravado, e o que está só no escopo desta volta. Uma gravação que falha não grava
    // nada; o escopo da volta seguinte começa vazio.
    internal sealed class LedgerDeMarcos : IMarcoDaEsteiraRepository, IUnitOfWorkDaOrquestracao
    {
        public List<MarcoDaEsteira> Gravados { get; } = [];
        public List<MarcoDaEsteira> Pendentes { get; } = [];
        public int Falhas { get; set; }
        // Falhas só das gravações que levam um motivo de seleção: a vida da esteira continua sendo gravada.
        public int FalhasDaSelecao { get; set; }
        // Falhas só das gravações que levam uma espera de Issue.
        public int FalhasDaEspera { get; set; }
        // O que a falha lança: o banco fora do ar, ou o tempo esgotado de um comando (TaskCanceledException sem cancelamento do host).
        public Func<Exception> Falha { get; set; } = () => new IOException("banco fora do ar");

        public void NovaVolta() => Pendentes.Clear();

        public void DescartarAlteracoesPendentes()
        {
        }

        public Task SalvarAlteracoesAsync(CancellationToken cancellationToken = default)
        {
            if (Falhas > 0)
            {
                Falhas--;
                throw Falha();
            }
            if (FalhasDaSelecao > 0 && Pendentes.Any(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao))
            {
                FalhasDaSelecao--;
                throw Falha();
            }
            if (FalhasDaEspera > 0 && Pendentes.Any(m => m.Tipo == TipoDeMarcoDaEsteira.EsperaDaIssue))
            {
                FalhasDaEspera--;
                throw Falha();
            }
            Gravados.AddRange(Pendentes);
            Pendentes.Clear();
            return Task.CompletedTask;
        }

        public Task<MarcoDaEsteira?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Gravados.SingleOrDefault(m => m.Id == id));

        public Task AdicionarAsync(MarcoDaEsteira entidade, CancellationToken cancellationToken = default)
        {
            Pendentes.Add(entidade);
            return Task.CompletedTask;
        }

        public void Atualizar(MarcoDaEsteira entidade) => throw new InvalidOperationException("Marcos só são acrescentados.");

        public void Remover(MarcoDaEsteira entidade) => throw new InvalidOperationException("Marcos só são acrescentados.");

        public Task<MarcoDaEsteira?> UltimoAsync(TipoDeMarcoDaEsteira tipo, string? alias, Guid? idIssueDaEsteira,
            DateTimeOffset? ate = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Gravados.Where(m => m.Tipo == tipo && (alias is null || m.Alias == alias) &&
                                                (idIssueDaEsteira is null || m.IdIssueDaEsteira == idIssueDaEsteira) &&
                                                (ate is null || m.Quando <= ate)).OrderBy(m => m.Quando).LastOrDefault());

        public Task<IReadOnlyList<MarcoDaEsteira>> UltimaSelecaoAsync(string alias, DateTimeOffset? ate = null,
            CancellationToken cancellationToken = default)
        {
            var doProjeto = Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao && m.Alias == alias &&
                                                (ate is null || m.Quando <= ate)).ToArray();
            return Task.FromResult<IReadOnlyList<MarcoDaEsteira>>(doProjeto.Length == 0 ? []
                : doProjeto.Where(m => m.Quando == doProjeto.Max(x => x.Quando)).ToArray());
        }

        public Task<IReadOnlyList<MarcoDaEsteira>> UltimasSelecoesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MarcoDaEsteira>>(Gravados.Where(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao)
                .GroupBy(m => m.Alias).Select(g => g.Last()).ToArray());

        public Task<bool> ExisteCiVerdeAsync(string alias, int pullRequest, string head, CancellationToken cancellationToken = default) =>
            Task.FromResult(Gravados.Any(m => m.Tipo == TipoDeMarcoDaEsteira.CiVerde && m.Alias == alias && m.PullRequest == pullRequest &&
                                              m.Head == head.ToLowerInvariant()));

        public void Descartar(MarcoDaEsteira marco) => Pendentes.Remove(marco);
    }
}
