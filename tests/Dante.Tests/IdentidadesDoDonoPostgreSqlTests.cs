using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Dante.Worker.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Dante.Tests.AprovacaoDeAcaoDominioTests;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #402 (AD-106) contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES): uma execução criada pela CLI supervisionada
// (cli-local) aparece e é decidida pelo Telegram do mesmo dono. Os registros continuam gravados com a identidade do canal
// que os criou; nenhum trigger muda, e o decisor gravado é o dono que o banco exige. A interface da decisão fica no evento.
[Collection("FilaDuravel")]
public sealed class IdentidadesDoDonoPostgreSqlTests
{
    private const long UidDaCli = 1000;
    private const long UsuarioDoTelegram = 1001;
    private const long OutroUsuario = 2002;

    private static readonly IdentidadesDoDono Identidades = new([new DonoConfigurado("principal",
        [new IdentidadeDeCanal("telegram", UsuarioDoTelegram), new IdentidadeDeCanal("cli-local", UidDaCli)])]);

    [PostgreSqlFact]
    public async Task ExecucaoCriadaPelaCliApareceNoTelegramDoMesmoDonoEOutroNaoAVe()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        var execucao = await ExecucaoDaCliAsync(provider, "cli:" + Guid.NewGuid());
        var telegram = new TelegramExecucoes(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TelegramExecucoes>.Instance, identidades: new IdentidadesDoHost(Identidades));

        // O adaptador resolve a identidade na entrada: o mesmo dono vê pela lista e pelo detalhe.
        Assert.Contains(execucao.Codigo, await telegram.ListarAsync(UsuarioDoTelegram, "", CancellationToken.None));
        Assert.DoesNotContain(TelegramExecucoes.NaoEncontrada(execucao.Codigo),
            await telegram.DetalharAsync(UsuarioDoTelegram, execucao.Codigo, CancellationToken.None));
        // Não ligado: exatamente como inexistente.
        Assert.DoesNotContain(execucao.Codigo, await telegram.ListarAsync(OutroUsuario, "", CancellationToken.None));
        Assert.Contains(TelegramExecucoes.NaoEncontrada(execucao.Codigo),
            await telegram.DetalharAsync(OutroUsuario, execucao.Codigo, CancellationToken.None));
        // Sem a configuração, o Telegram continua sem ver o que a CLI criou.
        var semVinculo = new TelegramExecucoes(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TelegramExecucoes>.Instance);
        Assert.DoesNotContain(execucao.Codigo, await semVinculo.ListarAsync(UsuarioDoTelegram, "", CancellationToken.None));

