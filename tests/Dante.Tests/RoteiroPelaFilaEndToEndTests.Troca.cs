using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.Supervisao;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using Dante.Worker.Supervisao;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using EstadoDaExecucao = Dante.Domain.Execucoes.EstadoDaExecucao;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #452 (AD-143) de ponta a ponta: uma autorização substitui a outra com a fila andando. O que estava em curso segue na mesma execução e
// worktree; o que o dono manda refazer recomeça do zero; o resto não muda.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    [PostgreSqlFact]
    public async Task TrocaSegueComOQueEstaEmCursoERefazDoZeroSoOQueFoiListado()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Segue");
        e.Issue(8, "Será refeita");
        var antiga = await e.AutorizarAsync(paralelismo: 2, maximo: 2);
        await e.AteAsync(() => e.Implementando().Length == 2);
        var sete = e.Implementando().Single(d => d.Calls.Any(c => c.Contains("#7")));
        var oito = e.Implementando().Single(d => d != sete);
        var pastaDoOito = oito.StartOptions!.WorkingDirectory;
        File.WriteAllText(Path.Combine(pastaDoOito, "parcial.txt"), "caminho abandonado\n");

        // Refazer exige que a execução antiga tenha acabado: a troca não cancela nada por conta própria.
        e.Issue(9, "Nova");
        var proposta = await ProporTrocaAsync(e, antiga, [7, 8, 9], refazer: [8]);
        Assert.Contains("cancele E", (await TrocaRecusadaAsync(e, proposta)).Message);
        Assert.Equal(EstadoDaAutorizacaoPrevia.Ativa, await EstadoAsync(e, antiga));
        await CancelarAsync(e, Path.GetFileName(pastaDoOito));
        await e.AteAsync(() => oito.Disposed);
        await e.AteAsync(async () => await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes WHERE estado = " +
            (int)EstadoDaExecucao.Cancelada) == 1);
        e.GitHub.Issues[8].Labels.Remove("status:in-progress");
        e.GitHub.Issues[8].Labels.Add("status:ready");
        var nova = await ConfirmarAsync(e, proposta);

        Assert.Equal(EstadoDaAutorizacaoPrevia.Revogada, await EstadoAsync(e, antiga));
        Assert.Equal((antiga, 8), (nova.Substitui, nova.Refazer.Single()));
        var seguiu = Assert.Single(nova.IssuesAssumidas);
        Assert.Equal((7, EstadoDaIssueDaEsteira.EmAndamento, Path.GetFileName(sete.StartOptions!.WorkingDirectory)),
            (seguiu.Issue, seguiu.Estado, seguiu.Execucao));
        Assert.False(sete.Disposed);

        // A #8 volta à fila antes da #9, em outra execução e worktree, da ponta atual; a antiga continua no disco.
        await e.AteAsync(() => e.Implementando().Length == 2);
        var refeita = e.Implementando().Single(d => d != sete);
        Assert.Contains("#8", refeita.Calls.Single(c => c.StartsWith("turn:")));
        Assert.NotEqual(pastaDoOito, refeita.StartOptions!.WorkingDirectory);
        Assert.False(File.Exists(Path.Combine(refeita.StartOptions.WorkingDirectory, "parcial.txt")));
        Assert.Equal("caminho abandonado\n", File.ReadAllText(Path.Combine(pastaDoOito, "parcial.txt")));
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await e.IssuesAsync(antiga)).Single().Estado);

        // A que seguiu vai até a entrega sob a nova, com o claim aprovado pela antiga e sem repeti-lo.
        File.WriteAllText(Path.Combine(sete.StartOptions.WorkingDirectory, "a.txt"), "sete\n");
        Concluir(sete, "Feito.");
        await e.RevisarAsync("aprovado", "ok");
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await e.AteAsync(async () => (await e.IssuesAsync(nova.Id)).Single(i => i.Issue == 7).Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Single(e.GitHub.Issues[7].Comentarios, c => c.ToString().Contains("reivindicada"));
        Assert.Equal(1L, await Escalar(banco, AprovadasPara(7, antiga)));
        Assert.Equal(4L, await Escalar(banco, AprovadasPara(7, nova.Id)));
        await e.AteAsync(async () => (await e.IssuesAsync(nova.Id)).Any(i => i.Issue == 9));
    }

    [PostgreSqlFact]
    public async Task TrocaLevaAEsperaEAEncerradaRecuperavelEObedeceAPausaDaNova()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Ci.Estado = EstadoDoCheckDeCi.Falha;
        e.Issue(7, "Espera o dono");
        var antiga = await e.AutorizarAsync(maximo: 2);
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => (await e.IssuesAsync(antiga)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        e.Issue(8, "Morre no prazo");
        var pasta = await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await e.IssuesAsync(antiga)).Single(i => i.Issue == 8).Estado == EstadoDaIssueDaEsteira.Encerrada);
        var antes = (await e.IssuesAsync(antiga)).ToArray();

        var nova = await ConfirmarAsync(e, await ProporTrocaAsync(e, antiga, [7, 8], paralelismo: 1));
        // Estado, motivo, PR, execução e instante: tudo igual, só o vínculo mudou.
        Assert.Equal(antes, nova.IssuesAssumidas);
        Assert.Empty(await e.IssuesAsync(antiga));

        e.Limites = new(RetomadasDeEscrita: 1);
        await e.AutorizacoesAsync(s => s.PausarAsync(DonoDaEsteira, nova.Id, null));
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Equal(antes, await e.IssuesAsync(nova.Id));
        await e.AutorizacoesAsync(s => s.RetomarAsync(DonoDaEsteira, nova.Id));
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal(pasta, e.Implementando().Single().StartOptions!.WorkingDirectory);
        Assert.Equal(1L, await EventosAsync(banco, TipoDeEventoDeOrquestracao.EscritaRetomada));

        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, antes[0].Execucao!));
        await e.AteAsync(async () => (await e.IssuesAsync(nova.Id)).Single(i => i.Issue == 7).Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Single(e.GitHub.Prs);

        // Revogar a nova devolve ao dono o que veio da antiga.
        await e.AutorizacoesAsync(s => s.RevogarAsync(DonoDaEsteira, nova.Id, null));
        await e.AteAsync(async () => (await e.IssuesAsync(nova.Id)).Single(i => i.Issue == 8).Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
    }

    [PostgreSqlFact]
    public async Task TrocaSemCoberturaComHashErradoOuRepetidaNaoMudaNada()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Em curso");
        var antiga = await e.AutorizarAsync();
        await e.AteAsync(() => e.Implementando().Length == 1);

        async Task Recusa(string trecho, Func<Task> acao) =>
            Assert.Contains(trecho, (await Assert.ThrowsAsync<InvalidOperationException>(acao)).Message);
        await Recusa("#7 não está na lista", () => ProporTrocaAsync(e, antiga, [8]));
        await Recusa("github.publicar_branch", () => ProporTrocaAsync(e, antiga, [7],
            acoes: AutorizacaoPrevia.AcoesAutorizaveis.Where(a => a != CatalogoDeAcoes.PublicarBranch.Nome)));
        await Recusa("não há o que refazer", () => ProporTrocaAsync(e, antiga, [7, 8], refazer: [8]));
        await Recusa("não existe", () => ProporTrocaAsync(e, Guid.NewGuid(), [7]));

        // A política mudou depois: a que está em curso segue pela anterior, e a troca a deixaria sem continuação.
        var boa = await ProporTrocaAsync(e, antiga, [7, 8]);
        e.Politica(versao: 2);
        await Recusa("política", () => ProporTrocaAsync(e, antiga, [7]));
        e.Politica();
        await Recusa("hash", () => e.AutorizacoesAsync(s => s.ConfirmarAsync(DonoDaEsteira, boa.Id, new string('0', 12))));
        Assert.Equal((EstadoDaAutorizacaoPrevia.Ativa, EstadoDaAutorizacaoPrevia.Proposta), (await EstadoAsync(e, antiga), await EstadoAsync(e, boa.Id)));
        Assert.Equal(7, Assert.Single(await e.IssuesAsync(antiga)).Issue);

        // Nem por fora da Application.
        var semSete = await e.AutorizacoesAsync(s => s.ProporAsync(DonoDaEsteira, new NovaAutorizacaoPreviaDto("@first", ["eng"],
            AutorizacaoPrevia.AcoesAutorizaveis, 1, 5, TimeSpan.FromDays(2), [8])));
        foreach (var sql in new[]
                 {
                     $"UPDATE orquestracao.issues_da_esteira SET id_autorizacao = '{boa.Id}'",
                     $"UPDATE orquestracao.issues_da_esteira SET id_autorizacao = '{semSete.Id}'",
                     $"UPDATE orquestracao.autorizacoes_previas SET estado = 1, confirmada_em = now() WHERE id = '{boa.Id}'",
                     $"UPDATE orquestracao.autorizacoes_previas SET substitui = NULL WHERE id = '{boa.Id}'",
                     $"UPDATE orquestracao.autorizacoes_previas SET refazer = ARRAY[7] WHERE id = '{boa.Id}'"
                 })
            Assert.Equal(PostgresErrorCodes.RestrictViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => Executar(banco, sql))).SqlState);

        // Duas trocas confirmadas ao mesmo tempo: uma vale, e a Issue fica com ela.
        var outra = await ProporTrocaAsync(e, antiga, [7, 9]);
        var resultados = await Task.WhenAll(new[] { boa, outra }.Select(p => Task.Run(async () =>
        {
            try { return (Guid?)(await ConfirmarAsync(e, p)).Id; }
            catch (InvalidOperationException) { return null; }
        })));
        var venceu = Assert.Single(resultados, r => r is not null)!.Value;
        Assert.Equal(7, Assert.Single(await e.IssuesAsync(venceu)).Issue);
        await Recusa("não está mais em vigor", () => ProporTrocaAsync(e, antiga, [7]));
        // A que sobrou sob a nova não aceita ser assumida de novo, e a transferida não volta para a antiga.
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, $"UPDATE orquestracao.issues_da_esteira SET id_autorizacao = '{antiga}'"))).SqlState);
    }

    [PostgreSqlFact]
    public async Task ComandoDeTrocaUsaOProjetoDaAutorizacaoEmVigorEMarcaOQueRefazer()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        var comandos = new ComandosDaSupervisao(e.A.Escopos, e.A.Executor, e.A.Jobs, e.A.Sinal);
        async Task<RespostaDaSupervisao> Pedir(params string[] args) =>
            await comandos.AtenderAsync(990, new PedidoDaSupervisao(ProtocoloDaSupervisao.Versao, args), CancellationToken.None);
        async Task<JsonElement> Ok(params string[] args)
        {
            var resposta = await Pedir(args);
            Assert.True(resposta.Codigo == 0, resposta.Erro);
            return JsonSerializer.SerializeToElement(resposta.Dados);
        }
        string Campo(JsonElement dados, string nome) => dados.GetProperty(nome).GetString()!;

        var antiga = await Ok("autorizacao-propor", "@first", "eng", "1", "2", "2", "todas", "7,8");
        await Ok("autorizacao-confirmar", Campo(antiga, "id"), Campo(antiga, "hash"));
        e.Issue(7, "Falha");
        await e.AteAsync(() => e.Implementando().Length == 1);
        var viva = e.Implementando().Single();
        viva.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "erro que ninguém conhece"));
        await e.AteAsync(async () => await Escalar(banco, "SELECT count(*) FROM orquestracao.issues_da_esteira WHERE estado = 3") == 1);

        var nova = await Ok("autorizacao-substituir", Campo(antiga, "id"), "eng", "2", "3", "2", "todas", "7:refazer,8,9");
        Assert.Equal(("@first", Campo(antiga, "id")), (Campo(nova, "alias"), Campo(nova, "substitui")));
        Assert.Equal("[7,8,9][7]", nova.GetProperty("issues").GetRawText() + nova.GetProperty("refazer").GetRawText());
        await Ok("autorizacao-confirmar", Campo(nova, "id"), Campo(nova, "hash"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.autorizacoes_previas WHERE estado = 1"));

        Assert.Contains("não encontrada", (await Pedir("autorizacao-substituir", Guid.NewGuid().ToString(), "eng", "1", "1", "1", "todas", "7")).Erro);
        await Assert.ThrowsAsync<ArgumentException>(() => Pedir("autorizacao-substituir", Campo(nova, "id"), "eng", "1", "1", "1", "todas", "7:outra"));
    }

    // A → B → C: o que ficou em A, encerrado ou entregue, não volta só por C listá-lo, nem pela seleção nem direto no banco.
    [PostgreSqlFact]
    public async Task VezGastaValeParaACadeiaInteiraDeTrocasESoRefazerADevolve()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        e.Issue(7, "Entregue em A");
        var a = await e.AutorizarAsync();
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => (await e.IssuesAsync(a)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        e.Issue(8, "Falha em A");
        await e.AteAsync(() => e.Implementando().Length == 1);
        e.Implementando().Single().Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "erro que ninguém conhece"));
        await e.AteAsync(async () => (await e.IssuesAsync(a)).Single(i => i.Issue == 8).Estado == EstadoDaIssueDaEsteira.Encerrada);

        var b = await ConfirmarAsync(e, await ProporTrocaAsync(e, a, [9]));
        Assert.Empty(b.IssuesAssumidas);
        var c = await ConfirmarAsync(e, await ProporTrocaAsync(e, b.Id, [7, 8, 9]));
        // As duas voltam a parecer Issue nova no GitHub.
        foreach (var n in new[] { 7, 8 })
        {
            e.GitHub.Issues[n].Labels.RemoveAll(l => l.StartsWith("status:"));
            e.GitHub.Issues[n].Labels.Add("status:ready");
        }
        for (var i = 0; i < 4; i++) await e.VoltaAsync();
        Assert.Empty(await e.IssuesAsync(c.Id));
        Assert.Contains("nenhuma Issue elegível", e.Servico.Selecoes.Single().Motivo);
        Assert.Contains("já tiveram a vez (inclua em refazer): #7, #8", e.Servico.Selecoes.Single().Motivo);
        async Task InserirAsync(Guid autorizacao, int issue)
        {
            // Outra execução do mesmo dono, sem vínculo: só a regra da cadeia pode recusar.
            await using var escopo = e.A.Provider.CreateAsyncScope();
            var s = escopo.ServiceProvider;
            var execucao = new Execucao(1000 + issue, TipoDeExecucao.Avulsa, DonoDaEsteira.Canal, DonoDaEsteira.IdDoUsuario, "{}", null, DateTimeOffset.UtcNow);
            await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
            await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
            await Executar(banco, "INSERT INTO orquestracao.issues_da_esteira (id, id_autorizacao, id_execucao, alias, issue, estado, criada_em, atualizada_em) " +
                $"VALUES (gen_random_uuid(), '{autorizacao}', '{execucao.Id}', '@first', {issue}, 0, now(), now())");
        }
        foreach (var n in new[] { 7, 8 })
        {
            var recusa = await Assert.ThrowsAsync<PostgresException>(() => InserirAsync(c.Id, n));
            Assert.Contains("já foi assumida", recusa.MessageText);
        }

        Assert.Contains("não há o que refazer", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProporTrocaAsync(e, c.Id, [7, 8, 9], refazer: [7]))).Message);
        var d = await ConfirmarAsync(e, await ProporTrocaAsync(e, c.Id, [7, 8, 9], refazer: [8]));
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal(8, Assert.Single(await e.IssuesAsync(d.Id)).Issue);
        Assert.Single(e.GitHub.Prs);
    }

    // #470: o caso da #407 do piloto. A ordem dada em B ainda não foi cumprida quando C entra sem repeti-la; depois de cumprida, acabou.
    [PostgreSqlFact]
    public async Task OrdemDeRefazerAindaNaoCumpridaSegueNaTrocaSeguinteEValeUmaVez()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(8, "Falha em A");
        var a = await e.AutorizarAsync();
        async Task FalharAOitoAsync(Guid autorizacao)
        {
            await e.AteAsync(() => e.Implementando().Length == 1);
            e.Implementando().Single().Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "erro que ninguém conhece"));
            await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Encerrada);
            e.GitHub.Issues[8].Labels.RemoveAll(l => l.StartsWith("status:"));
            e.GitHub.Issues[8].Labels.Add("status:ready");
        }
        await FalharAOitoAsync(a);

        var b = await ConfirmarAsync(e, await ProporTrocaAsync(e, a, [8, 9], refazer: [8]));
        // Fora da lista nova, a ordem não segue; na lista, entra no conteúdo que o dono confirma.
        Assert.Empty((await ProporTrocaAsync(e, b.Id, [9])).Refazer);
        var proposta = await ProporTrocaAsync(e, b.Id, [8, 9]);
        Assert.Equal([8], proposta.Refazer);
        var c = await ConfirmarAsync(e, proposta);
        await FalharAOitoAsync(c.Id);

        var d = await ConfirmarAsync(e, await ProporTrocaAsync(e, c.Id, [8, 9]));
        Assert.Empty(d.Refazer);
        for (var i = 0; i < 4; i++) await e.VoltaAsync();
        Assert.Empty(e.Implementando());
        Assert.Equal(2L, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes"));
    }

    // Refazer não depende do estado da Issue: a execução precisa ter acabado, e nenhuma ação dela sobra autorizada.
    [PostgreSqlFact]
    public async Task RefazerCancelaAAcaoAprovadaERecusaComAcaoEmExecucaoOuExecucaoViva()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Abandonada");
        var antiga = await e.AutorizarAsync();
        await e.AteAsync(() => e.Implementando().Length == 1);
        var viva = e.Implementando().Single();
        var aprovada = await PrAprovadaAsync(e, antiga);
        var troca = await ProporTrocaAsync(e, antiga, [7], refazer: [7]);

        // Issue marcada como encerrada com a execução ainda viva: continua recusada.
        await Executar(banco, "UPDATE orquestracao.issues_da_esteira SET estado = 3");
        Assert.Contains("cancele E", (await TrocaRecusadaAsync(e, troca)).Message);
        await CancelarAsync(e, Path.GetFileName(viva.StartOptions!.WorkingDirectory));
        await e.AteAsync(async () => await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes WHERE estado = " +
            (int)EstadoDaExecucao.Cancelada) == 1);

        // Em execução: o efeito pode estar acontecendo.
        await Executar(banco, $"UPDATE orquestracao.aprovacoes_de_acao SET estado = {(int)EstadoDaAprovacaoDeAcao.EmExecucao}, iniciada_em = now() WHERE id = '{aprovada}'");
        Assert.Contains("está em execução", (await TrocaRecusadaAsync(e, troca)).Message);
        Assert.Equal(EstadoDaAutorizacaoPrevia.Ativa, await EstadoAsync(e, antiga));
        await Executar(banco, $"UPDATE orquestracao.aprovacoes_de_acao SET estado = {(int)EstadoDaAprovacaoDeAcao.Falhou}, encerrada_em = now(), motivo = 'teste' WHERE id = '{aprovada}'");
        var outra = await PrAprovadaAsync(e, antiga);

        await ConfirmarAsync(e, troca);
        Assert.Equal((long)EstadoDaAprovacaoDeAcao.Cancelada, await Escalar(banco, $"SELECT estado::bigint FROM orquestracao.aprovacoes_de_acao WHERE id = '{outra}'"));
        Assert.Empty(e.GitHub.Prs);
        e.GitHub.Issues[7].Labels.RemoveAll(l => l.StartsWith("status:"));
        e.GitHub.Issues[7].Labels.Add("status:ready");
        await e.AteAsync(() => e.Implementando().Any(d => d != viva));
    }

    // Uma PR pedida e aprovada pela autorização, ainda sem execução.
    private static async Task<Guid> PrAprovadaAsync(EsteiraDeTeste e, Guid autorizacao)
    {
        const string branch = "dante/claude/teste";
        RepositorioGitDeTeste.Git(e.GitHub.RemotoGit!, "update-ref", $"refs/heads/{branch}", e.Ponta);
        Guid pedido;
        await using (var escopo = e.A.Provider.CreateAsyncScope())
        {
            var execucao = (await escopo.ServiceProvider.GetRequiredService<IIssueDaEsteiraRepository>().ListarDaAutorizacaoAsync(autorizacao)).Single().IdExecucao;
            pedido = (await escopo.ServiceProvider.GetRequiredService<IMutacoesDeCodigoAppService>()
                .SolicitarPullRequestAsync(DonoDaEsteira, execucao, "@first", 7, branch, null)).Aprovacao.Id;
        }
        await using (var escopo = e.A.Provider.CreateAsyncScope())
            await escopo.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>().AprovarPorAutorizacaoPreviaAsync(pedido);
        return pedido;
    }

    // A troca no meio da entrega: ou espera a ação em execução, ou a esteira continua sob a nova. Nunca dois efeitos.
    [PostgreSqlFact]
    public async Task TrocaJuntoComAEntregaNaoDuplicaEfeitoNemGastaTentativa()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var atual = await e.AutorizarAsync();
        await e.AteAsync(() => e.Implementando().Length == 1);

        // Aprovada pela autorização atual e ainda não executada: a troca espera.
        var pedido = await PrAprovadaAsync(e, atual);
        var troca = await ProporTrocaAsync(e, atual, [7]);
        Assert.Contains("está em execução", (await TrocaRecusadaAsync(e, troca)).Message);
        Assert.Equal(EstadoDaAutorizacaoPrevia.Ativa, await EstadoAsync(e, atual));
        // O desfecho dela libera a troca.
        await Executar(banco, $"UPDATE orquestracao.aprovacoes_de_acao SET estado = {(int)EstadoDaAprovacaoDeAcao.Cancelada}, encerrada_em = now(), motivo = 'teste' WHERE id = '{pedido}'");

        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        await e.AteAsync(() => e.Revisando().Length == 1);
        var revisor = e.Revisando().Single();
        await EntregarAsync(revisor, "aprovado", "ok", []);
        Concluir(revisor, "ok");
        var trocas = 0;
        using var fim = new CancellationTokenSource();
        var trocando = Task.Run(async () =>
        {
            while (!fim.IsCancellationRequested)
            {
                try
                {
                    atual = (await ConfirmarAsync(e, await ProporTrocaAsync(e, atual, [7]))).Id;
                    trocas++;
                }
                catch (InvalidOperationException) { }
                await Task.Delay(20);
            }
        });
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await e.AteAsync(async () => await Escalar(banco, "SELECT count(*) FROM orquestracao.issues_da_esteira WHERE estado = 1") == 1);
        await fim.CancelAsync();
        await trocando;
        Assert.True(trocas > 0);
        Assert.Single(e.GitHub.Prs);
        Assert.Equal(1L, await Escalar(banco, Publicacoes()));
        Assert.Equal(1L, await Escalar(banco, Publicacoes(EstadoDaAprovacaoDeAcao.Executada)));
    }

    private static Task<AutorizacaoPreviaDto> ProporTrocaAsync(EsteiraDeTeste e, Guid atual, int[] issues, int[]? refazer = null,
        int paralelismo = 2, IEnumerable<string>? acoes = null) =>
        e.AutorizacoesAsync(s => s.ProporAsync(DonoDaEsteira, new NovaAutorizacaoPreviaDto("@first", ["eng"],
            (acoes ?? AutorizacaoPrevia.AcoesAutorizaveis).ToArray(), paralelismo, 5, TimeSpan.FromDays(2), issues, atual, refazer)));

    private static async Task<AutorizacaoPreviaDto> ConfirmarAsync(EsteiraDeTeste e, AutorizacaoPreviaDto proposta) =>
        (await e.AutorizacoesAsync(s => s.ConfirmarAsync(DonoDaEsteira, proposta.Id, proposta.HashCurto)))!;

    private static Task<InvalidOperationException> TrocaRecusadaAsync(EsteiraDeTeste e, AutorizacaoPreviaDto proposta) =>
        Assert.ThrowsAsync<InvalidOperationException>(() => ConfirmarAsync(e, proposta));

    private static async Task<EstadoDaAutorizacaoPrevia> EstadoAsync(EsteiraDeTeste e, Guid id) =>
        (await e.AutorizacoesAsync(s => s.ListarAsync(DonoDaEsteira))).Single(a => a.Id == id).Estado;

    private static async Task CancelarAsync(EsteiraDeTeste e, string codigo)
    {
        await using var escopo = e.A.Provider.CreateAsyncScope();
        await escopo.ServiceProvider.GetRequiredService<IControleDeExecucoesAppService>().SolicitarCancelamentoAsync(DonoDaEsteira, codigo, null);
    }

    private static string AprovadasPara(int issue, Guid autorizacao) => "SELECT count(*) FROM orquestracao.aprovacoes_de_acao a JOIN " +
        $"orquestracao.issues_da_esteira i ON i.id_execucao = a.id_execucao WHERE i.issue = {issue} AND a.estado = " +
        $"{(int)EstadoDaAprovacaoDeAcao.Executada} AND a.id_autorizacao_previa = '{autorizacao}'";
}
