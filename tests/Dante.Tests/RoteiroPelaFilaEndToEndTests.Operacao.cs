using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.Supervisao;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using Dante.Worker.Supervisao;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using EstadoDaExecucao = Dante.Domain.Execucoes.EstadoDaExecucao;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #480 (AD-154) de ponta a ponta: uma operação confirmada uma vez trabalha o projeto inteiro, com a fila no GitHub.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    [PostgreSqlFact]
    public async Task OperacaoNaoVenceNemEsgotaEAssumeIssueCriadaDepois()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        Pronta(e, 7);
        var operacao = await OperarAsync(e);
        Assert.Equal((null, null, true), (operacao.ValidaAte, operacao.MaximoDeIssues, operacao.Vigente));
        await EntregarUmaAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);

        // Um ano depois continua em vigor.
        e.Ledger.Fixar(DateTimeOffset.UtcNow.AddYears(1));
        Assert.True((await e.AutorizacoesAsync(s => s.ListarAsync(DonoDaEsteira))).Single().Vigente);
        e.Ledger.Soltar();
        // Depois de mais de cem entregas, uma Issue que não existia e só tem status:ready, aplicada por quem pode.
        await EntregarNoBancoAsync(e, banco, operacao.Id, 101);
        Pronta(e, 4321);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Any(i => i.Issue == 4321));
        // A consulta não cresce com a operação: as em curso, as 50 últimas e a entregue cuja PR segue aberta em revisão humana,
        // com o sinal do CI (#497, AD-163), que fica fora do corte do histórico até o merge.
        await e.LerCiAsync();
        var listadas = await e.IssuesAsync(operacao.Id);
        Assert.Equal((52, 103L), (listadas.Count, await Escalar(banco, "SELECT count(*) FROM orquestracao.issues_da_esteira")));
        var emRevisao = Assert.Single(listadas, i => i.Issue == 7);
        Assert.Equal((EstadoDaIssueDaEsteira.Entregue, Dante.Application.Esteira.SinalDoCi.Verde), (emRevisao.Estado, emRevisao.Ci?.Sinal));
        // Mesclada a PR, a #7 é história e o corte volta a valer: as em curso e as 50 últimas.
        var pr = Assert.Single(e.GitHub.Prs);
        e.GitHub.Prs[0] = pr with { Estado = "merged" };
        await e.LerCiAsync();
        listadas = await e.IssuesAsync(operacao.Id);
        Assert.Equal(51, listadas.Count);
        Assert.DoesNotContain(listadas, i => i.Issue == 7);

        // status:ready de outra pessoa não põe ninguém na fila.
        Pronta(e, 5).Eventos = new(GitHubSimulado.Evento(3, "labeled", "status:ready", 4242));
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.DoesNotContain(await e.IssuesAsync(operacao.Id), i => i.Issue == 5);
        Assert.DoesNotContain(e.GitHub.Escritas, w => w.Caminho.Contains("merge"));
        Assert.Equal(2L, await Escalar(banco, "SELECT count(*) FROM orquestracao.eventos_da_autorizacao WHERE autor = 'telegram:123'"));
    }

    [PostgreSqlFact]
    public async Task ReduzirACapacidadeNaoCancelaNadaESoSeguraOsProximosDespachos()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        foreach (var n in new[] { 7, 8, 9 }) Pronta(e, n);
        var operacao = await OperarAsync(e, demandas: 2, sessoes: 2);
        await e.AteAsync(() => e.Implementando().Length == 2);
        var emCurso = e.Implementando();

        var menor = await e.AutorizacoesAsync(s => s.AlterarCapacidadeAsync(DonoDaEsteira, operacao.Id, 1, 1));
        Assert.Equal((1, 1, operacao.Hash), (menor!.Paralelismo, menor.Sessoes, menor.Hash));
        // Trocar a configuração com mais em curso do que cabe também é aceito, e leva tudo na mesma execução.
        var trocada = await OperarAsync(e, demandas: 1, sessoes: 1);
        Assert.Equal(operacao.Id, trocada.Substitui);
        Assert.Equal([7, 8], trocada.IssuesAssumidas.Where(i => i.Estado == EstadoDaIssueDaEsteira.EmAndamento).Select(i => i.Issue).Order());
        for (var i = 0; i < 4; i++) await e.VoltaAsync();
        Assert.All(emCurso, d => Assert.False(d.Disposed));
        Assert.Contains("a capacidade é 1", e.Servico.Selecoes.Single().Motivo);
        Assert.Contains("status:ready", e.GitHub.Issues[9].Labels);

        // Com o limite em 1 e duas sessões abertas, acabar uma não abre outra: o revisor dela espera a segunda terminar.
        await ImplementarAsync(e, emCurso[0]);
        for (var i = 0; i < 4; i++) await e.VoltaAsync();
        Assert.Empty(e.Revisando());
        Assert.False(emCurso[1].Disposed);
        await ImplementarAsync(e, emCurso[1]);
        // Uma entregue ainda não abre lugar para a #9; as duas, sim.
        for (var entregues = 1; entregues <= 2; entregues++)
        {
            Assert.DoesNotContain(await e.IssuesAsync(trocada.Id), i => i.Issue == 9);
            await e.RevisarAsync("aprovado", "ok");
            await e.AteAsync(async () => (await e.IssuesAsync(trocada.Id)).Count(i => i.Estado == EstadoDaIssueDaEsteira.Entregue) == entregues);
        }
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal(9, Assert.Single(await e.IssuesAsync(trocada.Id), i => i.Estado == EstadoDaIssueDaEsteira.EmAndamento).Issue);
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.eventos_da_autorizacao WHERE tipo = 5 AND " +
            "detalhe = '2 demanda(s), 2 sessão(ões) → 1 demanda(s), 1 sessão(ões)'"));
    }

    // Duas demandas em andamento com uma sessão: a segunda é assumida e espera, sem falhar nem gastar tentativa.
    [PostgreSqlFact]
    public async Task SessoesDoProjetoLimitamAgentesSemLimitarDemandas()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        Pronta(e, 7);
        Pronta(e, 8);
        var operacao = await OperarAsync(e, demandas: 2, sessoes: 1);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Any(i => i.Motivo?.Contains("o limite do projeto é 1") == true));
        Assert.Equal(2, (await e.IssuesAsync(operacao.Id)).Count(i => i.Estado == EstadoDaIssueDaEsteira.EmAndamento));
        Assert.Single(e.Implementando());
        await e.AutorizacoesAsync(s => s.AlterarCapacidadeAsync(DonoDaEsteira, operacao.Id, 2, 2));
        await e.AteAsync(() => e.Implementando().Length == 2);
    }

    // #498 (AD-164) com AD-154: a sessão de correção pela validação readmite pelo limite de sessões vigente, não pelo da primeira admissão.
    // Reduzido de 2 para 1 enquanto o host valida a #7, e com a #8 implementando, a correção da #7 espera em vez de abrir a segunda
    // sessão do projeto; abre quando a #8 encerra a dela.
    [PostgreSqlFact]
    public async Task CorrecaoPelaValidacaoRespeitaOLimiteDoProjetoReduzidoDuranteAValidacao()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        Pronta(e, 7);
        var operacao = await OperarAsync(e, demandas: 2, sessoes: 2);
        await e.AteAsync(() => e.Implementando().Length == 1);
        var sete = e.Implementando().Single();
        var segura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        e.Validacao.Segurar = segura;
        e.Validacao.Situacao = SituacaoDaValidacao.Reprovada;
        await ImplementarAsync(e, sete);
        await e.AteAsync(() => e.Validacao.Chamadas == 1);

        await e.AutorizacoesAsync(s => s.AlterarCapacidadeAsync(DonoDaEsteira, operacao.Id, 2, 1));
        Pronta(e, 8);
        await e.AteAsync(() => e.Implementando().Length == 1);
        var oito = e.Implementando().Single();
        e.Validacao.Segurar = null;
        segura.SetResult();

        // Reprovada a #7, a correção espera a vaga do projeto: a conta Claude tem outra livre, mas o limite vigente é 1.
        Assert.Contains("o limite do projeto é 1", await e.A.MensagemAsync(m => m.Contains("espera vaga")));
        await Task.Delay(500);
        Assert.DoesNotContain(e.A.Drivers.Created, d => d.Calls.Any(c => c.StartsWith("turn:O build e os testes")));
        Assert.False(oito.Disposed);

        e.Validacao.Situacao = SituacaoDaValidacao.Aprovada;
        await ImplementarAsync(e, oito);
        var correcao = await e.A.DriverAsync(c => c.StartsWith("turn:O build e os testes"));
        Assert.Equal(sete.StartOptions!.WorkingDirectory, correcao.StartOptions!.WorkingDirectory);
    }

    // A transição pedida: a autorização com lista e prazo, com trabalho em curso, vira operação permanente sem perder nada.
    [PostgreSqlFact]
    public async Task AutorizacaoComPrazoViraOperacaoLevandoOQueEstaEmCursoMesmoComOutraPolitica()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.SegurarEncaminhamento(7);
        e.Issue(7, "Espera o dono");
        var antiga = await e.AutorizarAsync(paralelismo: 2, maximo: 3);
        await EntregarUmaAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(antiga)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        e.Issue(8, "Em andamento");
        e.Issue(9, "Em andamento");
        await e.AteAsync(() => e.Implementando().Length == 2);
        var sessoes = e.Implementando();
        var antes = (await e.IssuesAsync(antiga)).OrderBy(i => i.Issue).Select(i => (i.Issue, i.Execucao, i.Estado, i.PullRequest)).ToArray();

        e.Politica(versao: 2, labelPorIssue: false);
        var operacao = await OperarAsync(e, demandas: 1, sessoes: 1);
        Assert.Equal(antiga, operacao.Substitui);
        Assert.Equal(EstadoDaAutorizacaoPrevia.Revogada, await EstadoAsync(e, antiga));
        Assert.Equal(antes, operacao.IssuesAssumidas.OrderBy(i => i.Issue).Select(i => (i.Issue, i.Execucao, i.Estado, i.PullRequest)));
        Assert.All(sessoes, d => Assert.False(d.Disposed));

        e.LiberarEncaminhamento(7);
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, antes[0].Execucao!));
        foreach (var sessao in sessoes) await ImplementarAsync(e, sessao);
        foreach (var _ in sessoes) await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).All(i => i.Estado == EstadoDaIssueDaEsteira.Entregue));
        Assert.Equal((3, 3L), (e.GitHub.Prs.Count, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes")));
    }

    [PostgreSqlFact]
    public async Task IssueEncerradaVoltaQuandoUmaPessoaADevolveAFilaENuncaSozinha()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        Pronta(e, 7);
        var operacao = await OperarAsync(e);
        await e.AteAsync(() => e.Implementando().Length == 1);
        e.Implementando().Single().Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "erro que ninguém conhece"));
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.Encerrada);

        // Com a label antiga de volta, sem aplicação nova no histórico, continua fora.
        var issue = e.GitHub.Issues[7];
        issue.Labels.RemoveAll(l => l.StartsWith("status:"));
        issue.Labels.Add("status:ready");
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Contains("reaplique status:ready para voltarem): #7", e.Servico.Selecoes.Single().Motivo);
        Assert.Single(await e.IssuesAsync(operacao.Id));

        Reaplicar(issue);
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal("1,2", await TextoDoBancoAsync(banco, "SELECT string_agg(tentativa::text, ',' ORDER BY tentativa) FROM orquestracao.issues_da_esteira"));
        // Devolvida de novo no meio do trabalho: uma vez de cada vez.
        Reaplicar(issue);
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Equal(2L, await Escalar(banco, "SELECT count(*) FROM orquestracao.issues_da_esteira"));
    }

    // Parada à espera de uma pessoa, e a pessoa cancela: a Issue sai do caminho e pode voltar pelo GitHub.
    [PostgreSqlFact]
    public async Task ExecucaoCanceladaLiberaAIssueParadaParaVoltarAFila()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        Pronta(e, 7);
        var operacao = await OperarAsync(e);
        await e.AteAsync(() => e.Implementando().Length == 1);
        var codigo = (await e.IssuesAsync(operacao.Id)).Single().Execucao!;
        await Executar(banco, "UPDATE orquestracao.issues_da_esteira SET estado = 2, motivo = 'espera você'");
        await CancelarAsync(e, codigo);
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.Encerrada);
        e.GitHub.Issues[7].Labels.RemoveAll(l => l.StartsWith("status:"));
        Reaplicar(e.GitHub.Issues[7]);
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal((long)EstadoDaExecucao.Cancelada, await Escalar(banco, $"SELECT estado::bigint FROM orquestracao.execucoes WHERE numero = {codigo[1..]}"));
    }

    [PostgreSqlFact]
    public async Task BancoProtegeAOperacaoEOsEventosEPausaSeguraTudo()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        var comPrazo = await e.AutorizarAsync();
        var operacao = await OperarAsync(e);
        async Task RecusaAsync(string sql, string estado = PostgresErrorCodes.RestrictViolation) =>
            Assert.Equal(estado, (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);
        const string Tabela = "UPDATE orquestracao.autorizacoes_previas SET ";
        await RecusaAsync($"{Tabela} paralelismo = 2 WHERE id = '{comPrazo}'");
        await RecusaAsync($"{Tabela} valida_ate = NULL, maximo_de_issues = NULL WHERE id = '{comPrazo}'");
        await RecusaAsync($"{Tabela} acoes = acoes[1:1] WHERE id = '{operacao.Id}'");
        await RecusaAsync($"{Tabela} valida_ate = now() WHERE id = '{operacao.Id}'");
        await RecusaAsync($"{Tabela} paralelismo = 3, estado = 2 WHERE id = '{operacao.Id}'");
        await RecusaAsync($"{Tabela} paralelismo = 17 WHERE id = '{operacao.Id}'", PostgresErrorCodes.CheckViolation);
        await RecusaAsync($"{Tabela} sessoes = NULL WHERE id = '{operacao.Id}'", PostgresErrorCodes.CheckViolation);
        await RecusaAsync("UPDATE orquestracao.eventos_da_autorizacao SET autor = 'outro'");
        await RecusaAsync("DELETE FROM orquestracao.eventos_da_autorizacao");
        // De outro dono, a operação não existe.
        Assert.Null(await e.AutorizacoesAsync(s => s.AlterarCapacidadeAsync(new("telegram", 999), operacao.Id, 1, 1)));

        await e.AutorizacoesAsync(s => s.PausarAsync(DonoDaEsteira, operacao.Id, null));
        Pronta(e, 7);
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Empty(await e.IssuesAsync(operacao.Id));
        await e.AutorizacoesAsync(s => s.RetomarAsync(DonoDaEsteira, operacao.Id));
        await e.AteAsync(() => e.Implementando().Length == 1);
        await e.AutorizacoesAsync(s => s.RevogarAsync(DonoDaEsteira, operacao.Id, "fim"));
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        Assert.Equal("0,1,2,3,4", await TextoDoBancoAsync(banco, "SELECT string_agg(tipo::text, ',' ORDER BY quando, tipo) FROM orquestracao.eventos_da_autorizacao " +
            $"WHERE id_autorizacao = '{operacao.Id}'"));
    }

    // Revisão da PR 482: a pausa e a revogação valem também para o passo que já está na fila.
    [PostgreSqlFact]
    public async Task PausaERevogacaoDaOperacaoSeguramOProximoPassoSemGastarTentativa()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco, rodadas: 2);
        e.Politica(labelPorIssue: false);
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        Pronta(e, 7);
        var operacao = await OperarAsync(e, demandas: 2);
        // A volta torna disponível agora o trabalho devolvido, e o processador o reivindica de imediato: girando a esteira a cada
        // conferência, numa máquina lenta a leitura cai sempre no trabalho reivindicado. Devolvido para depois (a espera pela
        // autorização), ele fica pendente sem volta nenhuma; só enquanto não há devolvido a esteira gira.
        async Task AteDevolvidoAsync(Func<Task<bool>> condicao)
        {
            var limite = DateTime.UtcNow.AddSeconds(40);
            while (!await condicao())
            {
                if (DateTime.UtcNow > limite)
                    throw new TimeoutException("Trabalho não foi segurado: " + await TextoDoBancoAsync(banco,
                        "SELECT string_agg(estado || ':' || tentativas || ':' || coalesce(ultimo_erro, '-'), '; ') FROM orquestracao.trabalhos_da_fila"));
                if (await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE estado = 0 AND disponivel_em > now()") == 0)
                    await e.VoltaAsync();
                await Task.Delay(50);
            }
        }
        async Task SeguradoAsync(string motivo)
        {
            await AteDevolvidoAsync(async () => (await TextoDoBancoAsync(banco, "SELECT ultimo_erro FROM orquestracao.trabalhos_da_fila WHERE estado = 0"))?.Contains(motivo) == true);
            var criadas = e.A.Drivers.Created.Count;
            for (var i = 0; i < 6; i++) await e.VoltaAsync();
            Assert.Equal(criadas, e.A.Drivers.Created.Count);
            // Devolvido sem contar; reivindicado agora mesmo, ainda mostraria a tentativa desta volta.
            await AteDevolvidoAsync(async () => await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE estado = 0 AND tentativas = 0") == 1);
            Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE tentativas > 1"));
        }

        await e.AteAsync(() => e.Implementando().Length == 1);
        var claude = e.Implementando().Single();
        await e.AutorizacoesAsync(s => s.PausarAsync(DonoDaEsteira, operacao.Id, null));
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.False(claude.Disposed);
        await ImplementarAsync(e, claude);
        await SeguradoAsync("pausada");

        await e.AutorizacoesAsync(s => s.RetomarAsync(DonoDaEsteira, operacao.Id));
        await e.AteAsync(() => e.Revisando().Length == 1);
        await e.AutorizacoesAsync(s => s.PausarAsync(DonoDaEsteira, operacao.Id, null));
        await e.RevisarAsync("requer_correcoes", "troque o texto");
        await SeguradoAsync("pausada");
        await e.AutorizacoesAsync(s => s.RevogarAsync(DonoDaEsteira, operacao.Id, null));
        await SeguradoAsync("revogada");
        await e.AteAsync(async () => (await e.IssuesAsync(operacao.Id)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);

        // Outra operação assume: a correção que esperava começa na mesma execução e worktree.
        var nova = await OperarAsync(e);
        await e.EscreverAsync("turn:Rodada de correção", "corrigido\n");
        Assert.Equal(claude.StartOptions!.WorkingDirectory, e.A.Drivers.Created.Last(d => d.Calls.Any(c => c.StartsWith("turn:Rodada de correção"))).StartOptions!.WorkingDirectory);
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => (await e.IssuesAsync(nova.Id)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Equal((1, 1L), (e.GitHub.Prs.Count, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes")));
    }

    // Revisão da PR 482: revogar, confirmar outra operação e seguir de onde parou, sem reativar a antiga nem repetir efeito.
    [PostgreSqlFact]
    public async Task NovaOperacaoAssumeOQueParouSobAutorizacaoRevogada()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        Pronta(e, 7);
        var antiga = await OperarAsync(e);
        await e.AteAsync(() => e.Implementando().Length == 1);
        // Uma PR aprovada pela antiga e ainda não executada.
        var aprovada = await PrAprovadaAsync(e, antiga.Id);
        await e.AutorizacoesAsync(s => s.RevogarAsync(DonoDaEsteira, antiga.Id, null));
        await e.AteAsync(async () => (await e.IssuesAsync(antiga.Id)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        await ImplementarAsync(e, e.Implementando().Single());

        var proposta = await ProporOperacaoAsync(e);
        Assert.Equal((null, 7), (proposta.Substitui, Assert.Single(proposta.Recebe).Issue));
        Assert.Empty(proposta.IssuesAssumidas);
        // Em execução pela antiga, o efeito pode estar acontecendo: a confirmação espera.
        await SemTriggersAsync(banco, $"UPDATE orquestracao.aprovacoes_de_acao SET estado = 5, iniciada_em = now() WHERE id = '{aprovada}'");
        Assert.Contains("está em execução", (await TrocaRecusadaAsync(e, proposta)).Message);
        await SemTriggersAsync(banco, $"UPDATE orquestracao.aprovacoes_de_acao SET estado = 1, iniciada_em = NULL WHERE id = '{aprovada}'");

        var nova = await ConfirmarAsync(e, proposta);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, Assert.Single(nova.IssuesAssumidas).Estado);
        Assert.Equal(EstadoDaAutorizacaoPrevia.Revogada, await EstadoAsync(e, antiga.Id));
        Assert.Equal((long)EstadoDaAprovacaoDeAcao.Cancelada, await Escalar(banco, $"SELECT estado::bigint FROM orquestracao.aprovacoes_de_acao WHERE id = '{aprovada}'"));
        Assert.Contains("#7 de " + antiga.HashCurto, await TextoDoBancoAsync(banco, $"SELECT detalhe FROM orquestracao.eventos_da_autorizacao WHERE tipo = 1 AND id_autorizacao = '{nova.Id}'"));

        // Segunda revogação, agora com a execução concluída e a PR aberta, ainda não encaminhada (o provedor não responde a leitura
        // dela). O CI não conta (#497, AD-163).
        e.SegurarLeituraDaPr();
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, (await e.IssuesAsync(nova.Id)).Single().Estado);
        await e.AutorizacoesAsync(s => s.RevogarAsync(DonoDaEsteira, nova.Id, null));
        await e.AteAsync(async () => (await e.IssuesAsync(nova.Id)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        e.GitHub.Normalizar();
        var terceira = await OperarAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(terceira.Id)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Single(e.GitHub.Prs);
        Assert.Equal((1L, 1L), (await Escalar(banco, Publicacoes()), await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes")));
        Assert.Single(e.GitHub.Issues[7].Comentarios, c => c.ToString().Contains("reivindicada"));
    }

    // Parou por outro motivo: a operação nova a assume sem decidir por ninguém, e a pessoa a devolve pelo GitHub depois de fechar a PR.
    [PostgreSqlFact]
    public async Task ParadaPorOutroMotivoContinuaEsperandoESoRecomecaSemPrAberta()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Politica(labelPorIssue: false);
        e.SegurarEncaminhamento(7);
        Pronta(e, 7);
        var antiga = await OperarAsync(e);
        await EntregarUmaAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(antiga.Id)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        await e.AutorizacoesAsync(s => s.RevogarAsync(DonoDaEsteira, antiga.Id, null));
        var nova = await OperarAsync(e);
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        var parada = Assert.Single(await e.IssuesAsync(nova.Id));
        Assert.Equal(EstadoDaIssueDaEsteira.AguardandoPessoa, parada.Estado);
        Assert.Contains("status:in-progress", parada.Motivo);

        Reaplicar(e.GitHub.Issues[7]);
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Single(await e.IssuesAsync(nova.Id));
        e.GitHub.Prs[0] = e.GitHub.Prs[0] with { Estado = "closed" };
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal("3,0", await TextoDoBancoAsync(banco, "SELECT string_agg(estado::text, ',' ORDER BY tentativa) FROM orquestracao.issues_da_esteira"));
    }

    [PostgreSqlFact]
    public async Task ComandosDaOperacaoPropoemConfirmamEMudamACapacidade()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        var comandos = new ComandosDaSupervisao(e.A.Escopos, e.A.Executor, e.A.Jobs, e.A.Sinal);
        async Task<JsonElement> Ok(params string[] args)
        {
            var resposta = await comandos.AtenderAsync(990, new PedidoDaSupervisao(ProtocoloDaSupervisao.Versao, args), CancellationToken.None);
            Assert.True(resposta.Codigo == 0, resposta.Erro);
            return JsonSerializer.SerializeToElement(resposta.Dados);
        }
        var proposta = await Ok("operacao-propor", "@first", "eng", "4", "2", "todas");
        var id = proposta.GetProperty("id").GetString()!;
        Assert.Equal("Ativa", (await Ok("autorizacao-confirmar", id, proposta.GetProperty("hash").GetString()!)).GetProperty("estado").ToString());
        var depois = await Ok("operacao-capacidade", id, "2", "1");
        Assert.Equal((2, 1, true), (depois.GetProperty("paralelismo").GetInt32(), depois.GetProperty("sessoes").GetInt32(),
            depois.GetProperty("ehPermanente").GetBoolean()));
    }

    private static GitHubSimulado.IssueSimulada Pronta(EsteiraDeTeste e, int numero)
    {
        var issue = e.Issue(numero, "Pronta");
        issue.Labels.Remove("esteira:autorizada");
        issue.Eventos = new(GitHubSimulado.Evento(3, "labeled", "status:ready", GitHubSimulado.Autorizador));
        return issue;
    }

    // O dono aplica status:ready agora, no GitHub.
    private static void Reaplicar(GitHubSimulado.IssueSimulada issue)
    {
        if (!issue.Labels.Contains("status:ready"))
        {
            issue.Labels.RemoveAll(l => l.StartsWith("status:"));
            issue.Labels.Add("status:ready");
        }
        var minuto = (long)(DateTimeOffset.UtcNow - new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero)).TotalMinutes + 2;
        issue.Eventos.Add(GitHubSimulado.Evento(minuto + issue.Eventos.Count, "labeled", "status:ready", GitHubSimulado.Autorizador));
    }

    private static async Task<AutorizacaoPreviaDto> OperarAsync(EsteiraDeTeste e, int demandas = 1, int sessoes = 1) =>
        await ConfirmarAsync(e, await ProporOperacaoAsync(e, demandas, sessoes));

    private static Task<AutorizacaoPreviaDto> ProporOperacaoAsync(EsteiraDeTeste e, int demandas = 1, int sessoes = 1) =>
        e.AutorizacoesAsync(s => s.ProporOperacaoAsync(DonoDaEsteira,
            new NovaOperacaoDto("@first", ["eng"], AutorizacaoPrevia.AcoesAutorizaveis, demandas, sessoes)));

    private static Task SemTriggersAsync(Banco banco, string sql) =>
        Executar(banco, $"SET session_replication_role = replica; {sql}; SET session_replication_role = DEFAULT");

    // Implementa, revisa e aprova uma Issue; CI e encaminhamento ficam com a esteira.
    private static async Task EntregarUmaAsync(EsteiraDeTeste e)
    {
        await e.AteAsync(() => e.Implementando().Length == 1);
        await ImplementarAsync(e, e.Implementando().Single());
        await e.RevisarAsync("aprovado", "ok");
    }

    private static async Task ImplementarAsync(EsteiraDeTeste e, FakeSessionDriver sessao)
    {
        File.WriteAllText(Path.Combine(sessao.StartOptions!.WorkingDirectory, "a.txt"), Guid.NewGuid().ToString());
        Concluir(sessao, "Feito.");
        await e.AteAsync(() => sessao.Disposed);
    }

    private static async Task EntregarNoBancoAsync(EsteiraDeTeste e, Banco banco, Guid operacao, int quantas)
    {
        await using var escopo = e.A.Provider.CreateAsyncScope();
        for (var n = 1000; n < 1000 + quantas; n++)
        {
            var execucao = new Execucao(n, TipoDeExecucao.Avulsa, DonoDaEsteira.Canal, DonoDaEsteira.IdDoUsuario, "{}", null, DateTimeOffset.UtcNow);
            await escopo.ServiceProvider.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
            await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
            await Executar(banco, "INSERT INTO orquestracao.issues_da_esteira (id, id_autorizacao, id_execucao, alias, issue, estado, criada_em, atualizada_em) " +
                $"VALUES (gen_random_uuid(), '{operacao}', '{execucao.Id}', '@first', {n}, 0, now(), now()); " +
                $"UPDATE orquestracao.issues_da_esteira SET estado = 1 WHERE issue = {n}");
        }
    }

    private static async Task<string?> TextoDoBancoAsync(Banco banco, string sql)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexao);
        return await comando.ExecuteScalarAsync() as string;
    }
}
