using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Application.Supervisao;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;
using Dante.Worker.Jobs;
using Dante.Worker.Supervisao;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #369 (AD-95): a revisão que termina sem veredito deixa um diagnóstico só com metadados, e o dono pode refazer só a
// revisão do mesmo artefato, vinculada ao hash completo. Fila, ledger e Git reais; drivers falsos.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    private static readonly ProprietarioDaExecucao DonoDoTelegram = new("telegram", 123);
    private const string TextoDoRevisor = "Aprovado, ver token=supersecreto123 em /home/fulano/.ssh";

    private sealed record Falha(string Codigo, long Numero, string Worktree, string Hash, FakeSessionDriver Revisor);

    // Implementação concluída e revisor que só responde em texto, duas vezes: a execução falha sem veredito.
    private static async Task<Falha> FalharSemVereditoAsync(Ambiente a, int mensagem = 10)
    {
        var anterior = a.Drivers.Created.LastOrDefault();
        await a.Send("/grupo eng @first crie o arquivo", mensagem);
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo"), anterior);
        // O código vem da worktree do implementador, não da próxima mensagem: depois de uma falha anterior, o aviso dela ainda pode
        // estar à frente da resposta ao comando, e a escrita iria para a worktree de outra execução.
        var worktree = implementador.StartOptions!.WorkingDirectory;
        var codigo = Path.GetFileName(worktree);
        Assert.Equal(Path.Combine(a.RaizDasWorktrees, "first", codigo), worktree);
        File.WriteAllText(Path.Combine(worktree, "a.txt"), "a\n");
        Concluir(implementador, "Feito.");
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        await FicarSemVereditoAsync(a, revisor, codigo);
        return new Falha(codigo, long.Parse(codigo[1..]), worktree, await HashAsync(a, codigo), revisor);
    }

    private static async Task FicarSemVereditoAsync(Ambiente a, FakeSessionDriver revisor, string codigo)
    {
        Concluir(revisor, TextoDoRevisor);
        await Eventually(() => revisor.Calls.Any(c => c.Contains("ainda não registrou o veredito")));
        Concluir(revisor, TextoDoRevisor);
        await AguardarAsync(a, codigo, EstadoDaExecucao.Falhou);
    }

    private static async Task AguardarAsync(Ambiente a, string codigo, EstadoDaExecucao estado)
    {
        var limite = DateTime.UtcNow.AddSeconds(30);
        while ((await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]))).Estado != estado)
        {
            if (DateTime.UtcNow > limite) throw new TimeoutException($"{codigo} não chegou a {estado}.");
            await Task.Delay(25);
        }
    }

    private static Task<ReservaDeWorktree> ReservaAsync(Ambiente a, string codigo) => NoEscopoAsync(a, async s =>
        Assert.Single(await s.GetRequiredService<IReservaDeWorktreeRepository>().ListarDaExecucaoAsync(
            (await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]))).Id)));

    private static async Task<string> HashAsync(Ambiente a, string codigo)
    {
        var reserva = await ReservaAsync(a, codigo);
        return (await a.Provider.GetRequiredService<IGerenciadorDeWorktrees>().ResumirAlteracoesAsync(
            WorktreeDaExecucaoDto.De(reserva).Planejada, 0)).Hash;
    }

    private static Task<IReadOnlyList<EventoDeOrquestracao>> EventosAsync(Ambiente a, string codigo) => NoEscopoAsync(a, async s =>
        await s.GetRequiredService<IEventoDeOrquestracaoRepository>().ListarDaExecucaoAsync(
            (await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]))).Id));

    private static Task<ResultadoDaDecisaoDto> RefazerAsync(Ambiente a, string codigo, string hash, ProprietarioDaExecucao? dono = null) =>
        a.RoteirosAsync(r => r.RefazerRevisaoAsync(dono ?? DonoDoTelegram, codigo, hash));

    private static async Task<string> RecusaAsync(Ambiente a, string codigo, string hash) =>
        (await Assert.ThrowsAsync<InvalidOperationException>(() => RefazerAsync(a, codigo, hash))).Message;

    // Recusado sem deixar rastro: mesma etapa, mesmos eventos, nada na fila.
    private static async Task NadaMudouAsync(Ambiente a, Banco banco, string codigo, int eventos)
    {
        Assert.Equal(EstadoDaExecucao.Falhou, (await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]))).Estado);
        Assert.Equal(eventos, (await EventosAsync(a, codigo)).Count);
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE estado IN (0, 1)"));
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevisaoRefeitaChegaAoGateEAEntregaSemReimplementar(bool preservada)
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var f = await FalharSemVereditoAsync(a);
        if (preservada)
        {
            // A limpeza do Worker passou antes: a worktree alterada está preservada, como a E3.
            await NoEscopoAsync(a, s => s.GetRequiredService<IReservasDeWorktreeAppService>().LimparAsync(Environment.MachineName));
            Assert.Equal(EstadoDaReservaDeWorktree.Preservada, (await ReservaAsync(a, f.Codigo)).Estado);
        }
        else Assert.Equal(EstadoDaReservaDeWorktree.Liberada, (await ReservaAsync(a, f.Codigo)).Estado);

        // Diagnóstico: só metadados. Nada do que o revisor escreveu é gravado em lugar nenhum do ledger.
        var diagnostico = JsonSerializer.Deserialize<Dictionary<string, string>>(Assert.Single(await EventosAsync(a, f.Codigo),
            e => e.Tipo == TipoDeEventoDeOrquestracao.RevisaoSemVeredito).Dados!)!;
        Assert.Equal((f.Hash, "CanalNaoConectou", "2", "0"), (diagnostico["artefato"], diagnostico["causa"], diagnostico["turnos"],
            diagnostico["entregasTentadas"]));
        Assert.Equal(TextoDoRevisor.Length.ToString(), diagnostico["caracteresDaUltimaMensagem"]);
        foreach (var tabela in new[] { "eventos", "etapas_da_execucao", "execucoes", "trabalhos_da_fila", "sessoes_de_agente" })
            Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.{tabela} t WHERE t::text LIKE '%supersecreto%' OR t::text LIKE '%fulano%'"));

        var agendada = await RefazerAsync(a, f.Codigo, f.Hash);
        Assert.Equal((ResultadoDaDecisao.RevisaoAgendada, 0, f.Hash), (agendada.Resultado, agendada.Rodada, agendada.HashAtual));
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), f.Revisor);
        // Sessão nova, com o mesmo confinamento; nada da tentativa anterior chega ao prompt.
        Assert.Equal((true, false, AgentPermissionProfile.Plan, f.Worktree), (revisor.StartOptions!.LeituraConfinada,
            revisor.StartOptions.EscritaConfinada, revisor.StartOptions.Profile, revisor.StartOptions.WorkingDirectory));
        var prompt = revisor.Calls.Single(c => c.StartsWith("turn:"));
        Assert.Equal(f.Revisor.Calls.First(c => c.StartsWith("turn:")), prompt);
        Assert.DoesNotContain("supersecreto", prompt);
        // A worktree é da execução de novo: fora do alcance da limpeza e sem ocupar vaga de escrita.
        Assert.Equal(EstadoDaReservaDeWorktree.AguardandoDecisao, (await ReservaAsync(a, f.Codigo)).Estado);
        var limpeza = await NoEscopoAsync(a, s => s.GetRequiredService<IReservasDeWorktreeAppService>().LimparAsync(Environment.MachineName));
        Assert.Equal((0, 0, 0), (limpeza.Liberadas, limpeza.Removidas, limpeza.Preservadas));

        await EntregarAsync(revisor, "aprovado", "confere", []);
        Concluir(revisor, "ok");
        await AguardarAsync(a, f.Codigo, EstadoDaExecucao.AguardandoAprovacao);
        var roteiro = (await a.RoteirosAsync(r => r.ObterDoProprietarioAsync(DonoDoTelegram, f.Codigo)))!;
        Assert.Equal(f.Hash, roteiro.PedidoPendente!.HashDoArtefato);
        // Uma implementação só; a revisão que falhou continua no histórico, com o erro dela.
        Assert.Equal([(TipoDePassoDoRoteiro.Implementar, EstadoDaEtapa.Concluida), (TipoDePassoDoRoteiro.Revisar, EstadoDaEtapa.Falhou),
                (TipoDePassoDoRoteiro.Revisar, EstadoDaEtapa.Concluida), (TipoDePassoDoRoteiro.AprovacaoHumana, EstadoDaEtapa.AguardandoAprovacao)],
            roteiro.Etapas.Select(e => (e.Passo, e.Estado)));
        Assert.Equal(1L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE erro = '{RoteirosAppService.ErroSemVeredito}'"));
        var reabertura = JsonSerializer.Deserialize<Dictionary<string, string>>(Assert.Single(await EventosAsync(a, f.Codigo),
            e => e.Tipo == TipoDeEventoDeOrquestracao.RevisaoReaberta).Dados!)!;
        Assert.Equal((f.Hash, "1", "confere", DonoDoTelegram.Autor), (reabertura["artefato"], reabertura["tentativa"],
            reabertura["hashOriginal"], reabertura["autor"]));

        // A aprovação humana e a entrega seguem iguais.
        Assert.Equal(ResultadoDaDecisao.Aprovada, (await a.RoteirosAsync(r => r.DecidirAsync(DonoDoTelegram, f.Codigo,
            new DecisaoHumanaDto(TipoDeDecisaoHumana.Aprovar, f.Hash)))).Resultado);
        var entrega = await NoEscopoAsync(a, s => s.GetRequiredService<IEntregaDoArtefatoAppService>()
            .PedirSemExecutarAsync(DonoDoTelegram, f.Codigo, null));
        Assert.Equal(ResultadoDaSolicitacaoDeEntrega.Solicitada, entrega.Resultado);
    }

    [PostgreSqlFact]
    public async Task FalhaAnteriorAoDiagnosticoEhReconhecidaEDeclaraQueOHashOriginalNaoFoiGravado()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var f = await FalharSemVereditoAsync(a);
        // O ledger das execuções anteriores não tem o evento.
        await Executar(banco, $"DELETE FROM orquestracao.eventos WHERE tipo = {(int)TipoDeEventoDeOrquestracao.RevisaoSemVeredito}");
        Assert.Equal(ResultadoDaDecisao.RevisaoAgendada, (await RefazerAsync(a, f.Codigo, f.Hash)).Resultado);
        Assert.Equal("nao_registrado", JsonSerializer.Deserialize<Dictionary<string, string>>(Assert.Single(
            await EventosAsync(a, f.Codigo), e => e.Tipo == TipoDeEventoDeOrquestracao.RevisaoReaberta).Dados!)!["hashOriginal"]);
    }

    [PostgreSqlFact]
    public async Task RefazerRecusaHashConteudoDonoEWorktreeForaDoAutorizado()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var f = await FalharSemVereditoAsync(a);
        var eventos = (await EventosAsync(a, f.Codigo)).Count;

        foreach (var curto in new[] { f.Hash[..12], "", new string('z', 64) })
            await Assert.ThrowsAsync<ArgumentException>(() => RefazerAsync(a, f.Codigo, curto));
        Assert.Contains("não é o do artefato revisado", await RecusaAsync(a, f.Codigo, new string('f', 64)));
        // Outro operador: indistinguível de inexistente.
        Assert.Equal(ResultadoDaDecisao.NaoEncontrada, (await RefazerAsync(a, f.Codigo, f.Hash, new("telegram", 999))).Resultado);
        Assert.Equal(ResultadoDaDecisao.NaoEncontrada, (await RefazerAsync(a, f.Codigo, f.Hash, new("cli-local", 123))).Resultado);

        // Conteúdo alterado depois da falha, mesmo informando o hash novo.
        var arquivo = Path.Combine(f.Worktree, "a.txt");
        File.WriteAllText(arquivo, "outro\n");
        Assert.Contains("não o informado", await RecusaAsync(a, f.Codigo, f.Hash));
        Assert.Contains("não é o do artefato revisado", await RecusaAsync(a, f.Codigo, await HashAsync(a, f.Codigo)));
        File.WriteAllText(arquivo, "a\n");

        // Commit além da base, com o mesmo diff.
        RepositorioGitDeTeste.Git(f.Worktree, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "x");
        Assert.Contains("commits além da base", await RecusaAsync(a, f.Codigo, f.Hash));
        RepositorioGitDeTeste.Git(f.Worktree, "reset", "-q", "--soft", "HEAD~1");

        // Outro host, e worktree ausente.
        await Executar(banco, "UPDATE orquestracao.reservas_de_worktree SET maquina_do_worker = 'outro-host'");
        Assert.Contains("outro host", await RecusaAsync(a, f.Codigo, f.Hash));
        await Executar(banco, $"UPDATE orquestracao.reservas_de_worktree SET maquina_do_worker = '{Environment.MachineName}'");
        Directory.Move(f.Worktree, f.Worktree + "-fora");
        Assert.Contains("não pôde ser conferida", await RecusaAsync(a, f.Codigo, f.Hash));
        Directory.Move(f.Worktree + "-fora", f.Worktree);
        await NadaMudouAsync(a, banco, f.Codigo, eventos);

        // Só a falha por veredito ausente pode ser refeita; qualquer outra continua definitiva.
        await Executar(banco, "UPDATE orquestracao.etapas_da_execucao SET erro = 'outra falha' WHERE erro IS NOT NULL");
        Assert.Contains("não falhou numa revisão sem veredito", await RecusaAsync(a, f.Codigo, f.Hash));
        await NadaMudouAsync(a, banco, f.Codigo, eventos);
    }

    [PostgreSqlFact]
    public async Task DuasRevisoesRefeitasNoMaximoEDepoisAFalhaEhDefinitiva()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var f = await FalharSemVereditoAsync(a);
        var anterior = f.Revisor;
        for (var i = 1; i <= RoteirosAppService.MaximoDeRevisoesRefeitas; i++)
        {
            await RefazerAsync(a, f.Codigo, f.Hash);
            anterior = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), anterior);
            await FicarSemVereditoAsync(a, anterior, f.Codigo);
        }
        var eventos = (await EventosAsync(a, f.Codigo)).Count;
        Assert.Contains("definitiva", await RecusaAsync(a, f.Codigo, f.Hash));
        await NadaMudouAsync(a, banco, f.Codigo, eventos);
        Assert.Equal(3, (await EventosAsync(a, f.Codigo)).Count(e => e.Tipo == TipoDeEventoDeOrquestracao.RevisaoSemVeredito));
        Assert.Empty(await a.VereditosAsync(f.Codigo));
        Assert.True(File.Exists(Path.Combine(f.Worktree, "a.txt")));
    }

    // Pedidos simultâneos e repetidos: uma revisão só, e o mesmo resultado para todos.
    [PostgreSqlFact]
    public async Task PedidosSimultaneosERepetidosCriamUmaRevisaoSo()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var f = await FalharSemVereditoAsync(a);
        var largada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pedidos = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await largada.Task;
            return (await RefazerAsync(a, f.Codigo, f.Hash)).Resultado;
        })).ToArray();
        largada.SetResult();
        Assert.All(await Task.WhenAll(pedidos), r => Assert.Equal(ResultadoDaDecisao.RevisaoAgendada, r));
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), f.Revisor);
        Assert.Equal(ResultadoDaDecisao.RevisaoAgendada, (await RefazerAsync(a, f.Codigo, f.Hash)).Resultado);
        Assert.Contains("de outro artefato", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RefazerAsync(a, f.Codigo, new string('e', 64)))).Message);
        Assert.Single(await EventosAsync(a, f.Codigo), e => e.Tipo == TipoDeEventoDeOrquestracao.RevisaoReaberta);
        Assert.Equal(3, a.Drivers.Created.Count);
        await EntregarAsync(revisor, "aprovado", "ok", []);
        Concluir(revisor, "ok");
        await AguardarAsync(a, f.Codigo, EstadoDaExecucao.AguardandoAprovacao);
        // Com a revisão concluída, não há mais o que refazer.
        Assert.Contains("não falhou", (await Assert.ThrowsAsync<InvalidOperationException>(() => RefazerAsync(a, f.Codigo, f.Hash))).Message);
    }

    // TOCTOU: o conteúdo muda entre a conferência e o commit (tudo é desfeito), entre a autorização e o início (nenhuma
    // sessão é aberta) e durante a revisão (o veredito não é registrado).
    [PostgreSqlFact]
    public async Task ConteudoQueMudaDuranteAAutorizacaoDesfazTudo()
    {
        await using var banco = await FilaAsync();
        var leitor = new LeitorQueAltera();
        await using var a = await Ambiente.CriarAsync(banco, configurar: services =>
            services.Replace(ServiceDescriptor.Singleton<ICommitDeWorktree>(p => leitor.Sobre(
                new Dante.Infrastructure.Contextos.GerenciadorDeWorktreesGit(p.GetRequiredService<OpcoesDeWorktrees>(),
                    p.GetRequiredService<ICatalogoDeRepositorios>())))));
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var f = await FalharSemVereditoAsync(a);
        var eventos = (await EventosAsync(a, f.Codigo)).Count;
        leitor.AlterarDepoisDaLeitura = Path.Combine(f.Worktree, "a.txt");
        Assert.Contains("não o informado", await RecusaAsync(a, f.Codigo, f.Hash));
        Assert.Null(leitor.AlterarDepoisDaLeitura);
        await NadaMudouAsync(a, banco, f.Codigo, eventos);
        Assert.Equal(EstadoDaReservaDeWorktree.Liberada, (await ReservaAsync(a, f.Codigo)).Estado);
    }

    [PostgreSqlFact]
    public async Task ConteudoQueMudaAntesDoInicioOuDuranteARevisaoNuncaRecebeVeredito()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);

        // Durante a revisão refeita.
        var f = await FalharSemVereditoAsync(a);
        await RefazerAsync(a, f.Codigo, f.Hash);
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), f.Revisor);
        File.AppendAllText(Path.Combine(f.Worktree, "a.txt"), "mudou\n");
        Assert.Contains("mudou durante a revisão", await EntregarAsync(revisor, "aprovado", "ok", []));
        Concluir(revisor, "ok");
        await Eventually(() => revisor.Calls.Any(c => c.Contains("ainda não registrou o veredito")));
        Concluir(revisor, "ok");
        await AguardarAsync(a, f.Codigo, EstadoDaExecucao.Falhou);
        Assert.Empty(await a.VereditosAsync(f.Codigo));
        var ultimo = JsonSerializer.Deserialize<Dictionary<string, string>>((await EventosAsync(a, f.Codigo))
            .Last(e => e.Tipo == TipoDeEventoDeOrquestracao.RevisaoSemVeredito).Dados!)!;
        Assert.Equal(("ChamadaRecusada", "1", "1"), (ultimo["causa"], ultimo["entregasTentadas"], ultimo["entregasRecusadas"]));

        // Entre a autorização e o início: com o processador parado, a revisão fica na fila e a worktree muda.
        var g = await FalharSemVereditoAsync(a, 11);
        await a.PararProcessadorAsync();
        await RefazerAsync(a, g.Codigo, g.Hash);
        File.AppendAllText(Path.Combine(g.Worktree, "a.txt"), "mudou\n");
        var sessoes = a.Drivers.Created.Count;
        await a.ReiniciarProcessadorAsync();
        await AguardarAsync(a, g.Codigo, EstadoDaExecucao.Falhou);
        Assert.Equal(sessoes, a.Drivers.Created.Count);
        Assert.Contains("não é mais o autorizado", (await ExecucaoAsync(a.Provider, g.Numero)).Erro);
        // Essa falha não é de veredito ausente: não se refaz.
        Assert.Contains("não falhou numa revisão sem veredito", await RecusaAsync(a, g.Codigo, await HashAsync(a, g.Codigo)));
    }

    // Reinício com a revisão refeita na fila: outro processo a executa, e a autorização vem só do ledger.
    [PostgreSqlFact]
    public async Task RevisaoRefeitaSobreviveAoReinicioDoWorker()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var f = await FalharSemVereditoAsync(a);
        await a.PararProcessadorAsync();
        await RefazerAsync(a, f.Codigo, f.Hash);
        await a.ReiniciarProcessadorAsync();
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), f.Revisor);
        await EntregarAsync(revisor, "aprovado", "ok", []);
        Concluir(revisor, "ok");
        await AguardarAsync(a, f.Codigo, EstadoDaExecucao.AguardandoAprovacao);
    }

    // Limpeza e reabertura ao mesmo tempo: qualquer que seja a ordem, a worktree fica no disco e o ledger é coerente.
    [PostgreSqlFact]
    public async Task LimpezaConcorrenteNuncaRemoveNemTomaAWorktreeReaberta()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 1);
        var f = await FalharSemVereditoAsync(a);
        await a.PararProcessadorAsync();
        var limpeza = Task.Run(() => NoEscopoAsync(a, s => s.GetRequiredService<IReservasDeWorktreeAppService>()
            .LimparAsync(Environment.MachineName)));
        string? recusa = null;
        try { await RefazerAsync(a, f.Codigo, f.Hash); }
        catch (InvalidOperationException exception) { recusa = exception.Message; }
        Assert.Equal(0, (await limpeza).Removidas);
        Assert.True(File.Exists(Path.Combine(f.Worktree, "a.txt")));
        if (recusa is not null)
        {
            Assert.Contains("mudou ao mesmo tempo", recusa);
            Assert.Equal(EstadoDaReservaDeWorktree.Preservada, (await ReservaAsync(a, f.Codigo)).Estado);
            await RefazerAsync(a, f.Codigo, f.Hash);
        }
        Assert.Equal(EstadoDaReservaDeWorktree.AguardandoDecisao, (await ReservaAsync(a, f.Codigo)).Estado);
    }

    // Pela CLI supervisionada: exige o claim executado da própria execução, e o estado mostra só metadados.
    [PostgreSqlFact]
    public async Task SupervisaoRefazARevisaoSoComClaimExecutadoEHashCompleto()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        await a.GrupoAtivoAsync(rodadas: 0);
        const uint uid = 4242;
        var dono = new ProprietarioDaExecucao("cli-local", uid);
        var comandos = new ComandosDaSupervisao(a.Escopos, null!, a.Jobs, a.Sinal);
        Task<RespostaDaSupervisao> Cli(params string[] args) =>
            comandos.AtenderAsync(uid, new PedidoDaSupervisao(ProtocoloDaSupervisao.Versao, args), CancellationToken.None);

        var criado = await NoEscopoAsync(a, async s =>
        {
            var grupo = await s.GetRequiredService<ICadastroDeGruposAppService>().ResolverParaExecucaoAsync("eng");
            var contexto = new AgentContextResolver(s.GetRequiredService<IWorkspaceGeral>(), a.Registro)
                .ResolveContext(uid, Dante.Domain.Agentes.AgentKind.Codex, "@first").Context!;
            var numero = await s.GetRequiredService<IExecucaoRepository>().ReservarNumeroAsync(0);
            return (await s.GetRequiredService<IRoteirosAppService>().EnfileirarAsync(new(grupo, "Crie o arquivo.", contexto,
                numero, dono.Canal, dono.IdDoUsuario, "cli-local:teste"))).Execucao;
        });
        a.Sinal.Sinalizar();
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.WriteAllText(Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt"), "a\n");
        Concluir(implementador, "Feito.");
        var primeiro = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        await FicarSemVereditoAsync(a, primeiro, criado.Codigo);
        var hash = await HashAsync(a, criado.Codigo);

        var semClaim = await Cli("revisao-refazer", criado.Codigo, hash);
        Assert.Equal((3, "O roteiro não tem claim executado."), (semClaim.Codigo, semClaim.Erro));
        await ClaimExecutadoAsync(a, dono, criado.IdExecucao);
        // O socket devolve a recusa de entrada como resposta; aqui o comando é chamado direto.
        await Assert.ThrowsAsync<ArgumentException>(() => Cli("revisao-refazer", criado.Codigo, hash[..12]));
        Assert.Equal(0, (await Cli("revisao-refazer", criado.Codigo, hash)).Codigo);

        var estado = (await Cli("estado", criado.Codigo)).Dados!.Value;
        Assert.Equal(hash, Assert.Single(estado.GetProperty("revisoesSemVeredito").EnumerateArray()).GetProperty("artefato").GetString());
        Assert.Equal(dono.Autor, Assert.Single(estado.GetProperty("revisoesRefeitas").EnumerateArray()).GetProperty("autor").GetString());
        Assert.DoesNotContain("supersecreto", estado.GetRawText());

        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), primeiro);
        await EntregarAsync(revisor, "aprovado", "ok", []);
        Concluir(revisor, "ok");
        await AguardarAsync(a, criado.Codigo, EstadoDaExecucao.AguardandoAprovacao);
        Assert.Equal(0, (await Cli("artefato-aprovar", criado.Codigo, hash)).Codigo);
    }

    // O claim sintético, com a aprovação e o CAS reais do gateway.
    private static async Task ClaimExecutadoAsync(Ambiente a, ProprietarioDaExecucao dono, Guid idExecucao)
    {
        var acao = CatalogoDeAcoes.ReivindicarIssue;
        var capacidades = MutacoesDeCodigoAppService.Capacidades(acao);
        var parametros = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["adicionar"] = "status:in-progress", ["base_branch"] = "main", ["base_sha"] = new('b', 40),
            ["comentario"] = "claim", ["issue"] = "290", ["issue_id"] = "1", ["politica_hash"] = new('c', 64),
            ["politica_versao"] = "1", ["remover"] = "status:ready", ["repositorio_id"] = "1"
        });
        await NoEscopoAsync(a, async s =>
        {
            var gateway = s.GetRequiredService<IAprovacoesDeAcaoAppService>();
            var pedido = (await gateway.SolicitarAsync(new(acao.Nome, idExecucao, null, "@first", capacidades, parametros, dono))).Aprovacao;
            await gateway.AprovarAsync(dono, pedido.Id, pedido.HashCurto);
            var executada = await gateway.ExecutarAsync(pedido.Id, new ExecucaoDaAcaoProtegida(acao,
                (aprovacao, _) => Task.FromResult(PayloadDaAcao.Montar(acao, aprovacao.IdExecucao, null, "@first", capacidades,
                    SolicitanteDaAcao.Dono(dono.Canal, dono.IdDoUsuario), parametros)),
                (_, _) => Task.FromResult<DesfechoDaAcaoProtegida>(new DesfechoDaAcaoProtegida.Executada("claim"))));
            Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, executada.Resultado);
            return true;
        });
    }

    // Lê pelo Git real e, uma vez, altera um arquivo logo depois da leitura.
    private sealed class LeitorQueAltera : ICommitDeWorktree
    {
        private ICommitDeWorktree real = null!;
        public string? AlterarDepoisDaLeitura { get; set; }

        public ICommitDeWorktree Sobre(ICommitDeWorktree commits)
        {
            real = commits;
            return this;
        }

        public async Task<ArtefatoDaWorktreeDto> LerArtefatoAsync(WorktreePlanejada worktree, CancellationToken cancellationToken = default)
        {
            var lido = await real.LerArtefatoAsync(worktree, cancellationToken);
            if (AlterarDepoisDaLeitura is { } alvo)
            {
                AlterarDepoisDaLeitura = null;
                File.AppendAllText(alvo, "alteração concorrente\n");
            }
            return lido;
        }

        public Task<DesfechoDoCommitDto> CommitarAsync(WorktreePlanejada worktree, CommitDoArtefatoDto commit,
            CancellationToken cancellationToken = default) => real.CommitarAsync(worktree, commit, cancellationToken);
        public Task<string> DescreverEstadoAsync(WorktreePlanejada worktree, CancellationToken cancellationToken = default) =>
            real.DescreverEstadoAsync(worktree, cancellationToken);
    }
}
