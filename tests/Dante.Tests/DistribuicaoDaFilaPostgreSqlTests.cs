using System.Collections.Concurrent;
using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Worker.Execucoes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #490 (AD-157): reivindicação justa contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES). Conta, projeto e classe vêm do
// banco sem migration; a ordem de chegada é dada por criado_em explícito, nunca por milissegundos.
[Collection("FilaDuravel")]
public sealed class DistribuicaoDaFilaPostgreSqlTests
{
    private static readonly DateTimeOffset Inicio = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    // Uma vaga do Claude ocupada por outra sessão: só o trabalho que não abre sessão é reivindicado, e os do Claude esperam com o
    // motivo. Liberada a vaga, os projetos alternam mesmo com todos os de @a chegados antes.
    [PostgreSqlFact]
    public async Task ProjetosAlternamETrabalhoQueEsperaVagaGanhaOMotivo()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var contas = Contas(relogio, claude: 1);
        var a1 = await TrabalhoAsync(provider, AgentKind.Claude, "@a", 1);
        var a2 = await TrabalhoAsync(provider, AgentKind.Claude, "@a", 2);
        var a3 = await TrabalhoAsync(provider, AgentKind.Claude, "@a", 3);
        var b1 = await TrabalhoAsync(provider, AgentKind.Claude, "@b", 4);
        var b2 = await TrabalhoAsync(provider, AgentKind.Claude, "@b", 5);
        var semSessao = await TrabalhoAsync(provider, null, "@a", 6);
        var eu = Processador();

        var outra = await contas.OcuparAsync(AgentKind.Claude, false, false, default);
        var (primeiro, vaga) = await ReivindicarJustoAsync(provider, contas, eu);
        Assert.Equal((semSessao, (AgentKind?)null, (IDisposable?)null), (primeiro!.Id, primeiro.Conta, vaga));
        Assert.Null((await ReivindicarJustoAsync(provider, contas, eu)).Trabalho);
        foreach (var id in new[] { a1, a2, a3, b1, b2 })
        {
            var espera = await Escalar<string>(banco, $"SELECT ultimo_erro FROM orquestracao.trabalhos_da_fila WHERE id = '{id}'");
            Assert.Equal($"{ControleDeContas.AguardandoVaga}: as 1 vaga(s) da conta Claude estão ocupadas", espera);
        }
        Assert.Equal(0L, await Escalar<long>(banco,
            $"SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE estado = {(int)EstadoDoTrabalho.Reivindicado} AND id <> '{semSessao}'"));
        outra.Dispose();

        var ordem = new List<Guid>();
        while (await ReivindicarJustoAsync(provider, contas, eu) is { Trabalho: { } trabalho, Vaga: { } dela })
        {
            Assert.Equal((AgentKind.Claude, ClasseDoTrabalho.PedidoDePessoa), (trabalho.Conta, trabalho.Classe));
            ordem.Add(trabalho.Id);
            await ConcluirAsync(provider, trabalho);
            dela.Dispose();
        }
        Assert.Equal([a1, b1, a2, b2, a3], ordem);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    // A classe vem da Issue da esteira na raiz: o pedido de pessoa pronto antes de a vaga abrir passa à frente dos contínuos da mesma
    // conta, enquanto o contínuo da outra conta segue.
    [PostgreSqlFact]
    public async Task PedidoDePessoaPassaAFrenteDoContinuoDaMesmaConta()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var contas = Contas(relogio, claude: 1, codex: 1);
        var autorizacao = await AutorizarAsync(provider);
        var continuoClaude = await TrabalhoAsync(provider, AgentKind.Claude, "@app", 1, autorizacao, issue: 7);
        var continuoCodex = await TrabalhoAsync(provider, AgentKind.Codex, "@app", 2, autorizacao, issue: 8);
        var pessoa = await TrabalhoAsync(provider, AgentKind.Claude, "@outro", 3);
        var eu = Processador();

        var rodando = await contas.OcuparAsync(AgentKind.Claude, false, false, default);
        var (codex, vagaCodex) = await ReivindicarJustoAsync(provider, contas, eu);
        Assert.Equal((continuoCodex, AgentKind.Codex, ClasseDoTrabalho.Continuo), (codex!.Id, codex.Conta, codex.Classe));
        Assert.Null((await ReivindicarJustoAsync(provider, contas, eu)).Trabalho);
        rodando.Dispose();

