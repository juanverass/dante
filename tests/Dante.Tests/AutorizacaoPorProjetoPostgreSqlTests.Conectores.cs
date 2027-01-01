using Dante.Application.Agentes;
using Dante.Application.Conectores;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #426 (AD-125) contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES): a tentativa de uma demanda que pediu ação em conector
// é retomada numa etapa nova exatamente uma vez quando o último pedido da etapa termina, qualquer que seja o caminho (execução com
// a execução lida antes pelo mesmo escopo, cancelamento pela pausa da autorização do projeto) e mesmo com a varredura depois.
public sealed partial class AutorizacaoPorProjetoPostgreSqlTests
{
    // O escopo que executa a chamada leu a execução EmExecucao ao remontar; durante a chamada, outro escopo conclui a etapa e grava
    // AguardandoAprovacao. A retomada, no escopo da chamada, relê sob a trava e cria uma só etapa nova.
    [PostgreSqlFact]
    public async Task EtapaConcluidaDuranteAChamadaRetomaUmaVezMesmoComAExecucaoLidaAntesNoEscopo()
    {
        await using var banco = await FilaAsync();
        var catalogo = ConectoresComEfeitoTests.Catalogo();
        var resposta = new TaskCompletionSource<RetornoDoConector>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cliente = new ConectoresComEfeitoTests.Cliente { ResponderAsync = (_, _) => resposta.Task };
        await using var provider = Provider(banco.ConnectionString, new RelogioManual(Inicio), configurar: s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IAgentModelCatalog>(new CatalogoDeModelosFixo()));
            s.Replace(ServiceDescriptor.Singleton<ICatalogoDeConectores>(catalogo));
            s.Replace(ServiceDescriptor.Singleton<IClienteMcpDeConectores>(cliente));
        });
        var cenario = await PrepararAsync(provider);
        var (execucao, etapa) = await TentativaDaDemandaAsync(provider, cenario);
        var pedido = await PedidoDaEtapaAsync(provider, execucao, etapa,
            ConectoresComEfeitoTests.Parametros(ConectoresComEfeitoTests.Argumentos), null, null);
        var hash = (await Gateway(provider, g => g.ObterAsync(Dono, pedido)))!.HashCurto;
        Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, (await Gateway(provider, g => g.AprovarAsync(Dono, pedido, hash))).Desfecho);

        await using (var daChamada = provider.CreateAsyncScope())
        {
            var emCurso = daChamada.ServiceProvider.GetRequiredService<IExecucaoDeConectoresAppService>().ExecutarAprovadaAsync(Dono, pedido);
            for (var i = 0; i < 1000 && cliente.Chamadas.Count == 0; i++) await Task.Delay(10);
            Assert.Single(cliente.Chamadas);
            await ConcluirAEtapaAsync(provider, execucao.Id, etapa.Id, EstadoDaExecucao.AguardandoAprovacao);
            resposta.SetResult(new RetornoDoConector("evento criado", false));
            Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, (await emCurso)!.Resultado);
        }

        await AssertRetomadaUmaVezAsync(banco, provider, execucao.Id);
        Assert.Single(cliente.Chamadas);
    }

    // Pausar a autorização cancela o último pedido aberto da etapa, que ela tinha aprovado: a tentativa da demanda que esperava
    // ganha a etapa nova com o desfecho, sem nada executado, e a varredura não cria outra.
    [PostgreSqlFact]
    public async Task PausarAAutorizacaoCancelaOUltimoPedidoERetomaADemandaUmaVezSemExecutar()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var autorizacao = await AutorizarAsync(provider, usos: 5, porDia: 5);
        var (execucao, etapa) = await TentativaDaDemandaAsync(provider, cenario);
        var pedido = await PedidoDaEtapaAsync(provider, execucao, etapa, System.Text.Json.JsonSerializer.Serialize(Conector(1)),
            cenario.Versao, cenario.Hash);
        Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, (await AprovarAsync(provider, pedido)).Desfecho);
        await ConcluirAEtapaAsync(provider, execucao.Id, etapa.Id, EstadoDaExecucao.AguardandoAprovacao);

        Assert.Equal([autorizacao.Id], (await Autorizacoes(provider, s => s.PausarTodasAsync(Dono, "pausa"))).Select(a => a.Id));
        Assert.Equal(EstadoDaAprovacaoDeAcao.Cancelada, (await Gateway(provider, g => g.ObterAsync(Dono, pedido)))!.Estado);
        await AssertRetomadaUmaVezAsync(banco, provider, execucao.Id);
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE iniciada_em IS NOT NULL"));
    }

    // A trava devolve o estado de agora mesmo quando o escopo já tinha a execução rastreada de uma leitura anterior, na mesma instância.
    [PostgreSqlFact]
    public async Task TravarAExecucaoJaLidaNoEscopoReleOEstadoGravadoPorOutro()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var (execucao, etapa) = await TentativaDaDemandaAsync(provider, cenario);
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var lida = await s.GetRequiredService<IExecucaoRepository>().ObterPorIdAsync(execucao.Id);
        Assert.Equal(EstadoDaExecucao.EmExecucao, lida!.Estado);
        await ConcluirAEtapaAsync(provider, execucao.Id, etapa.Id, EstadoDaExecucao.Concluida);
        await s.GetRequiredService<IFilaDeTrabalho>().ExecutarEmTransacaoAsync(async token =>
        {
            var travada = await s.GetRequiredService<IExecucaoRepository>().TravarComAncestraisAsync(execucao.Id, token);
            Assert.Same(lida, travada);
            Assert.Equal(EstadoDaExecucao.Concluida, travada!.Estado);
        });
    }

    // O texto do conector é dado de fora: com NUL (que o PostgreSQL recusa num text) e um emoji logo depois do limite do campo, o
    // desfecho de sucesso, o de erro e o estado da leitura de conferência são gravados, limpos e no limite, sem o pedido ficar
    // EmExecucao; a recuperação não repete nada.
    [PostgreSqlFact]
    public async Task TextoDoConectorComNulEEmojiNoLimiteEGravadoNoSucessoNoErroENaConferenciaSemRepetir()
    {
        await using var banco = await FilaAsync();
        var hostil = "a\0b" + new string('x', AprovacaoDeAcao.TamanhoMaximoDoResultado - 4) + "\U0001F600" + new string('y', 50);
        var catalogo = ConectoresComEfeitoTests.Catalogo(conferencia: "consultar");
        var cliente = new ConectoresComEfeitoTests.Cliente
        {
            Responder = (ferramenta, argumentos) => (ferramenta, argumentos.GetProperty("dia").GetInt32()) switch
            {
                ("criar", 1) => new RetornoDoConector(hostil, false),
                ("criar", 2) => new RetornoDoConector(hostil, true),
                ("criar", _) => throw new FalhaNoConectorException("queda"),
                _ => new RetornoDoConector(hostil, false)
            }
        };
        await using var provider = Provider(banco.ConnectionString, new RelogioManual(Inicio), configurar: s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IAgentModelCatalog>(new CatalogoDeModelosFixo()));
            s.Replace(ServiceDescriptor.Singleton<ICatalogoDeConectores>(catalogo));
            s.Replace(ServiceDescriptor.Singleton<IClienteMcpDeConectores>(cliente));
        });
        var cenario = await PrepararAsync(provider);
        var (execucao, etapa) = await TentativaDaDemandaAsync(provider, cenario);
        var esperados = new[] { ResultadoDaExecucaoDeAcao.Executada, ResultadoDaExecucaoDeAcao.Falhou, ResultadoDaExecucaoDeAcao.Incerta };
        for (var dia = 1; dia <= 3; dia++)
        {
            var pedido = await PedidoDaEtapaAsync(provider, execucao, etapa,
                ConectoresComEfeitoTests.Parametros($$"""{"assunto":"Reunião","dia":{{dia}}}"""), null, null);
            var hash = (await Gateway(provider, g => g.ObterAsync(Dono, pedido)))!.HashCurto;
            Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, (await Gateway(provider, g => g.AprovarAsync(Dono, pedido, hash))).Desfecho);
            await using var escopo = provider.CreateAsyncScope();
            var resultado = await escopo.ServiceProvider.GetRequiredService<IExecucaoDeConectoresAppService>().ExecutarAprovadaAsync(Dono, pedido);
            Assert.Equal(esperados[dia - 1], resultado!.Resultado);
        }

        Assert.Equal(0L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE estado = {(int)EstadoDaAprovacaoDeAcao.EmExecucao}"));
        Assert.Equal(3L, await Escalar(banco, "SELECT count(*) FROM orquestracao.aprovacoes_de_acao WHERE estado IN " +
            $"({(int)EstadoDaAprovacaoDeAcao.Executada}, {(int)EstadoDaAprovacaoDeAcao.Falhou}, {(int)EstadoDaAprovacaoDeAcao.Incerto})"));
        await using (var escopo = provider.CreateAsyncScope())
        {
            var gravados = await escopo.ServiceProvider.GetRequiredService<IAprovacaoDeAcaoRepository>().ListarDaExecucaoAsync(execucao.Id);
            var textos = gravados.SelectMany(a => new[] { a.Resultado, a.Motivo }).OfType<string>()
                .Where(t => t.Contains('x', StringComparison.Ordinal)).ToArray();
            // Sucesso (resultado), erro (motivo com o prefixo) e conferência (resultado com o prefixo).
            Assert.Equal(3, textos.Length);
            Assert.All(textos, t =>
            {
                Assert.DoesNotContain('\0', t);
                Assert.True(t.Length <= AprovacaoDeAcao.TamanhoMaximoDoResultado);
                for (var i = 0; i < t.Length; i++)
                    if (char.IsHighSurrogate(t[i])) Assert.True(i + 1 < t.Length && char.IsLowSurrogate(t[++i]));
                    else Assert.False(char.IsLowSurrogate(t[i]));
            });
        }
        Assert.Equal(["criar", "criar", "criar", "consultar"], cliente.Chamadas.Select(c => c.Ferramenta));
        await Gateway(provider, g => g.RecuperarAposReinicioAsync());
        Assert.Equal(4, cliente.Chamadas.Count);
    }

    // A varredura filtra as prontas antes do limite: com LimiteDaVarredura esperas antigas ainda abertas, a pronta mais nova, que
    // a queda deixou sem retomada, ganha a etapa nova numa só rodada, uma vez, e as abertas continuam esperando.
    [PostgreSqlFact]
    public async Task VarreduraRetomaAProntaDepoisDeUmLoteInteiroDeEsperasAbertas()
    {
        await using var banco = await FilaAsync();
        await using var provider = Criar(banco, new RelogioManual(Inicio));
        var cenario = await PrepararAsync(provider);
        var demanda = await DemandaAsync(provider);
        var abertas = new List<Guid>();
        for (var i = 0; i < EsperaDosPedidosDeConector.LimiteDaVarredura; i++)
            abertas.Add(await EsperaAsync(provider, cenario, demanda, 100 + i, Inicio.AddMinutes(-200 + i), terminal: false));
        var pronta = await EsperaAsync(provider, cenario, demanda, 500, Inicio, terminal: true);

        await Gateway(provider, g => g.ExpirarVencidasAsync());
        Assert.Equal(2L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE id_execucao = '{pronta}'"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila " +
            $"WHERE chave_de_deduplicacao = 'retomar-pedidos:{pronta:N}:1'"));
        await Gateway(provider, g => g.ExpirarVencidasAsync());
        Assert.Equal(2L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE id_execucao = '{pronta}'"));
        Assert.Equal((long)abertas.Count, await Escalar(banco,
            $"SELECT count(*) FROM orquestracao.execucoes WHERE estado = {(int)EstadoDaExecucao.AguardandoAprovacao} AND numero BETWEEN 100 AND 199"));
        Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE chave_de_deduplicacao LIKE 'retomar-pedidos:%'"));
    }

    private static async Task<Guid> DemandaAsync(ServiceProvider provider)
    {
        await using var escopo = provider.CreateAsyncScope();
        return (await escopo.ServiceProvider.GetRequiredService<IDemandasAppService>().CriarAsync(Dono, new NovaDemandaDto("site",
            "Reunião", "Marcar a reunião.", Dante.Domain.Demandas.TipoDeDestinatario.Agente, "codex-dev",
            Dante.Domain.Demandas.OrigemDaDemanda.Pessoa, "reuniao-varredura")
        {
            CriteriosDeAceite = ["Reunião marcada."], Pronta = true
        })).Demanda.Id;
    }

    // Uma tentativa já esperando (AguardandoAprovacao pela espera dos pedidos), com a etapa 1 concluída e um pedido conector.executar
    // dela: pendente (espera aberta) ou já recusado (pronta, como a queda entre o desfecho e a retomada a deixa).
    private static async Task<Guid> EsperaAsync(ServiceProvider provider, Cenario cenario, Guid demanda, long numero,
        DateTimeOffset criada, bool terminal)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var execucao = new Execucao(numero, TipoDeExecucao.Tarefa, Dono.Canal, Dono.IdDoUsuario, "{}", "reunião", criada, cenario.Versao,
            idDemanda: demanda);
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, criada,
            AgentKind.Codex);
        execucao.Iniciar(criada);
        etapa.TornarPronta([]);
        etapa.Iniciar(criada);
        etapa.Concluir(0, criada);
        execucao.AguardarAprovacao(EsperaDosPedidosDeConector.MotivoDaEspera);
        var pedido = AprovacaoDeAcao.Solicitar(PayloadDaAcao.Montar(CatalogoDeAcoes.ExecutarConector, execucao.Id, etapa.Id, null, [],
            SolicitanteDaAcao.Dono(Dono.Canal, Dono.IdDoUsuario),
            ConectoresComEfeitoTests.Parametros($$"""{"assunto":"Reunião","dia":{{numero}}}""")), execucao, execucao, etapa, Inicio);
        await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
        await s.GetRequiredService<IEtapaDaExecucaoRepository>().AdicionarAsync(etapa);
        await s.GetRequiredService<IAprovacaoDeAcaoRepository>().AdicionarAsync(pedido);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        // O banco só aceita o pedido nascendo pendente: a recusa é uma transição gravada depois.
        if (terminal)
        {
            pedido.Recusar(Dono.Canal, Dono.IdDoUsuario, "não", Inicio);
            await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        }
        return execucao.Id;
    }

    // Uma tentativa da demanda do projeto (execução Tarefa raiz ligada a ela) com a etapa 1 em execução.
    private static async Task<(Execucao, EtapaDaExecucao)> TentativaDaDemandaAsync(ServiceProvider provider, Cenario cenario)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        var demanda = (await s.GetRequiredService<IDemandasAppService>().CriarAsync(Dono, new NovaDemandaDto("site", "Reunião",
            "Marcar a reunião.", Dante.Domain.Demandas.TipoDeDestinatario.Agente, "codex-dev", Dante.Domain.Demandas.OrigemDaDemanda.Pessoa,
            "reuniao")
        {
            CriteriosDeAceite = ["Reunião marcada."], Pronta = true
        })).Demanda;
        var execucao = new Execucao(3, TipoDeExecucao.Tarefa, Dono.Canal, Dono.IdDoUsuario, "{}", "reunião", Inicio, cenario.Versao,
            idDemanda: demanda.Id);
        var etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, Inicio,
            AgentKind.Codex);
        execucao.Iniciar(Inicio);
        etapa.TornarPronta([]);
        etapa.Iniciar(Inicio);
        await s.GetRequiredService<IExecucaoRepository>().AdicionarAsync(execucao);
        await s.GetRequiredService<IEtapaDaExecucaoRepository>().AdicionarAsync(etapa);
        await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return (execucao, etapa);
    }

    private static async Task<Guid> PedidoDaEtapaAsync(ServiceProvider provider, Execucao execucao, EtapaDaExecucao etapa,
        string parametros, Guid? versao, string? hash)
    {
        var solicitante = versao is { } id ? SolicitanteDaAcao.Agente(id, hash!) : SolicitanteDaAcao.Dono(Dono.Canal, Dono.IdDoUsuario);
        var pedido = AprovacaoDeAcao.Solicitar(PayloadDaAcao.Montar(CatalogoDeAcoes.ExecutarConector, execucao.Id, etapa.Id, null, [],
            solicitante, parametros), execucao, execucao, etapa, Inicio);
        await GravarAsync(provider, (s, _) => s.GetRequiredService<IAprovacaoDeAcaoRepository>().AdicionarAsync(pedido));
        return pedido.Id;
    }

    // A conclusão da etapa como a fila a grava (execução travada), em outro escopo; a execução vai ao estado esperado.
    private static async Task ConcluirAEtapaAsync(ServiceProvider provider, Guid idExecucao, Guid idEtapa, EstadoDaExecucao esperado)
    {
        await using var escopo = provider.CreateAsyncScope();
        var s = escopo.ServiceProvider;
        await s.GetRequiredService<IFilaDeTrabalho>().ExecutarEmTransacaoAsync(async token =>
        {
            var execucao = (await s.GetRequiredService<IExecucaoRepository>().TravarComAncestraisAsync(idExecucao, token))!;
            var etapa = (await s.GetRequiredService<IEtapaDaExecucaoRepository>().ObterPorIdAsync(idEtapa, token))!;
            etapa.Concluir(0, Inicio);
            var servicos = new EsperaDosPedidosDeConector.Servicos(s.GetRequiredService<IAprovacaoDeAcaoRepository>(),
                s.GetRequiredService<IExecucaoRepository>(), s.GetRequiredService<IEtapaDaExecucaoRepository>(),
                s.GetRequiredService<IEventoDeOrquestracaoRepository>(), s.GetRequiredService<IFilaDeTrabalho>());
            if (!await EsperaDosPedidosDeConector.AoConcluirEtapaAsync(servicos, execucao, etapa, Inicio, token)) execucao.Concluir(Inicio);
            Assert.Equal(esperado, execucao.Estado);
            await s.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync(token);
        });
    }

    // Exatamente uma etapa nova e um trabalho de retomada; a varredura e a recuperação da manutenção não criam outra.
    private static async Task AssertRetomadaUmaVezAsync(Banco banco, ServiceProvider provider, Guid idExecucao)
    {
        async Task Conferir()
        {
            Assert.Equal(2L, await Escalar(banco, $"SELECT count(*) FROM orquestracao.etapas_da_execucao WHERE id_execucao = '{idExecucao}'"));
            Assert.Equal(1L, await Escalar(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila " +
                $"WHERE chave_de_deduplicacao = 'retomar-pedidos:{idExecucao:N}:1'"));
            await using var escopo = provider.CreateAsyncScope();
            var execucao = await escopo.ServiceProvider.GetRequiredService<IExecucaoRepository>().ObterPorIdAsync(idExecucao);
            Assert.Equal(EstadoDaExecucao.Pendente, execucao!.Estado);
        }
        await Conferir();
        await Gateway(provider, g => g.ExpirarVencidasAsync());
        await Gateway(provider, g => g.RecuperarAposReinicioAsync());
        await Conferir();
    }
}