        await using var escopo = provider.CreateAsyncScope();
        var acompanhamento = escopo.ServiceProvider.GetRequiredService<IAcompanhamentoDeExecucoesAppService>();
        Assert.Contains(await acompanhamento.ListarAsync(Identidades.Resolver("cli-local", UidDaCli), true),
            r => r.Codigo == execucao.Codigo);
        Assert.NotNull(await acompanhamento.ObterAsync(Identidades.Resolver("telegram", UsuarioDoTelegram), execucao.Codigo));
        Assert.Null(await acompanhamento.ObterAsync(Identidades.Resolver("telegram", OutroUsuario), execucao.Codigo));
    }

    [PostgreSqlFact]
    public async Task CancelamentoPeloTelegramDeExecucaoDaCliRegistraAInterface()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        var execucao = await ExecucaoDaCliAsync(provider, "cli:" + Guid.NewGuid());

        await using (var escopo = provider.CreateAsyncScope())
        {
            var controle = escopo.ServiceProvider.GetRequiredService<IControleDeExecucoesAppService>();
            Assert.Equal(ResultadoDoCancelamento.NaoEncontrada, (await controle.SolicitarCancelamentoAsync(
                Identidades.Resolver("telegram", OutroUsuario), execucao.Codigo, null)).Resultado);
            Assert.Equal(ResultadoDoCancelamento.Cancelada, (await controle.SolicitarCancelamentoAsync(
                Identidades.Resolver("telegram", UsuarioDoTelegram), execucao.Codigo, "pelo celular")).Resultado);
        }

        var eventos = await EventosAsync(provider, execucao.Id);
        var pedido = Assert.Single(eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.CancelamentoSolicitado);
        Assert.Equal("telegram:1001", JsonDocument.Parse(pedido.Dados!).RootElement.GetProperty("autor").GetString());
        // A execução continua da identidade que a criou.
        var lida = await ExecucaoAsync(provider, execucao.Id);
        Assert.Equal(("cli-local", UidDaCli, EstadoDaExecucao.Cancelada), (lida.Canal, lida.IdDoUsuarioNoCanal, lida.Estado));
    }

    [PostgreSqlFact]
    public async Task AcaoDaExecucaoDaCliEDecididaPeloTelegramComODonoGravadoEAInterfaceNoEvento()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        var execucao = await ExecucaoDaCliAsync(provider, "cli:" + Guid.NewGuid());
        var aprovada = await PedidoAsync(provider, execucao);
        var recusada = await PedidoAsync(provider, execucao, new string('b', 64));
        var peloTelegram = Identidades.Resolver("telegram", UsuarioDoTelegram);
        var outro = Identidades.Resolver("telegram", OutroUsuario);

        await using (var escopo = provider.CreateAsyncScope())
        {
            var gateway = escopo.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>();
            // O pedido da CLI está na lista do Telegram do mesmo dono, e não na de outro usuário.
            Assert.Equal([aprovada.Id, recusada.Id], (await gateway.ListarEmAbertoAsync(peloTelegram)).Select(a => a.Id));
            Assert.Empty(await gateway.ListarEmAbertoAsync(outro));
            Assert.Null(await gateway.ObterAsync(outro, aprovada.Id));
            Assert.Equal(DesfechoDaDecisaoDeAcao.NaoEncontrada, (await gateway.AprovarAsync(outro, aprovada.Id, aprovada.Hash)).Desfecho);
            Assert.Equal(DesfechoDaDecisaoDeAcao.NaoEncontrada, (await gateway.RecusarAsync(outro, recusada.Id, null)).Desfecho);
        }
        await using (var escopo = provider.CreateAsyncScope())
            Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, (await escopo.ServiceProvider
                .GetRequiredService<IAprovacoesDeAcaoAppService>().AprovarAsync(peloTelegram, aprovada.Id, aprovada.Hash)).Desfecho);
        await using (var escopo = provider.CreateAsyncScope())
            Assert.Equal(DesfechoDaDecisaoDeAcao.Recusada, (await escopo.ServiceProvider
                .GetRequiredService<IAprovacoesDeAcaoAppService>().RecusarAsync(peloTelegram, recusada.Id, "não")).Desfecho);

        // O trigger continua exigindo decisor = dono da raiz: o decisor gravado é a identidade da CLI.
        await using (var escopo = provider.CreateAsyncScope())
        {
            var repositorio = escopo.ServiceProvider.GetRequiredService<IAprovacaoDeAcaoRepository>();
            foreach (var id in new[] { aprovada.Id, recusada.Id })
            {
                var lida = (await repositorio.ObterPorIdAsync(id))!;
                Assert.Equal(("cli-local", UidDaCli), (lida.CanalDoDecisor, lida.IdDoDecisor));
            }
        }
        // A interface por onde cada decisão veio fica no evento da execução.
        var decisoes = (await EventosAsync(provider, execucao.Id))
            .Where(e => e.Tipo == TipoDeEventoDeOrquestracao.SolicitacaoResolvida)
            .Select(e => JsonDocument.Parse(e.Dados!).RootElement)
            .Select(d => (d.GetProperty("aprovacao").GetString(), d.GetProperty("decisao").GetString(), d.GetProperty("autor").GetString()))
            .ToArray();
        Assert.Equal([(aprovada.Id.ToString("D"), "Aprovada", "telegram:1001"), (recusada.Id.ToString("D"), "Recusada", "telegram:1001")],
            decisoes);
    }

    [PostgreSqlFact]
    public async Task AcaoSolicitadaPeloTelegramEmExecucaoDaCliGravaODonoDaRaizComoSolicitante()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        var execucao = await ExecucaoDaCliAsync(provider, "cli:" + Guid.NewGuid());
        var acao = CatalogoDeAcoes.ReivindicarIssue;
        var parametros = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["adicionar"] = "status:in-progress", ["base_branch"] = "main", ["base_sha"] = new('d', 40),
            ["comentario"] = "claim", ["issue"] = "402", ["issue_id"] = "1", ["politica_hash"] = new('c', 64),
            ["politica_versao"] = "1", ["remover"] = "status:ready", ["repositorio_id"] = "1"
        });
        SolicitacaoDeAcaoDto Solicitacao(ProprietarioDaExecucao dono) => new(acao.Nome, execucao.Id, null, "@first",
            Dante.Application.IntegracaoDeCodigo.MutacoesDeCodigoAppService.Capacidades(acao), parametros, dono);

        Guid id;
        await using (var escopo = provider.CreateAsyncScope())
        {
            var gateway = escopo.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>();
            // Não ligado: a execução da CLI não existe para ele.
            var erro = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                gateway.SolicitarAsync(Solicitacao(Identidades.Resolver("telegram", OutroUsuario))));
            Assert.Equal("Execução não encontrada.", erro.Message);
            var pedido = await gateway.SolicitarAsync(Solicitacao(Identidades.Resolver("telegram", UsuarioDoTelegram)));
            Assert.True(pedido.Novo);
            id = pedido.Aprovacao.Id;
            // O mesmo payload pedido pela CLI é o mesmo pedido: o solicitante é o dono da raiz, não a interface.
            var repetido = await gateway.SolicitarAsync(Solicitacao(Identidades.Resolver("cli-local", UidDaCli)));
            Assert.Equal((false, id), (repetido.Novo, repetido.Aprovacao.Id));
        }
        await using (var escopo = provider.CreateAsyncScope())
        {
            var lida = (await escopo.ServiceProvider.GetRequiredService<IAprovacaoDeAcaoRepository>().ObterPorIdAsync(id))!;
            Assert.Equal(("cli-local", UidDaCli), (lida.CanalDoDono, lida.IdDoDono));
            Assert.Null(lida.IdVersaoDoSolicitante);
            // O payload gravado (e o hash que o dono confirma) tem como solicitante o dono da raiz, não a interface.
            Assert.Equal(PayloadDaAcao.Montar(acao, execucao.Id, null, "@first",
                Dante.Application.IntegracaoDeCodigo.MutacoesDeCodigoAppService.Capacidades(acao),
                SolicitanteDaAcao.Dono("cli-local", UidDaCli), parametros).Hash, lida.Hash);
        }
    }

    [PostgreSqlFact]
    public async Task AutorizacaoPreviaDoTelegramEListadaEDecididaPelaCliDoMesmoDono()
    {
        await using var banco = await FilaAsync();
        await using var provider = Provider(banco.ConnectionString);
        var agora = DateTimeOffset.UtcNow;
        var autorizacao = new AutorizacaoPrevia("@first", "telegram", UsuarioDoTelegram, new string('a', 64),
            [new GrupoAutorizado("eng", new string('b', 64))], AutorizacaoPrevia.AcoesAutorizaveis, [], 1, 5, agora, agora.AddDays(2));
        await using (var escopo = provider.CreateAsyncScope())
        {
            await escopo.ServiceProvider.GetRequiredService<IAutorizacaoPreviaRepository>().AdicionarAsync(autorizacao);
            await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        }
        var pelaCli = Identidades.Resolver("cli-local", UidDaCli);
        var outro = Identidades.Resolver("telegram", OutroUsuario);
        var outroUid = Identidades.Resolver("cli-local", UidDaCli + 1);

        // Listagem: o mesmo dono vê pela CLI; outro usuário, ligado ou não a nada, não vê.
        Assert.Contains(await Autorizacoes(s => s.ListarAsync(pelaCli)), a => a.Id == autorizacao.Id);
        Assert.DoesNotContain(await Autorizacoes(s => s.ListarAsync(outro)), a => a.Id == autorizacao.Id);
        Assert.DoesNotContain(await Autorizacoes(s => s.ListarAsync(outroUid)), a => a.Id == autorizacao.Id);
        Assert.DoesNotContain(await Autorizacoes(s => s.ListarAsync(new ProprietarioDaExecucao("cli-local", UidDaCli))),
            a => a.Id == autorizacao.Id);

        // Mudanças de estado: quem não é o dono recebe o mesmo nulo de inexistente, e nada muda.
        Assert.Null(await Autorizacoes(s => s.ConfirmarAsync(outro, autorizacao.Id, autorizacao.Hash)));
        Assert.Null(await Autorizacoes(s => s.ConfirmarAsync(new ProprietarioDaExecucao("cli-local", UidDaCli), autorizacao.Id,
            autorizacao.Hash)));
        Assert.Equal(EstadoDaAutorizacaoPrevia.Proposta, (await LidaAsync()).Estado);

        Assert.Equal(EstadoDaAutorizacaoPrevia.Ativa,
            (await Autorizacoes(s => s.ConfirmarAsync(pelaCli, autorizacao.Id, autorizacao.Hash)))!.Estado);
        Assert.Null(await Autorizacoes(s => s.PausarAsync(outroUid, autorizacao.Id, null)));
        Assert.Equal(EstadoDaAutorizacaoPrevia.Pausada,
            (await Autorizacoes(s => s.PausarAsync(pelaCli, autorizacao.Id, "pela CLI")))!.Estado);
        Assert.Null(await Autorizacoes(s => s.RetomarAsync(outro, autorizacao.Id)));
        Assert.Equal(EstadoDaAutorizacaoPrevia.Ativa, (await Autorizacoes(s => s.RetomarAsync(pelaCli, autorizacao.Id)))!.Estado);
        Assert.Null(await Autorizacoes(s => s.RevogarAsync(outro, autorizacao.Id, null)));
        Assert.Equal(EstadoDaAutorizacaoPrevia.Ativa, (await LidaAsync()).Estado);
        Assert.Equal(EstadoDaAutorizacaoPrevia.Revogada,
            (await Autorizacoes(s => s.RevogarAsync(Identidades.Resolver("telegram", UsuarioDoTelegram), autorizacao.Id, null)))!.Estado);

        // A autorização continua do dono que a criou; o trigger de imutabilidade não foi afrouxado.
        var lida = await LidaAsync();
        Assert.Equal(("telegram", UsuarioDoTelegram, EstadoDaAutorizacaoPrevia.Revogada), (lida.CanalDoDono, lida.IdDoDono, lida.Estado));

        async Task<T> Autorizacoes<T>(Func<IAutorizacoesPreviasAppService, Task<T>> acao)
        {
            await using var escopo = provider.CreateAsyncScope();
            return await acao(escopo.ServiceProvider.GetRequiredService<IAutorizacoesPreviasAppService>());
        }

        async Task<AutorizacaoPrevia> LidaAsync()
        {
            await using var escopo = provider.CreateAsyncScope();
            return (await escopo.ServiceProvider.GetRequiredService<IAutorizacaoPreviaRepository>().ObterPorIdAsync(autorizacao.Id))!;
        }
    }

    // ---- apoio ----

    // Execução avulsa como a CLI supervisionada a grava: canal cli-local e o UID do SO, com o trabalho na fila.
    private static async Task<Execucao> ExecucaoDaCliAsync(IServiceProvider provider, string chave)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var fila = s.GetRequiredService<IFilaDeTrabalho>();
        var numero = await s.GetRequiredService<IExecucaoRepository>().ReservarNumeroAsync();
        var execucao = new Execucao(numero, TipoDeExecucao.Avulsa, "cli-local", UidDaCli, "{}", null, fila.Agora);
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.ProcessoAvulso, false, PoliticaDeRetomada.ComConfirmacao, fila.Agora);
        await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
        await s.GetRequiredService<IEtapaDaExecucaoRepository>().AdicionarAsync(etapa);
        await fila.EnfileirarAsync(TrabalhoDaFila.AvancarExecucao(execucao, etapa, chave, fila.Agora));
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return execucao;
    }

    // Pedido do dono gravado na raiz (cli-local), como o banco exige do solicitante dono.
    private static async Task<AprovacaoDeAcao> PedidoAsync(IServiceProvider provider, Execucao execucao, string? artefato = null)
    {
        await using var escopo = provider.CreateAsyncScope();
        var pedido = AprovacaoDeAcao.Solicitar(Payload(execucao, artefato), execucao, execucao, null, DateTimeOffset.UtcNow,
            TimeSpan.FromHours(1));
        await escopo.ServiceProvider.GetRequiredService<IAprovacaoDeAcaoRepository>().AdicionarAsync(pedido);
        await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return pedido;
    }

    private static async Task<IReadOnlyList<EventoDeOrquestracao>> EventosAsync(IServiceProvider provider, Guid idExecucao)
    {
        await using var escopo = provider.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<IEventoDeOrquestracaoRepository>().ListarDaExecucaoAsync(idExecucao);
    }

    private static async Task<Execucao> ExecucaoAsync(IServiceProvider provider, Guid id)
    {
        await using var escopo = provider.CreateAsyncScope();
        return (await escopo.ServiceProvider.GetRequiredService<IExecucaoRepository>().ObterPorIdAsync(id))!;
    }
}