        var (proximo, vaga) = await ReivindicarJustoAsync(provider, contas, eu);
        Assert.Equal((pessoa, ClasseDoTrabalho.PedidoDePessoa, "@outro"), (proximo!.Id, proximo.Classe, proximo.Projeto));
        await ConcluirAsync(provider, proximo);
        vaga!.Dispose();
        var (seguinte, ultima) = await ReivindicarJustoAsync(provider, contas, eu);
        Assert.Equal((continuoClaude, ClasseDoTrabalho.Continuo), (seguinte!.Id, seguinte.Classe));
        ultima!.Dispose();
        vagaCodex!.Dispose();
    }

    // Reivindicações concorrentes, com o banco real: nenhuma passa do limite da conta, e a vaga provisória das que não acharam
    // trabalho volta. Liberadas as vagas, a fila segue de onde parou.
    [PostgreSqlFact]
    public async Task ReivindicacoesConcorrentesNaoPassamDoLimiteNemPrendemVaga()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var contas = Contas(relogio, claude: 2, codex: 1);
        for (var i = 0; i < 20; i++) await TrabalhoAsync(provider, AgentKind.Claude, $"@p{i % 3}", i);
        for (var i = 0; i < 10; i++) await TrabalhoAsync(provider, AgentKind.Codex, $"@p{i % 3}", 20 + i);
        var mantidas = new ConcurrentBag<(TrabalhoReivindicado Trabalho, IDisposable Vaga)>();
        var largada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processadores = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            var eu = Processador();
            await largada.Task;
            for (var volta = 0; volta < 5; volta++)
                if (await ReivindicarJustoAsync(provider, contas, eu) is { Trabalho: { } trabalho, Vaga: { } vaga })
                    mantidas.Add((trabalho, vaga));
        })).ToArray();
        largada.SetResult();
        await Task.WhenAll(processadores);

        Assert.Equal((2, 1), (mantidas.Count(m => m.Trabalho.Conta == AgentKind.Claude), mantidas.Count(m => m.Trabalho.Conta == AgentKind.Codex)));
        Assert.Equal(3L, await Escalar<long>(banco,
            $"SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE estado = {(int)EstadoDoTrabalho.Reivindicado}"));
        Assert.Equal((2, 1), (Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));
        foreach (var (trabalho, vaga) in mantidas)
        {
            await ConcluirAsync(provider, trabalho);
            vaga.Dispose();
        }
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
        Assert.NotNull((await ReivindicarJustoAsync(provider, contas, Processador())).Trabalho);
    }

    // O processador com DistribuicaoJusta: o executor adota a vaga reservada na OcuparAsync (sem ela, a única vaga do Claude estaria
    // ocupada pela própria reserva) e os projetos alternam. Sem a configuração nova, a mesma fila sai na ordem de hoje.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessadorDistribuiSoComAConfiguracaoNova(bool distribuicaoJusta)
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        var contas = Contas(TimeProvider.System, claude: 1);
        var agora = DateTimeOffset.UtcNow;
        var projetos = new Dictionary<Guid, string>();
        foreach (var (projeto, minuto) in new[] { ("@a", 5), ("@a", 4), ("@a", 3), ("@b", 2), ("@b", 1) })
            projetos[await TrabalhoAsync(provider, AgentKind.Claude, projeto, 0, criadoEm: agora.AddMinutes(-minuto))] = projeto;
        var porExecucao = await ProjetosPorExecucaoAsync(banco, projetos);
        var ordem = new ConcurrentQueue<string>();
        var executor = new ExecutorDeTeste(async (alvo, controle, token) =>
        {
            using var vaga = await contas.OcuparAsync(AgentKind.Claude, false, false, token);
            ordem.Enqueue(porExecucao[alvo.IdExecucao]);
            await controle.IniciarAsync(token);
            await controle.ConcluirAsync(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida, 0), token);
        });
        var processador = new ProcessadorDaFila(provider.GetRequiredService<IServiceScopeFactory>(), Processador(),
            Rapidas with { DistribuicaoJusta = distribuicaoJusta }, new SinalDaFila(), [executor], new MetricasDaFila(),
            NullLogger<ProcessadorDaFila>.Instance, contas: contas);
        await processador.StartAsync(CancellationToken.None);
        try
        {
            await Eventually(() => Task.FromResult(ordem.Count == 5), TimeSpan.FromSeconds(20));
        }
        finally
        {
            await processador.StopAsync(CancellationToken.None);
        }
        Assert.Equal(distribuicaoJusta ? ["@a", "@b", "@a", "@b", "@a"] : ["@a", "@a", "@a", "@b", "@b"], ordem);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    // Conta sem migration, pelo ledger: a versão da etapa vale mesmo com outro agente gravado nela; a tarefa avulsa montada de verdade
    // (versão na execução, driver na etapa) e a mesma tarefa com o agente da etapa apagado caem na conta da versão. Com o Claude
    // ocupado, só os trabalhos do Codex são reivindicados, e os do Claude esperam com o motivo da conta deles.
    [PostgreSqlFact]
    public async Task ContaVemDaVersaoDoAgenteETarefaAvulsaPelaMontagemReal()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var contas = Contas(relogio, claude: 1, codex: 3);
        var versaoCodexAgenteClaude = await TrabalhoAsync(provider, AgentKind.Codex, "@a", 1, agenteDaEtapa: AgentKind.Claude);
        var versaoClaude = await TrabalhoAsync(provider, AgentKind.Claude, "@a", 2);
        var tarefaCodex = await TarefaAsync(provider, AgentKind.Codex, "@b", 3);
        var tarefaClaude = await TarefaAsync(provider, AgentKind.Claude, "@b", 4);
        var tarefaCodexSemAgente = await TarefaAsync(provider, AgentKind.Codex, "@c", 5);
        await Executar(banco, $"UPDATE orquestracao.etapas_da_execucao SET agente = NULL WHERE id = " +
            $"(SELECT id_etapa FROM orquestracao.trabalhos_da_fila WHERE id = '{tarefaCodexSemAgente}')");
        Assert.Equal(1L, await Escalar<long>(banco, "SELECT count(*) FROM orquestracao.etapas_da_execucao e " +
            $"JOIN orquestracao.trabalhos_da_fila t ON t.id_etapa = e.id WHERE t.id = '{tarefaCodex}' AND e.id_versao_do_agente IS NULL " +
            $"AND e.agente = {(int)AgentKind.Codex}"));
        var eu = Processador();

        using var ocupada = await contas.OcuparAsync(AgentKind.Claude, false, false, default);
        var mantidas = new List<IDisposable>();
        var reivindicados = new List<(Guid, AgentKind?, string?)>();
        while (await ReivindicarJustoAsync(provider, contas, eu) is { Trabalho: { } trabalho, Vaga: { } vaga })
        {
            reivindicados.Add((trabalho.Id, trabalho.Conta, trabalho.Projeto));
            mantidas.Add(vaga);
        }
        Assert.Equal([(versaoCodexAgenteClaude, AgentKind.Codex, "@a"), (tarefaCodex, AgentKind.Codex, "@b"),
            (tarefaCodexSemAgente, AgentKind.Codex, "@c")], reivindicados);
        foreach (var id in new[] { versaoClaude, tarefaClaude })
            Assert.Equal($"{ControleDeContas.AguardandoVaga}: as 1 vaga(s) da conta Claude estão ocupadas",
                await Escalar<string>(banco, $"SELECT ultimo_erro FROM orquestracao.trabalhos_da_fila WHERE id = '{id}'"));
        foreach (var vaga in mantidas) vaga.Dispose();
    }

    // Uma transação mantém travado um pendente de conta cheia ainda sem motivo: o registro de motivos o pula, e o trabalho livre de
    // outra conta e o que não abre sessão são reivindicados sem esperar a trava. Solta a trava, o motivo aparece na volta seguinte.
    [PostgreSqlFact]
    public async Task LinhaTravadaNaoBloqueiaAReivindicacaoNemORegistroDeMotivos()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var contas = Contas(relogio, claude: 1, codex: 1);
        var travado = await TrabalhoAsync(provider, AgentKind.Claude, "@a", 1);
        var codex = await TrabalhoAsync(provider, AgentKind.Codex, "@b", 2);
        var semSessao = await TrabalhoAsync(provider, null, "@c", 3);
        var eu = Processador();
        using var ocupada = await contas.OcuparAsync(AgentKind.Claude, false, false, default);

        await using (var conexao = new Npgsql.NpgsqlConnection(banco.ConnectionString))
        {
            await conexao.OpenAsync();
            await using var transacao = await conexao.BeginTransactionAsync();
            await using (var trava = new Npgsql.NpgsqlCommand(
                $"SELECT 1 FROM orquestracao.trabalhos_da_fila WHERE id = '{travado}' FOR UPDATE", conexao, transacao))
                await trava.ExecuteScalarAsync();

            var (primeiro, vaga) = await ReivindicarJustoAsync(provider, contas, eu).WaitAsync(TimeSpan.FromSeconds(10));
            var (segundo, nenhuma) = await ReivindicarJustoAsync(provider, contas, eu).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal([codex, semSessao], new[] { primeiro!.Id, segundo!.Id });
            Assert.Null(nenhuma);
            vaga!.Dispose();
            await FilaAsync(provider, async f =>
            {
                await f.RegistrarEsperaAsync(contas.Retratar());
                return true;
            }).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(await Escalar<object>(banco,
                $"SELECT ultimo_erro FROM orquestracao.trabalhos_da_fila WHERE id = '{travado}'") as string);
            await transacao.RollbackAsync();
        }
        Assert.Null((await ReivindicarJustoAsync(provider, contas, eu)).Trabalho);
        Assert.StartsWith(ControleDeContas.AguardandoVaga,
            await Escalar<string>(banco, $"SELECT ultimo_erro FROM orquestracao.trabalhos_da_fila WHERE id = '{travado}'"));
    }

    // Lease vencido de quem espera vaga: o dono já perdeu a posse, e o trabalho volta a pendente com o motivo, primeiro pelo registro
    // sem reivindicação (slots ocupados), depois pela própria reivindicação, aparecendo na espera da esteira (ativos pendentes com
    // ultimo_erro). Nada é reivindicado, e a posse antiga não renova.
    [PostgreSqlFact]
    public async Task LeaseVencidoQueEsperaVagaVoltaAPendenteComOMotivo()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var contas = Contas(relogio, claude: 1);
        var primeiro = await TrabalhoAsync(provider, AgentKind.Claude, "@a", 1);
        var segundo = await TrabalhoAsync(provider, AgentKind.Claude, "@b", 2);
        var execucoes = new[] { await IdDaExecucaoAsync(banco, primeiro), await IdDaExecucaoAsync(banco, segundo) };
        using var ocupada = await contas.OcuparAsync(AgentKind.Claude, false, false, default);
        var motivo = $"{ControleDeContas.AguardandoVaga}: as 1 vaga(s) da conta Claude estão ocupadas";
        var outro = Processador();

        // Pelo registro: só o primeiro tinha lease, agora vencido.
        var posse = (await FilaAsync(provider, f => f.ReivindicarAsync(outro, Lease)))!;
        Assert.Equal(primeiro, posse.Id);
        relogio.Avancar(Lease + TimeSpan.FromSeconds(1));
        await FilaAsync(provider, async f =>
        {
            await f.RegistrarEsperaAsync(contas.Retratar());
            return true;
        });
        await EsperandoAsync();
        Assert.False(await FilaAsync(provider, f => f.RenovarAsync(posse.Posse, Lease)));

        // Pela reivindicação: os dois com lease vencido.
        var posses = new List<PosseDoTrabalho>();
        for (var i = 0; i < 2; i++) posses.Add((await FilaAsync(provider, f => f.ReivindicarAsync(outro, Lease)))!.Posse);
        relogio.Avancar(Lease + TimeSpan.FromSeconds(1));
        Assert.Null((await ReivindicarJustoAsync(provider, contas, Processador())).Trabalho);
        await EsperandoAsync();
        foreach (var antiga in posses) Assert.False(await FilaAsync(provider, f => f.RenovarAsync(antiga, Lease)));
        Assert.Equal(1, Ativas(contas, AgentKind.Claude));

        async Task EsperandoAsync()
        {
            var ativos = await FilaAsync(provider, f => f.ListarAtivosAsync(execucoes));
            Assert.Equal(2, ativos.Count);
            Assert.All(ativos, t => Assert.Equal((EstadoDoTrabalho.Pendente, motivo, (string?)null),
                (t.Estado, t.UltimoErro, t.Trabalhador)));
        }
    }

    // Com o único slot do processador e a única vaga do Claude numa sessão longa, o trabalho que chega da mesma conta ganha o motivo
    // durante toda a espera, sem ser reivindicado; terminada a sessão, ele roda.
    [PostgreSqlFact]
    public async Task ComOsSlotsOcupadosQuemChegaEsperaComMotivo()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        var contas = Contas(TimeProvider.System, claude: 1);
        var agora = DateTimeOffset.UtcNow;
        var longa = await TrabalhoAsync(provider, AgentKind.Claude, "@a", 0, criadoEm: agora.AddMinutes(-2));
        var idLonga = await IdDaExecucaoAsync(banco, longa);
        var soltar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rodando = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concluidas = new ConcurrentQueue<Guid>();
        var executor = new ExecutorDeTeste(async (alvo, controle, token) =>
        {
            using var vaga = await contas.OcuparAsync(AgentKind.Claude, false, false, token);
            await controle.IniciarAsync(token);
            if (alvo.IdExecucao == idLonga)
            {
                rodando.TrySetResult();
                await soltar.Task.WaitAsync(token);
            }
            await controle.ConcluirAsync(new ResultadoDaEtapaDto(EstadoDaEtapa.Concluida, 0), token);
            concluidas.Enqueue(alvo.IdExecucao);
        });
        var sinal = new SinalDaFila();
        var processador = new ProcessadorDaFila(provider.GetRequiredService<IServiceScopeFactory>(), Processador(),
            Rapidas with { DistribuicaoJusta = true, Slots = 1 }, sinal, [executor], new MetricasDaFila(),
            NullLogger<ProcessadorDaFila>.Instance, contas: contas);
        await processador.StartAsync(CancellationToken.None);
        try
        {
            await rodando.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var nova = await TrabalhoAsync(provider, AgentKind.Claude, "@b", 0, criadoEm: agora.AddMinutes(-1));
            sinal.Sinalizar();
            await Eventually(async () => await Escalar<object>(banco,
                $"SELECT ultimo_erro FROM orquestracao.trabalhos_da_fila WHERE id = '{nova}'") is string motivo &&
                motivo == $"{ControleDeContas.AguardandoVaga}: as 1 vaga(s) da conta Claude estão ocupadas", TimeSpan.FromSeconds(20));
            Assert.Equal((long)EstadoDoTrabalho.Pendente, await Escalar<int>(banco,
                $"SELECT estado FROM orquestracao.trabalhos_da_fila WHERE id = '{nova}'"));
            soltar.SetResult();
            await Eventually(() => Task.FromResult(concluidas.Count == 2), TimeSpan.FromSeconds(20));
        }
        finally
        {
            soltar.TrySetResult();
            await processador.StopAsync(CancellationToken.None);
        }
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    // Só espera vaga quem vai abrir sessão (#490, AD-157). Com as duas contas saturadas, o avanço da coordenação (turno sem agente,
    // embora a execução guarde a versão do coordenador), a recuperação de etapa EmExecucao com lease vencido, o pedido de cancelamento,
    // o descarte (execução fora de Pendente/EmExecucao) e as tentativas esgotadas são reivindicados sem conta nem vaga; o planejamento
    // da mesma coordenação e o turno comum esperam, com o motivo. A avaliação real do processador confirma que nenhum dos reivindicados
    // abre sessão.
    [PostgreSqlFact]
    public async Task CaminhosSemSessaoNaoEsperamVaga()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var contas = Contas(relogio, claude: 1, codex: 1);
        var eu = Processador();

        // Recuperação: reivindicada pela fila de sempre, iniciada e com o lease perdido.
        var recuperacao = await TrabalhoAsync(provider, AgentKind.Claude, "@r", 1);
        var posse = (await FilaAsync(provider, f => f.ReivindicarAsync(Processador(), Lease)))!;
        Assert.Equal(recuperacao, posse.Id);
        await using (var escopo = provider.CreateAsyncScope())
            await escopo.ServiceProvider.GetRequiredService<IFilaDeExecucoesAppService>().IniciarEtapaAsync(posse.Posse, posse.IdEtapa!.Value);
        relogio.Avancar(Lease + TimeSpan.FromSeconds(1));

        var (avanco, planejamento) = await CoordenacaoAsync(provider);
        var cancelada = await TrabalhoAsync(provider, AgentKind.Claude, "@x", 2);
        await Executar(banco, "INSERT INTO orquestracao.eventos (id, tipo, id_execucao, dados, ocorrido_em) VALUES " +
            $"(gen_random_uuid(), {(int)TipoDeEventoDeOrquestracao.CancelamentoSolicitado}, '{await IdDaExecucaoAsync(banco, cancelada)}', " +
            """'{"autor":"telegram:1001","motivo":"não preciso mais"}', now())""");
        var descartada = await TrabalhoAsync(provider, AgentKind.Claude, "@d", 3);
        await Executar(banco, $"UPDATE orquestracao.execucoes SET estado = {(int)EstadoDaExecucao.AguardandoAprovacao} " +
            $"WHERE id = '{await IdDaExecucaoAsync(banco, descartada)}'");
        var esgotada = await TrabalhoAsync(provider, AgentKind.Codex, "@e", 4);
        await Executar(banco, $"UPDATE orquestracao.trabalhos_da_fila SET tentativas = maximo_de_tentativas WHERE id = '{esgotada}'");
        var comum = await TrabalhoAsync(provider, AgentKind.Claude, "@c", 5);
        await contas.RegistrarLimiteAsync(AgentKind.Claude, default);
        await contas.RegistrarLimiteAsync(AgentKind.Codex, default);

        var acoes = new Dictionary<Guid, AcaoDoTrabalho>();
        while (await ReivindicarJustoAsync(provider, contas, eu) is { Trabalho: { } trabalho } reivindicado)
        {
            Assert.Equal(((AgentKind?)null, (IDisposable?)null), (trabalho.Conta, reivindicado.Vaga));
            await using var escopo = provider.CreateAsyncScope();
            var avaliacao = await escopo.ServiceProvider.GetRequiredService<IFilaDeExecucoesAppService>().AvaliarAsync(trabalho);
            acoes[trabalho.Id] = avaliacao.Acao;
            if (trabalho.Id == esgotada) Assert.True(trabalho.Tentativas > trabalho.MaximoDeTentativas);
        }
        Assert.Equal(new Dictionary<Guid, AcaoDoTrabalho>
        {
            [recuperacao] = AcaoDoTrabalho.Interromper,
            [avanco] = AcaoDoTrabalho.Executar,
            [cancelada] = AcaoDoTrabalho.Cancelar,
            [descartada] = AcaoDoTrabalho.Descartar,
            [esgotada] = AcaoDoTrabalho.Executar
        }, acoes);
        // O motivo traz também o reset não lido (#494, AD-158): a leitura da cota falha neste teste.
        var reconsulta = relogio.GetUtcNow() + ControleDeContas.EsperaSemReset;
        foreach (var (id, conta) in new[] { (planejamento, AgentKind.Codex), (comum, AgentKind.Claude) })
        {
            var motivo = await Escalar<string>(banco, $"SELECT ultimo_erro FROM orquestracao.trabalhos_da_fila WHERE id = '{id}'");
            Assert.StartsWith($"{ControleDeContas.AguardandoVaga}: a conta {conta} atingiu o limite do provider até " +
                $"{reconsulta:yyyy-MM-dd HH:mm} UTC (reset não lido (", motivo);
            Assert.EndsWith($"), nova conferência em {reconsulta:u})", motivo);
        }
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    // O processador leva a classe do trabalho até a guarda (#490, AD-157): com duas vagas no Codex, uma reservada para pessoas e a outra
    // ocupada, o contínuo reivindicado no Claude que troca para o Codex é devolvido com o motivo da reserva; a vaga do Claude volta antes
    // da recusa e a última do Codex continua disponível para pedido de pessoa.
    [PostgreSqlFact]
    public async Task ProcessadorAplicaAReservaNaTrocaDeAgente()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        var contas = Contas(TimeProvider.System, claude: 1, codex: 2, reservaCodex: 1);
        // O processador roda no relógio real: a autorização também, senão vence conforme a data de hoje.
        var agora = DateTimeOffset.UtcNow;
        var autorizacao = await AutorizarAsync(provider, criadaEm: agora.AddHours(-3));
        var continuo = await TrabalhoAsync(provider, AgentKind.Claude, "@app", 0, autorizacao, issue: 7,
            criadoEm: agora.AddMinutes(-1));
        using var outra = await contas.OcuparAsync(AgentKind.Codex, false, false, default);
        var recusa = new TaskCompletionSource<(int Claude, int Codex)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new ExecutorDeTeste(async (_, _, token) =>
        {
            try
            {
                using var troca = await contas.OcuparAsync(AgentKind.Codex, false, false, token);
            }
            catch (ContaIndisponivelException)
            {
                recusa.TrySetResult((Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));
                throw;
            }
        });
        var processador = new ProcessadorDaFila(provider.GetRequiredService<IServiceScopeFactory>(), Processador(),
            Rapidas with { DistribuicaoJusta = true }, new SinalDaFila(), [executor], new MetricasDaFila(),
            NullLogger<ProcessadorDaFila>.Instance, contas: contas);
        await processador.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal((0, 1), await recusa.Task.WaitAsync(TimeSpan.FromSeconds(20)));
            var motivo = $"{ControleDeContas.AguardandoVaga}: 1 vaga(s) da conta Codex reservada(s) para pedidos de pessoas";
            await Eventually(async () => await Escalar<object>(banco,
                $"SELECT ultimo_erro FROM orquestracao.trabalhos_da_fila WHERE id = '{continuo}' AND estado = {(int)EstadoDoTrabalho.Pendente}")
                is string gravado && gravado.Contains(motivo, StringComparison.Ordinal), TimeSpan.FromSeconds(20));
        }
        finally
        {
            await processador.StopAsync(CancellationToken.None);
        }
        Assert.Equal((0, 1), (Ativas(contas, AgentKind.Claude), Ativas(contas, AgentKind.Codex)));
        var codex = contas.Retratar().Contas.Single(c => c.Conta == AgentKind.Codex);
        Assert.Equal((true, false), (codex.AdmitePessoa, codex.AdmiteContinuo));
    }

    // #500 (AD-166), o cenário do piloto: a E71 (#494, p0) admitida às 22:00 enfileira o passo seguinte às 23:02; a E76 (#411, p2)
    // foi admitida às 22:31 e a E77 (#497, p0) às 22:40, ambas com o primeiro passo na fila antes do passo da E71. A reivindicação lê
    // prioridade e antiguidade do ledger: a vaga vai para a E71, depois a E77 e só então a E76.
    [PostgreSqlFact]
    public async Task ReivindicacaoLePrioridadeEAntiguidadeDoLedger()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var contas = Contas(relogio, claude: 1);
        var autorizacao = await AutorizarAsync(provider, paralelismo: 3);
        var noite = Inicio.AddMinutes(-90);
        var e76 = await TrabalhoAsync(provider, AgentKind.Claude, "@app", 0, autorizacao, issue: 411,
            criadoEm: noite.AddMinutes(31), prioridade: 2);
        var e77 = await TrabalhoAsync(provider, AgentKind.Claude, "@app", 0, autorizacao, issue: 497,
            criadoEm: noite.AddMinutes(40), prioridade: 0);
        var e71 = await TrabalhoAsync(provider, AgentKind.Claude, "@app", 0, autorizacao, issue: 494,
            criadoEm: noite.AddMinutes(62), prioridade: 0, raizCriadaEm: noite);
        var eu = Processador();

        var ordem = new List<Guid>();
        while (await ReivindicarJustoAsync(provider, contas, eu) is { Trabalho: { } trabalho, Vaga: { } vaga })
        {
            Assert.Equal((ClasseDoTrabalho.Continuo, "@app"), (trabalho.Classe, trabalho.Projeto));
            ordem.Add(trabalho.Id);
            await ConcluirAsync(provider, trabalho);
            vaga.Dispose();
        }
        Assert.Equal([e71, e77, e76], ordem);
        Assert.All(contas.Situacao(), c => Assert.Equal(0, c.SessoesAtivas));
    }

    // #500 (AD-166): com a distribuição desligada, o trabalho de uma Issue P0 sai antes do de uma P2 que entrou antes, pela prioridade
    // gravada quando o trabalho é enfileirado: o primeiro passo, com a execução ainda na unidade de trabalho, e o passo seguinte, lido
    // do ledger já gravado. Pedido de pessoa fica com a prioridade de sempre.
    [PostgreSqlFact]
    public async Task ComADistribuicaoDesligadaAIssueP0SaiAntesDaP2()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var autorizacao = await AutorizarAsync(provider);
        var p2 = await TrabalhoAsync(provider, AgentKind.Claude, "@app", 1, autorizacao, issue: 411, prioridade: 2);
        var pessoa = await TrabalhoAsync(provider, AgentKind.Claude, "@app", 2);
        var p0 = await TrabalhoAsync(provider, AgentKind.Claude, "@app", 3, autorizacao, issue: 494, prioridade: 0);
        var seguinteDaP2 = await PassoSeguinteAsync(provider, await IdDaExecucaoAsync(banco, p2), Inicio.AddMinutes(-90));
        Assert.Equal((2, 0, 0, 2), (await Escalar<int>(banco, $"SELECT prioridade FROM orquestracao.trabalhos_da_fila WHERE id = '{p2}'"),
            await Escalar<int>(banco, $"SELECT prioridade FROM orquestracao.trabalhos_da_fila WHERE id = '{pessoa}'"),
            await Escalar<int>(banco, $"SELECT prioridade FROM orquestracao.trabalhos_da_fila WHERE id = '{p0}'"),
            await Escalar<int>(banco, $"SELECT prioridade FROM orquestracao.trabalhos_da_fila WHERE id = '{seguinteDaP2}'")));
        var eu = Processador();

        var ordem = new List<Guid>();
        while (await ReivindicarAsync(provider, eu) is { } trabalho)
        {
            ordem.Add(trabalho.Id);
            await ConcluirAsync(provider, trabalho);
        }
        Assert.Equal([pessoa, p0, p2, seguinteDaP2], ordem);
    }

    // #500 (AD-166), revisão: no empate entre projetos nunca atendidos, a vaga vai para o projeto da AD-157 (o de chegada mais antiga),
    // não para a P0 nova do outro projeto. Sem prioridade, dois pedidos de pessoa do mesmo projeto saem pela chegada do trabalho, não
    // pela criação da raiz: o passo das 12h com raiz às 10h fica atrás do enfileirado às 11h com raiz às 11h.
    [PostgreSqlFact]
    public async Task PrioridadeNaoDecideOEmpateEntreProjetosNemOrdenaPedidosSemIssue()
    {
        await using var banco = await FilaAsync();
        var relogio = new RelogioManual(Inicio);
        await using var provider = Provider(banco.ConnectionString, relogio);
        var contas = Contas(relogio, claude: 1);
        var autorizacao = await AutorizarAsync(provider, paralelismo: 3);
        var noite = Inicio.AddHours(-3);
        var p3DeA = await TrabalhoAsync(provider, AgentKind.Claude, "@a", 0, autorizacao, issue: 1, criadoEm: noite, prioridade: 3);
        var p0DeB = await TrabalhoAsync(provider, AgentKind.Claude, "@b", 0, autorizacao, issue: 2, criadoEm: noite.AddMinutes(30),
            prioridade: 0);
        var raizAntigaPassoNovo = await TrabalhoAsync(provider, AgentKind.Claude, "@p", 0, criadoEm: noite.AddHours(2),
            raizCriadaEm: noite);
        var raizNovaPassoAntigo = await TrabalhoAsync(provider, AgentKind.Claude, "@p", 0, criadoEm: noite.AddHours(1));
        var eu = Processador();

        var ordem = new List<Guid>();
        while (await ReivindicarJustoAsync(provider, contas, eu) is { Trabalho: { } trabalho, Vaga: { } vaga })
        {
            ordem.Add(trabalho.Id);
            await ConcluirAsync(provider, trabalho);
            vaga.Dispose();
        }
        Assert.Equal([raizNovaPassoAntigo, raizAntigaPassoNovo, p3DeA, p0DeB], ordem);
    }

    // ---- apoio ----

    private static ControleDeContas Contas(TimeProvider relogio, int claude = 1, int codex = 1, int reservaCodex = 0) =>
        new(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(claude), [AgentKind.Codex] = new(codex, ReservaParaPessoas: reservaCodex)
        }, new SemCota(), null, relogio);

    // Coordenação gravada como a do ledger (execução Coordenada com a versão do coordenador, Codex): o avanço (turno sem agente, sem
    // versão na etapa) e um planejamento (turno com o agente do coordenador), cada um com o seu trabalho já disponível.
    private static async Task<(Guid Avanco, Guid Planejamento)> CoordenacaoAsync(IServiceProvider provider)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var c = new CoordenacaoDominioTests.Cenario(await s.GetRequiredService<IExecucaoRepository>().ReservarNumeroAsync());
        foreach (var agente in c.Agentes) await s.GetRequiredService<IAgenteRepository>().AdicionarAsync(agente);
        foreach (var versao in c.Versoes) await s.GetRequiredService<IVersaoDoAgenteRepository>().AdicionarAsync(versao);
        await s.GetRequiredService<Dante.Application.Grupos.IGrupoDeAgentesRepository>().AdicionarAsync(c.Grupo);
        await s.GetRequiredService<Dante.Application.Grupos.IVersaoDoGrupoRepository>().AdicionarAsync(c.VersaoDoGrupo);
        await s.GetRequiredService<Dante.Application.Grupos.IAtivacaoDeVersaoDoGrupoRepository>().AdicionarAsync(c.Ativacao);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        var quando = Inicio.AddMinutes(-100);
        var avanco = new EtapaDaExecucao(c.Execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, quando);
        var planejamento = new EtapaDaExecucao(c.Execucao, 2, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, quando,
            c.Coordenador.Versao.Configuracao.Driver);
        Assert.Equal((AgentKind.Codex, true), (c.Coordenador.Versao.Configuracao.Driver, CoordenacoesAppService.EhAvanco(avanco)));
        var trabalhos = new[] { avanco, planejamento }
            .Select(e => TrabalhoDaFila.AvancarExecucao(c.Execucao, e, $"coordenacao:{Guid.NewGuid()}", quando)).ToArray();
        await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(c.Execucao);
        foreach (var etapa in new[] { avanco, planejamento })
            await s.GetRequiredService<IEtapaDaExecucaoRepository>().AdicionarAsync(etapa);
        foreach (var trabalho in trabalhos) await s.GetRequiredService<IFilaDeTrabalho>().EnfileirarAsync(trabalho);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return (trabalhos[0].Id, trabalhos[1].Id);
    }

    // Como o processador: reserva, reivindica com o retrato e mantém a vaga da conta do escolhido; o resto volta.
    private static async Task<(TrabalhoReivindicado? Trabalho, IDisposable? Vaga)> ReivindicarJustoAsync(IServiceProvider provider,
        ControleDeContas contas, IdentidadeDoProcessador eu)
    {
        using var reserva = contas.ReservarParaReivindicacao();
        var trabalho = await FilaAsync(provider, f => f.ReivindicarAsync(eu, Lease, reserva.Retrato));
        return (trabalho, trabalho?.Conta is { } conta ? reserva.Manter(conta, trabalho.Projeto!) : null);
    }

    private static Task ConcluirAsync(IServiceProvider provider, TrabalhoReivindicado trabalho) =>
        FilaAsync(provider, async f =>
        {
            await f.GravarComPosseAsync(trabalho.Posse, null, EstadoDoTrabalho.Concluido);
            return true;
        });

    // Execução raiz com uma etapa de turno de agente na conta pedida (ou sem sessão: aprovação humana), no projeto do alias; com
    // autorização, a raiz vira Issue da esteira (contínuo). A conta vem só da versão do agente da etapa, como no roteiro: o agente
    // gravado na etapa fica nulo (ou outro, com agenteDaEtapa), para a consulta não poder ignorar o driver da versão. criado_em
    // explícito e já disponível: o minuto conta a partir de 100 minutos antes do relógio do teste, ou o instante dado.
    // Com prioridade, o evento de criação da execução a guarda como a esteira grava (#500, AD-166); raizCriadaEm: a execução foi
    // admitida antes do trabalho (passo seguinte).
    private static async Task<Guid> TrabalhoAsync(IServiceProvider provider, AgentKind? conta, string alias, int minuto,
        Guid? autorizacao = null, int issue = 0, DateTimeOffset? criadoEm = null, AgentKind? agenteDaEtapa = null, int? prioridade = null,
        DateTimeOffset? raizCriadaEm = null)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var fila = s.GetRequiredService<IFilaDeTrabalho>();
        var quando = criadoEm ?? Inicio.AddMinutes(minuto - 100);
        var numero = await s.GetRequiredService<IExecucaoRepository>().ReservarNumeroAsync();
        var execucao = new Execucao(numero, TipoDeExecucao.Avulsa, AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono,
            $$"""{"modo":"Repository","alias":"{{alias}}"}""", null, raizCriadaEm ?? quando);
        var etapa = conta is null
            ? new EtapaDaExecucao(execucao, 1, TipoDeEtapa.AprovacaoHumana, false, PoliticaDeRetomada.Automatica, quando)
            : new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, quando, agenteDaEtapa);
        var trabalho = TrabalhoDaFila.AvancarExecucao(execucao, etapa, $"justa:{Guid.NewGuid()}", quando);
        await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
        await s.GetRequiredService<IEtapaDaExecucaoRepository>().AdicionarAsync(etapa);
        if (prioridade is { } p)
            await s.GetRequiredService<IEventoDeOrquestracaoRepository>().AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao,
                TipoDeEventoDeOrquestracao.ExecucaoCriada, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string?>
                {
                    ["tipo"] = execucao.Tipo.ToString(), [PrioridadeDaIssue.Chave] = PrioridadeDaIssue.Formatar(p)
                }), raizCriadaEm ?? quando));
        await fila.EnfileirarAsync(trabalho);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        if (conta is { } driver)
        {
            // Papel e versão andam juntos na etapa (ck_etapas_da_execucao_passo_do_roteiro).
            var versao = await VersaoAsync(s, driver, quando);
            await s.GetRequiredService<OrquestracaoDbContext>().Database.ExecuteSqlAsync(
                $"UPDATE orquestracao.etapas_da_execucao SET id_versao_do_agente = {versao.Id}, papel = 'implementador' WHERE id = {etapa.Id}");
        }
        if (autorizacao is { } id)
        {
            await s.GetRequiredService<IIssueDaEsteiraRepository>().AdicionarAsync(new IssueDaEsteira(
                (await s.GetRequiredService<IAutorizacaoPreviaRepository>().ObterPorIdAsync(id))!, execucao, issue, quando));
            await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        }
        return trabalho.Id;
    }

    // Passo seguinte de uma execução já gravada: um trabalho novo, enfileirado noutra unidade de trabalho, como o processador faz.
    private static async Task<Guid> PassoSeguinteAsync(IServiceProvider provider, Guid idExecucao, DateTimeOffset quando)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var execucao = (await s.GetRequiredService<IExecucaoRepository>().ObterPorIdAsync(idExecucao))!;
        var etapa = new EtapaDaExecucao(execucao, 2, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, quando,
            AgentKind.Claude);
        var trabalho = TrabalhoDaFila.AvancarExecucao(execucao, etapa, $"seguinte:{Guid.NewGuid()}", quando);
        await s.GetRequiredService<IEtapaDaExecucaoRepository>().AdicionarAsync(etapa);
        await s.GetRequiredService<IFilaDeTrabalho>().EnfileirarAsync(trabalho);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return trabalho.Id;
    }

    // Tarefa avulsa (/tarefa) pela montagem real: a execução guarda a versão; a etapa, o driver dela, sem versão própria.
    private static async Task<Guid> TarefaAsync(IServiceProvider provider, AgentKind driver, string alias, int minuto)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var fila = s.GetRequiredService<IFilaDeTrabalho>();
        var quando = Inicio.AddMinutes(minuto - 100);
        var versao = await VersaoAsync(s, driver, quando);
        var plano = MontagemDaTarefa.Montar("dev", new VersaoDoAgenteDto
            {
                Id = versao.Id, IdAgente = versao.IdAgente, Numero = versao.Numero, Configuracao = versao.Configuracao
            },
            Dante.Application.Contextos.JobExecutionContext.Repository(alias, $"/repos/{alias.TrimStart('@')}"), "leia");
        var (execucao, etapas) = MontagemDaTarefa.CriarExecucao(plano,
            await s.GetRequiredService<IExecucaoRepository>().ReservarNumeroAsync(), AprovacaoDeAcaoDominioTests.Canal,
            AprovacaoDeAcaoDominioTests.Dono, quando, ConfinamentoDeEscrita.Padrao);
        var trabalho = TrabalhoDaFila.AvancarExecucao(execucao, etapas[0], $"tarefa:{Guid.NewGuid()}", quando);
        await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
        foreach (var etapa in etapas) await s.GetRequiredService<IEtapaDaExecucaoRepository>().AdicionarAsync(etapa);
        await fila.EnfileirarAsync(trabalho);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return trabalho.Id;
    }

    private static async Task<VersaoDoAgente> VersaoAsync(IServiceProvider s, AgentKind driver, DateTimeOffset quando)
    {
        var agente = new Agente($"dev-{Guid.NewGuid():N}"[..20], null, null, AprovacaoDeAcaoDominioTests.Dono, quando);
        var versao = agente.NovaVersao(new ConfiguracaoDoAgente(driver, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            repositorios: ["*"]), AprovacaoDeAcaoDominioTests.Dono, quando);
        await s.GetRequiredService<IAgenteRepository>().AdicionarAsync(agente);
        await s.GetRequiredService<IVersaoDoAgenteRepository>().AdicionarAsync(versao);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return versao;
    }

    // Por padrão, a autorização nasce no relógio fixo do teste; quem roda com o relógio real passa o próprio instante, para a
    // validade de sete dias não vencer com a data de hoje.
    private static async Task<Guid> AutorizarAsync(IServiceProvider provider, int paralelismo = 2, DateTimeOffset? criadaEm = null)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var quando = criadaEm ?? Inicio.AddHours(-3);
        var nova = AutorizacaoPreviaDominioTests.Nova(canal: AprovacaoDeAcaoDominioTests.Canal, dono: AprovacaoDeAcaoDominioTests.Dono,
            quando: quando, paralelismo: paralelismo);
        await s.GetRequiredService<IAutorizacaoPreviaRepository>().AdicionarAsync(nova);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        nova.Confirmar(AprovacaoDeAcaoDominioTests.Canal, AprovacaoDeAcaoDominioTests.Dono, nova.Hash, quando);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return nova.Id;
    }

    private static async Task<Dictionary<Guid, string>> ProjetosPorExecucaoAsync(Banco banco, Dictionary<Guid, string> porTrabalho)
    {
        var porExecucao = new Dictionary<Guid, string>();
        foreach (var (trabalho, projeto) in porTrabalho)
            porExecucao[await Escalar<Guid>(banco, $"SELECT id_execucao FROM orquestracao.trabalhos_da_fila WHERE id = '{trabalho}'")] = projeto;
        return porExecucao;
    }

    private static Task<Guid> IdDaExecucaoAsync(Banco banco, Guid trabalho) =>
        Escalar<Guid>(banco, $"SELECT id_execucao FROM orquestracao.trabalhos_da_fila WHERE id = '{trabalho}'");

    private static async Task Executar(Banco banco, string sql)
    {
        await using var conexao = new Npgsql.NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new Npgsql.NpgsqlCommand(sql, conexao);
        await comando.ExecuteNonQueryAsync();
    }

    private static async Task<T> Escalar<T>(Banco banco, string sql)
    {
        await using var conexao = new Npgsql.NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new Npgsql.NpgsqlCommand(sql, conexao);
        return (T)(await comando.ExecuteScalarAsync())!;
    }

    private static int Ativas(ControleDeContas contas, AgentKind conta) =>
        contas.Situacao().Single(c => c.Conta == conta).SessoesAtivas;

    private sealed class SemCota : IUsageQuotaReader
    {
        public Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default) =>
            throw new UsageQueryException(UsageQueryFailure.Timeout, "sem leitura");
    }
}
