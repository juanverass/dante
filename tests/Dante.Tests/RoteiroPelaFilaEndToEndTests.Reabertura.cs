using System.Net;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #454 (AD-144) de ponta a ponta: efeito incerto conferido no provedor e Issue encerrada por fim de sessão de volta ao andamento.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    // O caso da E12 do piloto.
    [PostgreSqlFact]
    public async Task PublicacaoIncertaConfirmadaNoProvedorSegueAteAPrSemOutroPush()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        // A leitura antes do push, todas as releituras e a primeira conferência da esteira não mostram a branch.
        e.GitHub.Falhar("GET", $"{GitHubSimulado.Repo}/git/ref/heads/dante/", HttpStatusCode.NotFound,
            vezes: 3 + MutacoesDeCodigoGitHub.EsperasDaReleitura.Length);
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);

        Assert.Equal(1L, await Escalar(banco, Publicacoes(EstadoDaAprovacaoDeAcao.Incerto)));
        Assert.Equal(0L, await Escalar(banco, Publicacoes(EstadoDaAprovacaoDeAcao.Executada)));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.pedidos_de_aprovacao"));
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
    }

    // O provedor que não responde não prolonga a conferência: no prazo exato, a Issue libera a vaga e chama o dono.
    [PostgreSqlTheory]
    [InlineData("erro do GitHub")]
    [InlineData("rede")]
    [InlineData("conexão retirada do host")]
    public async Task PublicacaoIncertaComProvedorIndisponivelEsperaSoAteOPrazoEChamaODono(string causa)
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        var (autorizacao, incertaEm) = await PublicacaoIlegivelAsync(banco, e, causa == "rede" ? null : HttpStatusCode.ServiceUnavailable);
        if (causa == "conexão retirada do host") Assert.True(e.A.Registro.Remove("@first"));

        e.Ledger.Fixar(incertaEm + PrazoDaConferencia - TimeSpan.FromMilliseconds(1));
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        var esperando = (await e.IssuesAsync(autorizacao)).Single();
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, esperando.Estado);
        Assert.Contains("conferindo no provedor", esperando.Motivo);

        e.Ledger.Fixar(incertaEm + PrazoDaConferencia);
        await e.VoltaAsync();
        var parada = (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 7);
        Assert.Equal(EstadoDaIssueDaEsteira.AguardandoPessoa, parada.Estado);
        Assert.Contains("efeito incerto", parada.Motivo);
        await ConferirUmaPublicacaoIncertaAsync(banco);
        Assert.Empty(e.GitHub.Prs);
        if (causa == "conexão retirada do host") return;

        // A vaga ficou livre, e a conferência que o dono pede depois que o GitHub volta segue até a PR, sem outro push.
        e.Ledger.Soltar();
        e.Issue(8, "Na vaga");
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Any(i => i.Issue == 8));
        e.GitHub.Normalizar();
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, e.Implementados.First()));
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        await ConferirUmaPublicacaoIncertaAsync(banco);
    }

    [PostgreSqlFact]
    public async Task PublicacaoIncertaLidaNoFimDoPrazoSegueAteAPrSemChamarODono()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        var (autorizacao, incertaEm) = await PublicacaoIlegivelAsync(banco, e, HttpStatusCode.ServiceUnavailable);
        e.Ledger.Fixar(incertaEm + PrazoDaConferencia - TimeSpan.FromMilliseconds(1));
        await e.VoltaAsync();
        e.GitHub.Normalizar();
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        // Sem chamar o dono: a PR vai à revisão sem esperar o CI (#497, AD-163).
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
        await ConferirUmaPublicacaoIncertaAsync(banco);
    }

    // O caso das E9, E14, E16 e E17: encerradas por um build sem recuperação, com a autorização ainda em vigor.
    [PostgreSqlFact]
    public async Task IssueEncerradaPorFimDeSessaoVoltaSozinhaNaMesmaWorktreeQuandoHaVaga()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Encerrada no prazo");
        var autorizacao = await e.AutorizarAsync();
        async Task<IssueDaEsteiraDto> Sete() => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 7);
        var pasta = await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Encerrada);

        // Com outra Issue na vaga, nem a esteira, nem o dono, nem o banco a reabrem.
        e.Issue(8, "Na vaga");
        await e.AteAsync(() => e.Implementando().Length == 1);
        e.Limites = new(RetomadasDeEscrita: 1);
        await e.VoltaAsync();
        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, Path.GetFileName(pasta))));
        Assert.Contains("em andamento", recusa.Message);
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE orquestracao.issues_da_esteira SET estado = 0 WHERE issue = 7"))).SqlState);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await Sete()).Estado);
        // Fora do andamento no GitHub, também não volta.
        e.GitHub.Issues[7].Labels.Remove("status:in-progress");
        var outra = e.Implementando().Single();
        outra.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "erro que ninguém conhece"));
        await e.AteAsync(() => outra.Disposed);

        e.Issue(9, "Nova");
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Any(i => i.Issue == 9));
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await Sete()).Estado);
        // De volta ao andamento, continua antes de qualquer Issue nova.
        e.GitHub.Issues[7].Labels.Add("status:in-progress");
        e.Issue(10, "Mais nova");
        await e.EscreverAsync("turn:Tarefa do grupo", "nove\n");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await e.AteAsync(() => e.Implementando().Length == 1);
        var retomada = e.Implementando().Single();
        Assert.Equal(pasta, retomada.StartOptions!.WorkingDirectory);
        Assert.Contains("Retomada: a sessão anterior", retomada.Calls.Single(c => c.StartsWith("turn:")));
        Assert.Equal("metade\n", File.ReadAllText(Path.Combine(pasta, "parcial.txt")));
        Assert.DoesNotContain(await e.IssuesAsync(autorizacao), i => i.Issue == 10);
        Concluir(retomada, "Feito.");
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Entregue);
        Assert.Single(e.GitHub.Issues[7].Comentarios, c => c.ToString().Contains("reivindicada"));
        // A que falhou no próprio trabalho continua encerrada.
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 8).Estado);
        Assert.Equal(1L, await EventosAsync(banco, TipoDeEventoDeOrquestracao.EscritaRetomada));
    }

    [PostgreSqlFact]
    public async Task ReaberturaQueNaoPodeContinuarNaoSeRepeteSozinhaENemForaDeVigor()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Encerrada no prazo");
        var autorizacao = await e.AutorizarAsync();
        async Task<IssueDaEsteiraDto> Sete() => (await e.IssuesAsync(autorizacao)).Single();
        var pasta = await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Encerrada);

        Directory.Move(pasta, pasta + ".fora");
        e.Limites = new(RetomadasDeEscrita: 1);
        await e.AteAsync(async () => (await Sete()).Motivo?.Contains("Não foi recuperada") == true);
        var parada = (await Sete()).AtualizadaEm;
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        Assert.Equal((EstadoDaIssueDaEsteira.Encerrada, parada), ((await Sete()).Estado, (await Sete()).AtualizadaEm));

        // Resolvida a causa, o dono a devolve; com a autorização pausada, não.
        Directory.Move(pasta + ".fora", pasta);
        await e.AutorizacoesAsync(s => s.PausarAsync(DonoDaEsteira, autorizacao, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, Path.GetFileName(pasta))));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            Executar(banco, "UPDATE orquestracao.issues_da_esteira SET estado = 0"))).SqlState);
        await e.AutorizacoesAsync(s => s.RetomarAsync(DonoDaEsteira, autorizacao));
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, Path.GetFileName(pasta)));
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal(pasta, e.Implementando().Single().StartOptions!.WorkingDirectory);
    }

    // #464 (AD-147): retomada e Issue nova numa escolha só. A #409 (p2) do piloto não passa mais à frente da #407 (p0), e no empate
    // de prioridade vem quem destrava mais.
    [PostgreSqlFact]
    public async Task RetomadaDisputaAVagaPelaPrioridadeEGanhaOEmpate()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Retomada", "prioridade:media");
        var autorizacao = await e.AutorizarAsync();
        async Task<IssueDaEsteiraDto> Sete() => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 7);
        var pasta = await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Encerrada);
        e.Issue(8, "Urgente", "prioridade:alta");
        e.Issue(11, "Urgente e destrava", "prioridade:alta");
        e.Issue(12, "Depende da 11", "prioridade:media").Corpo = "## Dependências\n\n- #11";
        e.Limites = new(RetomadasDeEscrita: 1);

        var escolha = await e.ServicoAsync(s => s.EscolherAsync(autorizacao));
        Assert.Equal((11, false), (escolha.Issue, escolha.Reaberta));
        Assert.Equal("próxima: #11 (prioridade:alta, destrava 1)", escolha.Motivo);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await Sete()).Estado);

        // Mesma prioridade: a retomada, que já tem trabalho pago, vem antes, e volta na mesma worktree. A situação é a da volta que a
        // reabriu; nas seguintes, a vaga já está ocupada.
        e.GitHub.Issues[7].Labels.Add("prioridade:alta");
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.EmAndamento);
        Assert.StartsWith("próxima: #7 (prioridade:alta, retomada)", e.Servico.Selecoes.Single().Motivo);
        await e.AteAsync(() => e.Implementando().Length == 1);
        Assert.Equal(pasta, e.Implementando().Single().StartOptions!.WorkingDirectory);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, (await Sete()).Estado);
        Assert.DoesNotContain(await e.IssuesAsync(autorizacao), i => i.Issue is 8 or 11 or 12);
    }

    // Com o limite de Issues atingido, nenhuma Issue nova entra, mas duas retomadas empatadas na prioridade ainda desempatam por quem
    // destrava mais: a seleção é lida uma vez, só para isso.
    [PostgreSqlFact]
    public async Task RetomadasEmpatadasNoLimiteDeIssuesDesempatamPorQuemDestrava()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Retomada", "prioridade:media");
        e.Issue(8, "Retomada que destrava", "prioridade:media");
        var autorizacao = await e.AutorizarAsync(paralelismo: 2, maximo: 2);
        async Task<IssueDaEsteiraDto[]> Ambas() => (await e.IssuesAsync(autorizacao)).Where(i => i.Issue is 7 or 8).ToArray();
        await e.AteAsync(() => e.Implementando().Length == 2);
        foreach (var viva in e.Implementando())
        {
            File.WriteAllText(Path.Combine(viva.StartOptions!.WorkingDirectory, "parcial.txt"), "metade\n");
            viva.Crash(new AgentProtocolException(MortaNoPrazo));
        }
        await e.AteAsync(async () => await Ambas() is { Length: 2 } ambas && ambas.All(i => i.Estado == EstadoDaIssueDaEsteira.Encerrada));
        e.Issue(12, "Depende da 8", "prioridade:media").Corpo = "## Dependências\n\n- #8";
        e.Limites = new(RetomadasDeEscrita: 1);
        var listagens = e.GitHub.Requisicoes.Count(r => r.Metodo == "GET" && r.Caminho.Contains("/issues?", StringComparison.Ordinal));

        var escolha = await e.ServicoAsync(s => s.EscolherAsync(autorizacao));

        Assert.Equal((8, true), (escolha.Issue, escolha.Reaberta));
        Assert.StartsWith("próxima: #8 (prioridade:media, retomada, destrava 1)", escolha.Motivo);
        Assert.Equal(listagens + 1, e.GitHub.Requisicoes.Count(r => r.Metodo == "GET" && r.Caminho.Contains("/issues?", StringComparison.Ordinal)));
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await Ambas()).Single(i => i.Issue == 7).Estado);
        Assert.DoesNotContain(await e.IssuesAsync(autorizacao), i => i.Issue == 12);
    }

    // Todas as retomadas são conferidas antes da escolha: uma Issue apagada ou transferida (404) impede só a si mesma, e a outra
    // retomada continua elegível na mesma volta.
    [PostgreSqlFact]
    public async Task RetomadaApagadaNoProvedorNaoImpedeAOutraDeReabrir()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Retomada", "prioridade:media");
        e.Issue(8, "Retomada transferida", "prioridade:media");
        var autorizacao = await e.AutorizarAsync(paralelismo: 2, maximo: 2);
        async Task<IssueDaEsteiraDto[]> Ambas() => (await e.IssuesAsync(autorizacao)).Where(i => i.Issue is 7 or 8).ToArray();
        await e.AteAsync(() => e.Implementando().Length == 2);
        foreach (var viva in e.Implementando())
        {
            File.WriteAllText(Path.Combine(viva.StartOptions!.WorkingDirectory, "parcial.txt"), "metade\n");
            viva.Crash(new AgentProtocolException(MortaNoPrazo));
        }
        await e.AteAsync(async () => await Ambas() is { Length: 2 } ambas && ambas.All(i => i.Estado == EstadoDaIssueDaEsteira.Encerrada));
        e.GitHub.Issues.Remove(8);
        e.Limites = new(RetomadasDeEscrita: 1);

        var escolha = await e.ServicoAsync(s => s.EscolherAsync(autorizacao));

        Assert.Equal((7, true), (escolha.Issue, escolha.Reaberta));
        var ambas = await Ambas();
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, ambas.Single(i => i.Issue == 7).Estado);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, ambas.Single(i => i.Issue == 8).Estado);
    }

    // A retomada apagada (404) some da disputa, mas continua impedindo quem depende dela na contagem do desempate: a #22 depende da
    // #8 e da #20 apagada, nunca fica livre e não dá ponto à #8. Sem leitura a mais da #20 e sem mexer na elegibilidade da seleção.
    [PostgreSqlFact]
    public async Task RetomadaApagadaImpedeQuemDependeDelaNoDesempate()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(20, "Retomada apagada", "prioridade:media");
        var autorizacao = await e.AutorizarAsync();
        async Task<IssueDaEsteiraDto> Vinte() => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 20);
        await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await Vinte()).Estado == EstadoDaIssueDaEsteira.Encerrada);
        e.GitHub.Issues.Remove(20);
        e.Issue(7, "Nova", "prioridade:media");
        e.Issue(8, "Nova da qual a 22 depende", "prioridade:media");
        e.Issue(22, "Depende da 8 e da 20", "prioridade:media").Corpo = "## Dependências\n\n- #8\n- #20";
        e.Limites = new(RetomadasDeEscrita: 1);
        int Leituras(string caminho) => e.GitHub.Requisicoes.Count(r => r.Metodo == "GET" && r.Caminho.EndsWith(caminho, StringComparison.Ordinal));
        var (vinte, oito) = (Leituras("/issues/20"), Leituras("/issues/8"));

        var escolha = await e.ServicoAsync(s => s.EscolherAsync(autorizacao));

        Assert.Equal((7, false), (escolha.Issue, escolha.Reaberta));
        Assert.Equal("próxima: #7 (prioridade:media)", escolha.Motivo);
        // A #20 é lida uma vez, na conferência da retomada; a seleção para na #8 aberta e não a lê.
        Assert.Equal(vinte + 1, Leituras("/issues/20"));
        Assert.True(Leituras("/issues/8") > oito);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, (await Vinte()).Estado);
        Assert.DoesNotContain(await e.IssuesAsync(autorizacao), i => i.Issue is 7 or 8 or 22);
    }

    // A espera máxima conta do encerramento gravado no ledger: vale com o relógio controlado e depois de reiniciar a esteira.
    [PostgreSqlFact]
    public async Task RetomadaPassaAFrenteDepoisDaEsperaMaximaMesmoDepoisDeReiniciar()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Retomada", "prioridade:media");
        var autorizacao = await e.AutorizarAsync();
        async Task<IssueDaEsteiraDto> Sete() => (await e.IssuesAsync(autorizacao)).Single(i => i.Issue == 7);
        await EncerrarNoPrazoAsync(e);
        await e.AteAsync(async () => (await Sete()).Estado == EstadoDaIssueDaEsteira.Encerrada);
        e.Issue(8, "Urgente", "prioridade:alta");
        e.Limites = new(RetomadasDeEscrita: 1);
        var encerrada = (await Sete()).AtualizadaEm;

        e.Ledger.Fixar(encerrada + TimeSpan.FromHours(6) - TimeSpan.FromMilliseconds(1));
        var antes = await e.ServicoAsync(s => s.EscolherAsync(autorizacao));
        Assert.Equal((8, false), (antes.Issue, antes.Reaberta));
        await e.ReiniciarAsync();
        e.Ledger.Fixar(encerrada + TimeSpan.FromHours(6));
        var escolha = await e.ServicoAsync(s => s.EscolherAsync(autorizacao));
        Assert.Equal((7, true), (escolha.Issue, escolha.Reaberta));
        Assert.StartsWith("próxima: #7 (prioridade:media, retomada, esperou 6 h)", escolha.Motivo);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, (await Sete()).Estado);
        Assert.DoesNotContain(await e.IssuesAsync(autorizacao), i => i.Issue == 8);
    }

    // #416 (AD-131): o avanço da branch da PR que ficou incerto segura o encaminhamento até o commit aprovado aparecer no GitHub, sem outro
    // push. Se não aparece no prazo, a Issue chama o dono. A PR aberta prova a publicação, não o avanço. Como o CI não segura mais a Issue
    // (#497, AD-163), ela fica parada antes do encaminhamento enquanto o avanço é gravado, e o dono a retoma.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AvancoIncertoDaPrEhConferidoPelaEsteiraSemOutroPush(bool aparece)
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        e.SegurarEncaminhamento(7);
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(() => e.GitHub.Prs.Count == 1);
        await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.AguardandoPessoa);
        var pr = e.GitHub.Prs[0];
        var remoto = e.GitHub.RemotoGit!;
        var c2 = RepositorioGitDeTeste.Git(remoto, "-c", "user.name=t", "-c", "user.email=t@t", "commit-tree", "-p", pr.Head, "-m", "revisão",
            pr.Head + "^{tree}");
        var incertoEm = await GravarAvancoIncertoAsync(e, pr, c2);
        e.LiberarEncaminhamento(7);
        await e.ServicoAsync(s => s.RetomarAsync(DonoDaEsteira, e.Implementados.Single()));

        e.Ledger.Fixar(incertoEm + PrazoDaConferencia - TimeSpan.FromMilliseconds(1));
        for (var i = 0; i < 3; i++) await e.VoltaAsync();
        var esperando = (await e.IssuesAsync(autorizacao)).Single();
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, esperando.Estado);
        Assert.Contains("conferindo no provedor o efeito de github.atualizar_branch", esperando.Motivo);

        if (aparece)
        {
            RepositorioGitDeTeste.Git(remoto, "update-ref", $"refs/heads/{pr.Branch}", c2);
            e.GitHub.Prs[0] = pr with { Head = c2 };
            e.Ledger.Soltar();
            await e.AteAsync(async () => (await e.IssuesAsync(autorizacao)).Single().Estado == EstadoDaIssueDaEsteira.Entregue);
            // O avanço segue Incerto no ledger, mas a leitura do CI confere a mesma cadeia com a prova do efeito: o sinal é o de c2.
            e.Ci.Estado = EstadoDoCheckDeCi.Sucesso;
            await e.LerCiAsync();
            var entregue = (await e.IssuesAsync(autorizacao)).Single();
            Assert.Equal((Dante.Application.Esteira.SinalDoCi.Verde, c2), (entregue.Ci!.Sinal, entregue.Ci.Head));
            // Um commit de outro autor na PR não é mostrado como o CI desta entrega.
            var alheio = RepositorioGitDeTeste.Git(remoto, "-c", "user.name=o", "-c", "user.email=o@o", "commit-tree", "-p", c2, "-m", "outro",
                c2 + "^{tree}");
            RepositorioGitDeTeste.Git(remoto, "update-ref", $"refs/heads/{pr.Branch}", alheio);
            e.GitHub.Prs[0] = pr with { Head = alheio };
            await e.LerCiAsync();
            Assert.Equal(Dante.Application.Esteira.SinalDoCi.Indisponivel, (await e.IssuesAsync(autorizacao)).Single().Ci!.Sinal);
        }
        else
        {
            e.Ledger.Fixar(incertoEm + PrazoDaConferencia);
            await e.VoltaAsync();
            var parada = (await e.IssuesAsync(autorizacao)).Single();
            Assert.Equal(EstadoDaIssueDaEsteira.AguardandoPessoa, parada.Estado);
            Assert.Contains("github.atualizar_branch com efeito incerto", parada.Motivo);
            Assert.Equal(pr.Head, RepositorioGitDeTeste.Git(remoto, "rev-parse", $"refs/heads/{pr.Branch}"));
        }
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE acao = " +
            $"'{CatalogoDeAcoes.AtualizarBranch.Nome}'"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE acao = " +
            $"'{CatalogoDeAcoes.AtualizarBranch.Nome}' AND estado = {(int)EstadoDaAprovacaoDeAcao.Incerto}"));
    }

    // O pedido do avanço, aprovado e iniciado, com a resposta do push perdida: o que o gateway deixa no ledger.
    private static async Task<DateTimeOffset> GravarAvancoIncertoAsync(EsteiraDeTeste e, GitHubSimulado.PrSimulado pr, string commit)
    {
        await using var escopo = e.A.Provider.CreateAsyncScope();
        var aprovacoes = escopo.ServiceProvider.GetRequiredService<IAprovacaoDeAcaoRepository>();
        var unidade = escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>();
        Assert.True(Execucao.TentarInterpretarCodigo(e.Implementados.Single(), out var numero, out _));
        var execucao = (await escopo.ServiceProvider.GetRequiredService<IExecucaoRepository>().ConsultarPorNumeroAsync(numero))!;
        var publicada = (await aprovacoes.ListarDaExecucaoAsync(execucao.Id)).Single(a => a.Acao == CatalogoDeAcoes.PublicarBranch.Nome);
        var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.AtualizarBranch, execucao.Id, null, publicada.Alvo,
            MutacoesDeCodigoAppService.Capacidades(CatalogoDeAcoes.AtualizarBranch), SolicitanteDaAcao.Dono(DonoDaEsteira.Canal, DonoDaEsteira.IdDoUsuario),
            System.Text.Json.JsonSerializer.Serialize(new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["arquivos"] = "1", ["base"] = PayloadDaAcao.Parametro(publicada.Payload, "base")!, ["base_branch"] = "main", ["branch"] = pr.Branch,
                ["commit"] = commit, ["commits"] = "1", ["head"] = pr.Head, ["issue"] = "7", ["pull_request"] = $"{pr.Numero}",
                ["pull_request_id"] = $"{pr.Id}", ["repositorio_id"] = PayloadDaAcao.Parametro(publicada.Payload, "repositorio_id")!
            }));
        var agora = DateTimeOffset.UtcNow;
        agora = agora.AddTicks(-(agora.Ticks % TimeSpan.TicksPerMillisecond));
        var avanco = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, agora);
        await aprovacoes.AdicionarAsync(avanco);
        await unidade.SalvarAlteracoesAsync();
        avanco.Aprovar(DonoDaEsteira.Canal, DonoDaEsteira.IdDoUsuario, avanco.Hash, agora);
        await unidade.SalvarAlteracoesAsync();
        Assert.Equal(InicioDaExecucaoDaAcao.Iniciada, avanco.IniciarExecucao(payload, agora));
        await unidade.SalvarAlteracoesAsync();
        avanco.MarcarIncerta("O push foi tentado, sem resposta.", null, agora);
        await unidade.SalvarAlteracoesAsync();
        return agora;
    }

    private static readonly TimeSpan PrazoDaConferencia = TimeSpan.FromMinutes(10);

    // Push aceito, e nenhuma leitura da branch responde depois dele.
    private static async Task<(Guid Autorizacao, DateTimeOffset IncertaEm)> PublicacaoIlegivelAsync(Banco banco, EsteiraDeTeste e,
        HttpStatusCode? status)
    {
        e.Issue(7, "Única");
        var autorizacao = await e.AutorizarAsync();
        await e.EscreverAsync("turn:Tarefa do grupo", "a\n");
        // A leitura antes do push ainda responde.
        e.GitHub.Falhar("GET", $"{GitHubSimulado.Repo}/git/ref/heads/dante/", status, vezes: int.MaxValue, pular: 1);
        await e.RevisarAsync("aprovado", "ok");
        await e.AteAsync(async () => await Escalar(banco, Publicacoes(EstadoDaAprovacaoDeAcao.Incerto)) == 1);
        var incertaEm = await Escalar(banco, "SELECT (extract(epoch FROM encerrada_em) * 1000000)::bigint FROM " +
            $"orquestracao.aprovacoes_de_acao WHERE acao = '{CatalogoDeAcoes.PublicarBranch.Nome}'");
        return (autorizacao, DateTimeOffset.UnixEpoch.AddMicroseconds(incertaEm));
    }

    private static string Publicacoes(EstadoDaAprovacaoDeAcao? estado = null) => "SELECT count(*) FROM orquestracao.aprovacoes_de_acao " +
        $"WHERE acao = '{CatalogoDeAcoes.PublicarBranch.Nome}'" + (estado is { } e ? $" AND estado = {(int)e}" : "");

    // Um pedido só, que continua incerto: nada foi repetido nem reescrito.
    private static async Task ConferirUmaPublicacaoIncertaAsync(Banco banco)
    {
        Assert.Equal(1L, await Escalar(banco, Publicacoes()));
        Assert.Equal(1L, await Escalar(banco, Publicacoes(EstadoDaAprovacaoDeAcao.Incerto)));
    }

    // Trabalho pela metade e a sessão morta no prazo, sem limite de retomada: a esteira encerra a Issue.
    private static async Task<string> EncerrarNoPrazoAsync(EsteiraDeTeste e)
    {
        await e.AteAsync(() => e.Implementando().Length == 1);
        var viva = e.Implementando().Single();
        var pasta = viva.StartOptions!.WorkingDirectory;
        File.WriteAllText(Path.Combine(pasta, "parcial.txt"), "metade\n");
        viva.Crash(new AgentProtocolException(MortaNoPrazo));
        await e.AteAsync(() => viva.Disposed);
        return pasta;
    }
}
