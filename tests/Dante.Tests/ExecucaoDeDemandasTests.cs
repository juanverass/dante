using Dante.Application.Agentes;
using Dante.Application.Comum;
using Dante.Application.Contextos;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.Mapeamento;
using Dante.Domain.Agentes;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #406 (AD-108): execução de demanda por um agente, sobre as portas em memória de demandas e agentes e um ledger em memória.
// Início numa transação com a versão congelada, recusas antes de qualquer gravação ou processo, pedido de cada tentativa
// montado do banco, entrega com conclusão por critério e a demanda acompanhando o fim da tentativa.
public sealed class ExecucaoDeDemandasTests : IAsyncLifetime
{
    private readonly CadastroDeGruposEmMemoria grupos = new(new CadastroDeAgentesEmMemoria());
    private readonly DemandasEmMemoria.Loja loja = new();
    private readonly LedgerEmMemoria ledger = new();
    private ServiceProvider provider = null!;
    private ICadastroDeAgentesAppService agentes = null!;
    private IProjetosOperacionaisAppService projetos = null!;
    private IDemandasAppService demandas = null!;
    private DemandasEmMemoria sessao = null!;
    private ExecucaoDeDemandasAppService execucao = null!;

    private static readonly ProprietarioDaExecucao Dono = DemandasEmMemoria.Dono;
    private static readonly JobExecutionContext Geral = JobExecutionContext.General("/tmp/dante-geral");
    private static readonly DateTimeOffset Agora = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        provider = grupos.Provider();
        agentes = provider.GetRequiredService<ICadastroDeAgentesAppService>();
        await CadastroDeGruposAppServiceTests.CriarAgentesAsync(agentes);
        await provider.GetRequiredService<ICadastroDeGruposAppService>()
            .CriarAsync(new NovoGrupoDto("eng", CadastroDeGruposAppServiceTests.Configuracao(), 1));
        await agentes.CriarAsync(new NovoAgenteDto("pesquisador", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Claude, Modelo = "opus", Capacidades = [CapacidadeDoAgente.Pesquisar]
        }, 1));
        await agentes.CriarAsync(new NovoAgenteDto("analista", new ConfiguracaoDoAgenteDto
        {
            Driver = AgentKind.Codex, Capacidades = [CapacidadeDoAgente.Pesquisar], Repositorios = ["@dante"]
        }, 1));
        (projetos, demandas) = DemandasEmMemoria.Servicos(loja, grupos);
        sessao = new DemandasEmMemoria(loja);
        execucao = new ExecucaoDeDemandasAppService(sessao, sessao, sessao, agentes, ledger, ledger, ledger, ledger,
            grupos.Agentes, grupos.Agentes, provider.GetRequiredService<IMapsterTypeAdapter>(), sessao);
        await projetos.CriarAsync(Dono, new NovoProjetoOperacionalDto("pesquisa", "Pesquisa de mercado")
        {
            Agentes = ["pesquisador", "analista"], Grupos = ["eng"]
        });
        await projetos.CriarAsync(Dono, new NovoProjetoOperacionalDto("site", "Site")
        {
            AliasesDeRepositorio = ["@dante"], Agentes = ["pesquisador", "analista"]
        });
    }

    public async Task DisposeAsync() => await provider.DisposeAsync();

    private async Task<string> DemandaAsync(string chave, string destinatario = "pesquisador", string projeto = "pesquisa",
        TipoDeDestinatario tipo = TipoDeDestinatario.Agente, bool pronta = true)
    {
        var criada = await demandas.CriarAsync(Dono, new NovaDemandaDto(projeto, "Concorrentes", "Liste três concorrentes.",
            tipo, destinatario, OrigemDaDemanda.Pessoa, chave)
        {
            CriteriosDeAceite = ["Três nomes.", "Uma fonte por nome."],
            Pronta = pronta
        });
        return criada.Demanda.Codigo;
    }

    private async Task<DemandaIniciadaDto> IniciarAsync(string codigo, JobExecutionContext? contexto = null, long numero = 101)
    {
        var preparo = await execucao.PrepararAsync(Dono, codigo);
        return await execucao.IniciarAsync(Dono, codigo, preparo.Versao.Id, numero, contexto ?? Geral);
    }

    private Demanda Lida(string codigo) => loja.Demandas.Single(demanda => demanda.Codigo == codigo);

    [Fact]
    public async Task IniciarCriaExecucaoEtapaEventoETrabalhoComAVersaoCongeladaEADemandaEmExecucao()
    {
        var codigo = await DemandaAsync("d-1");
        var preparo = await execucao.PrepararAsync(Dono, codigo);
        Assert.Equal(("pesquisador", AgentKind.Claude, (string?)null), (preparo.Handle, preparo.Driver, preparo.AliasDoRepositorio));

        var iniciada = await execucao.IniciarAsync(Dono, codigo, preparo.Versao.Id, 101, Geral);

        Assert.Equal(("E101", codigo), (iniciada.CodigoDaExecucao, iniciada.CodigoDaDemanda));
        var criada = Assert.Single(ledger.Execucoes);
        Assert.Equal((TipoDeExecucao.Tarefa, preparo.Versao.Id, (Guid?)Lida(codigo).Id, "telegram", 42L),
            (criada.Tipo, criada.IdVersaoDoAgente!.Value, criada.IdDemanda, criada.Canal, criada.IdDoUsuarioNoCanal));
        Assert.Equal("Liste três concorrentes.", criada.Objetivo);
        var etapa = Assert.Single(ledger.Etapas);
        Assert.Equal((1, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica, AgentKind.Claude, "opus"),
            (etapa.Numero, etapa.Tipo, etapa.Escrita, etapa.PoliticaDeRetomada, etapa.Agente!.Value, etapa.Modelo));
        var trabalho = Assert.Single(ledger.Trabalhos);
        Assert.Equal(($"demanda:{Lida(codigo).Id:N}:101", criada.Id, etapa.Id),
            (trabalho.ChaveDeDeduplicacao, trabalho.IdExecucao!.Value, trabalho.IdEtapa!.Value));
        Assert.Equal(TipoDeEventoDeOrquestracao.ExecucaoCriada, Assert.Single(ledger.Eventos).Tipo);
        Assert.Contains(codigo, ledger.Eventos[0].Dados);
        Assert.Equal(EstadoDaDemanda.EmExecucao, Lida(codigo).Estado);

        // Em execução, a demanda não começa de novo.
        await Assert.ThrowsAsync<InvalidOperationException>(() => execucao.PrepararAsync(Dono, codigo));
    }

    [Fact]
    public async Task AgenteDesativadoSemAcessoOuForaDaFormaERecusadoAntesDeGravar()
    {
        var semRepositorio = await DemandaAsync("d-1");
        var codexSemRepositorio = await DemandaAsync("d-2", "analista");
        var semConcessao = await DemandaAsync("d-3", projeto: "site");
        var paraGrupo = await DemandaAsync("d-4", "eng", tipo: TipoDeDestinatario.Grupo);
        var rascunho = await DemandaAsync("d-5", pronta: false);

        Assert.Contains("leitura isolada", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            execucao.PrepararAsync(Dono, codexSemRepositorio))).Message);
        Assert.Contains("não tem concessão para @dante", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            execucao.PrepararAsync(Dono, semConcessao))).Message);
        Assert.Equal(ExecucaoDeDemandasAppService.RecusaDeGrupo, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            execucao.PrepararAsync(Dono, paraGrupo))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => execucao.PrepararAsync(Dono, rascunho));
        // De outro dono é inexistente.
        Assert.Contains("não existe", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            execucao.PrepararAsync(DemandasEmMemoria.OutroDono, semRepositorio))).Message);
        // Contexto que não é o do projeto.
        var preparo = await execucao.PrepararAsync(Dono, semRepositorio);
        await Assert.ThrowsAsync<InvalidOperationException>(() => execucao.IniciarAsync(Dono, semRepositorio,
            preparo.Versao.Id, 101, JobExecutionContext.Repository("@dante", "/repos/dante")));

        // Desativado entre o preparo e o início: nada é gravado.
        await agentes.DesativarAsync("pesquisador");
        await Assert.ThrowsAsync<InvalidOperationException>(() => execucao.IniciarAsync(Dono, semRepositorio,
            preparo.Versao.Id, 101, Geral));
        Assert.Empty(ledger.Execucoes);
        Assert.Empty(ledger.Trabalhos);
        Assert.Equal(EstadoDaDemanda.Pronta, Lida(semRepositorio).Estado);
    }

    [Fact]
    public async Task CodexComRepositorioConcedidoIniciaNoContextoDoAlias()
    {
        var codigo = await DemandaAsync("d-1", "analista", "site");
        var preparo = await execucao.PrepararAsync(Dono, codigo);
        Assert.Equal((AgentKind.Codex, "@dante"), (preparo.Driver, preparo.AliasDoRepositorio));
        // O workspace geral não é o contexto do projeto com repositório.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            execucao.IniciarAsync(Dono, codigo, preparo.Versao.Id, 101, Geral));
        await execucao.IniciarAsync(Dono, codigo, preparo.Versao.Id, 101,
            JobExecutionContext.Repository("@dante", "/repos/dante"));
        var pedido = await execucao.ObterPedidoAsync(Assert.Single(ledger.Execucoes).Id);
        Assert.Null(pedido.Recusa);
        Assert.False(pedido.SemRepositorio);
        Assert.Contains("@dante", pedido.Contexto);
    }

    [Fact]
    public async Task PedidoDeCadaTentativaVemDoBancoERecusaAgenteDesativadoDepoisDoInicio()
    {
        var codigo = await DemandaAsync("d-1");
        var iniciada = await IniciarAsync(codigo);
        // Uma versão nova depois do início não substitui a congelada.
        var congelada = Assert.Single(ledger.Execucoes).IdVersaoDoAgente;
        await agentes.EditarAsync("pesquisador", new AlteracaoDoAgenteDto { Instrucoes = "Cite as fontes." }, 1);

        var pedido = await execucao.ObterPedidoAsync(iniciada.IdExecucao);
        Assert.Null(pedido.Recusa);
        Assert.Equal((codigo, "Concorrentes", "Liste três concorrentes.", "pesquisador", congelada, 42L, true),
            (pedido.CodigoDaDemanda, pedido.Titulo, pedido.Objetivo, pedido.Handle, (Guid?)pedido.Versao!.Id,
             pedido.IdDoUsuarioNoCanal, pedido.SemRepositorio));
        Assert.Equal(["Três nomes.", "Uma fonte por nome."], pedido.CriteriosDeAceite);
        var prompt = ConclusaoDaDemanda.Prompt(pedido);
        Assert.Contains("1. Três nomes.", prompt);
        Assert.Contains("2: ATENDIDO | justificativa", prompt);
        Assert.EndsWith(ConclusaoDaDemanda.Fechamento, prompt);

        await agentes.DesativarAsync("pesquisador");
        Assert.NotNull((await execucao.ObterPedidoAsync(iniciada.IdExecucao)).Recusa);
        await agentes.ReativarAsync("pesquisador");
        Assert.Null((await execucao.ObterPedidoAsync(iniciada.IdExecucao)).Recusa);
        // Sem acesso ao projeto depois do início (o projeto foi arquivado não é possível com demanda aberta; o agente saiu
        // da demanda não é possível pelo banco): a demanda fora de execução recusa a tentativa.
        Lida(codigo).AguardarPessoa("conferir", Agora);
        Assert.Contains("não está em execução", (await execucao.ObterPedidoAsync(iniciada.IdExecucao)).Recusa);
    }

    // #426 (AD-125): a montagem real do pedido da etapa retomada leva, da tentativa, só os pedidos conector.executar já
    // terminais, dos mais antigos para os mais novos, com código, conector, ferramenta, estado, motivo e resultado gravados.
    // Pedido em aberto, outra ação protegida e pedido de outra execução ficam de fora.
    [Fact]
    public async Task PedidoDaEtapaRetomadaLevaOsDesfechosTerminaisDosPedidosDeConectorDaTentativaEmOrdem()
    {
        var codigo = await DemandaAsync("d-1");
        var iniciada = await IniciarAsync(codigo);
        var tentativa = Assert.Single(ledger.Execucoes);
        var outra = new Execucao(2, TipoDeExecucao.Avulsa, tentativa.Canal, tentativa.IdDoUsuarioNoCanal, "{}", null, Agora);
        var gravadas = new List<AprovacaoDeAcao>();
        var decisao = Agora.AddMinutes(30);

        AprovacaoDeAcao Conector(Execucao execucao, int minuto, string ferramenta, Action<AprovacaoDeAcao, PayloadDaAcao>? desfecho = null)
        {
            var parametros = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["argumentos"] = $$"""{"minuto":{{minuto}}}""", ["catalogo_hash"] = new string('a', 64), ["conector"] = "agenda",
                ["ferramenta"] = ferramenta
            });
            var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.ExecutarConector, execucao.Id, null, null, [],
                SolicitanteDaAcao.Dono(execucao.Canal, execucao.IdDoUsuarioNoCanal), parametros);
            var aprovacao = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, Agora.AddMinutes(minuto));
            desfecho?.Invoke(aprovacao, payload);
            gravadas.Add(aprovacao);
            return aprovacao;
        }
        void Iniciar(AprovacaoDeAcao a, PayloadDaAcao payload)
        {
            a.Aprovar(a.CanalDoDono, a.IdDoDono, a.Hash, decisao);
            Assert.Equal(InicioDaExecucaoDaAcao.Iniciada, a.IniciarExecucao(payload, decisao));
        }

        // Gravadas fora de ordem: a ordem do pedido é a da criação.
        var incerto = Conector(tentativa, 5, "criar", (a, p) => { Iniciar(a, p); a.MarcarIncerta("o Worker caiu durante a chamada", "evento existe", decisao); });
        var executado = Conector(tentativa, 1, "criar", (a, p) => { Iniciar(a, p); a.Concluir("evento criado", decisao); });
        var falhou = Conector(tentativa, 3, "remover", (a, p) => { Iniciar(a, p); a.Falhar("o conector recusou", decisao); });
        var recusado = Conector(tentativa, 2, "criar", (a, _) => a.Recusar(a.CanalDoDono, a.IdDoDono, "não agora", decisao));
        var cancelado = Conector(tentativa, 4, "criar", (a, p) =>
        {
            a.Aprovar(a.CanalDoDono, a.IdDoDono, a.Hash, decisao);
            Assert.Equal(InicioDaExecucaoDaAcao.PayloadAlterado, a.IniciarExecucao(PayloadDaAcao.Montar(CatalogoDeAcoes.ExecutarConector,
                tentativa.Id, null, null, [], SolicitanteDaAcao.Dono(tentativa.Canal, tentativa.IdDoUsuarioNoCanal),
                ConectoresComEfeitoTests.Parametros("{}")), decisao));
        });
        Conector(tentativa, 6, "criar");
        Conector(tentativa, 7, "criar", (a, _) => a.Aprovar(a.CanalDoDono, a.IdDoDono, a.Hash, decisao));
        Conector(tentativa, 8, "criar", Iniciar);
        Conector(outra, 0, "criar", (a, p) => { Iniciar(a, p); a.Concluir("de outra execução", decisao); });
        var artefato = AprovacaoDeAcao.Solicitar(AprovacaoDeAcaoDominioTests.Payload(tentativa), tentativa, tentativa, null, Agora);
        artefato.Recusar(artefato.CanalDoDono, artefato.IdDoDono, "não", decisao);
        gravadas.Add(artefato);

        var repositorio = Falso<IAprovacaoDeAcaoRepository>.Criar((m, argumentos) => m.Name ==
            nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync)
            ? Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>(gravadas.Where(a => a.IdExecucao == (Guid)argumentos[0]!).ToArray())
            : throw new NotSupportedException(m.Name));
        var comAprovacoes = new ExecucaoDeDemandasAppService(sessao, sessao, sessao, agentes, ledger, ledger, ledger, ledger,
            grupos.Agentes, grupos.Agentes, provider.GetRequiredService<IMapsterTypeAdapter>(), sessao, repositorio.Servico);

        var pedido = await comAprovacoes.ObterPedidoAsync(iniciada.IdExecucao);

        Assert.Null(pedido.Recusa);
        Assert.Equal(new[]
        {
            new DesfechoDePedidoDeConectorDto(Application.Conectores.PedidoDeConectorDto.CodigoDe(executado.Id), "agenda", "criar", "Executada",
                null, "evento criado"),
            new DesfechoDePedidoDeConectorDto(Application.Conectores.PedidoDeConectorDto.CodigoDe(recusado.Id), "agenda", "criar", "Recusada",
                "não agora", null),
            new DesfechoDePedidoDeConectorDto(Application.Conectores.PedidoDeConectorDto.CodigoDe(falhou.Id), "agenda", "remover", "Falhou",
                "o conector recusou", null),
            new DesfechoDePedidoDeConectorDto(Application.Conectores.PedidoDeConectorDto.CodigoDe(cancelado.Id), "agenda", "criar", "Cancelada",
                cancelado.Motivo, null),
            new DesfechoDePedidoDeConectorDto(Application.Conectores.PedidoDeConectorDto.CodigoDe(incerto.Id), "agenda", "criar", "Incerto",
                "o Worker caiu durante a chamada", "evento existe")
        }, pedido.DesfechosDosPedidos);
        Assert.NotNull(cancelado.Motivo);
        // O prompt da etapa leva os cinco, como dado.
        var prompt = ConclusaoDaDemanda.Prompt(pedido);
        Assert.Contains("estado \"Incerto\"; motivo: \"o Worker caiu durante a chamada\"; resultado: \"evento existe\"\n", prompt);
        Assert.DoesNotContain("de outra execução", prompt);
        Assert.Equal((nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync), (object?)iniciada.IdExecucao),
            (Assert.Single(repositorio.Chamadas).Metodo, Assert.Single(repositorio.Chamadas).Argumentos[0]));
    }

    [Fact]
    public async Task EntregaComTodosOsCriteriosAtendidosGravaOResultadoUmaVezEConcluiADemanda()
    {
        var codigo = await DemandaAsync("d-1");
        await IniciarAsync(codigo);
        var tentativa = Encerrar(EstadoDaExecucao.Concluida);
        var entrega = ConclusaoDaDemanda.Interpretar(
            "A, B e C.\n<<<CONCLUSAO\n1: ATENDIDO | três nomes\n2: ATENDIDO | fontes citadas\nCONCLUSAO>>>", 2);

        await EncerramentoDaDemanda.AoEncerrarAsync(sessao, ledger, tentativa, entrega, Agora, default);

        Assert.Equal(EstadoDaDemanda.Concluida, Lida(codigo).Estado);
        var evento = Assert.Single(ledger.Eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.ResultadoDaDemandaRegistrado);
        Assert.Equal(tentativa.Id, evento.IdExecucao);
        var resultado = await execucao.ObterResultadoAsync(Dono, codigo);
        Assert.NotNull(resultado);
        Assert.Equal(("A, B e C.", "E101", true), (resultado!.Resultado, resultado.CodigoDaExecucao,
            resultado.TodosOsCriteriosAtendidos));
        Assert.Equal([(1, true, "três nomes"), (2, true, "fontes citadas")],
            resultado.Conclusoes!.Select(c => (c.Numero, c.Atendido, c.Justificativa)));

        // A demanda já saiu de EmExecucao: um segundo encerramento não grava outro resultado.
        await EncerramentoDaDemanda.AoEncerrarAsync(sessao, ledger, tentativa, entrega, Agora, default);
        Assert.Single(ledger.Eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.ResultadoDaDemandaRegistrado);
    }

    [Theory]
    [InlineData("A e B.\n<<<CONCLUSAO\n1: ATENDIDO | ok\n2: NAO_ATENDIDO | sem fonte\nCONCLUSAO>>>",
        "Critérios não atendidos segundo o agente: 2.")]
    [InlineData("A e B, sem o bloco.", "no formato pedido")]
    [InlineData("A chave é sk-abcdefghijklmnopqrstuvwxyz.\n<<<CONCLUSAO\n1: ATENDIDO | ok\n2: ATENDIDO | ok\nCONCLUSAO>>>",
        "parece conter credencial")]
    [InlineData("<<<CONCLUSAO\n1: ATENDIDO | ok\n2: ATENDIDO | ok\nCONCLUSAO>>>", "sem resultado")]
    public async Task EntregaIncompletaLevaAAguardandoPessoaComMotivo(string resposta, string motivo)
    {
        var codigo = await DemandaAsync("d-1");
        await IniciarAsync(codigo);
        await EncerramentoDaDemanda.AoEncerrarAsync(sessao, ledger, Encerrar(EstadoDaExecucao.Concluida),
            ConclusaoDaDemanda.Interpretar(resposta, 2), Agora, default);

        Assert.Equal(EstadoDaDemanda.AguardandoPessoa, Lida(codigo).Estado);
        Assert.Contains(motivo, Lida(codigo).Motivo);
        var resultado = await execucao.ObterResultadoAsync(Dono, codigo);
        Assert.False(resultado!.TodosOsCriteriosAtendidos);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwxyz", resultado.Resultado);

        // AguardandoPessoa volta a ser iniciada numa tentativa nova.
        var segunda = await IniciarAsync(codigo, numero: 102);
        Assert.Equal(("E102", EstadoDaDemanda.EmExecucao), (segunda.CodigoDaExecucao, Lida(codigo).Estado));
    }

    [Theory]
    [InlineData(EstadoDaExecucao.Falhou, "falhou: sessão recusada")]
    [InlineData(EstadoDaExecucao.Cancelada, "foi cancelada: Cancelada pelo dono.")]
    [InlineData(EstadoDaExecucao.Concluida, "terminou sem resultado")]
    public async Task FalhaCancelamentoOuFimSemEntregaLevamAAguardandoPessoaSemResultado(EstadoDaExecucao fim, string motivo)
    {
        var codigo = await DemandaAsync("d-1");
        await IniciarAsync(codigo);
        await EncerramentoDaDemanda.AoEncerrarAsync(sessao, ledger, Encerrar(fim), null, Agora, default);

        Assert.Equal(EstadoDaDemanda.AguardandoPessoa, Lida(codigo).Estado);
        Assert.Contains(motivo, Lida(codigo).Motivo);
        Assert.Null(await execucao.ObterResultadoAsync(Dono, codigo));
    }

    [Fact]
    public async Task DemandaCanceladaNaoRecebeResultadoEExecucaoSemDemandaNaoConta()
    {
        var codigo = await DemandaAsync("d-1");
        await IniciarAsync(codigo);
        Lida(codigo).Cancelar("mudou o escopo", Agora);
        await EncerramentoDaDemanda.AoEncerrarAsync(sessao, ledger, Encerrar(EstadoDaExecucao.Concluida),
            new EntregaDaDemandaDto("tarde", null), Agora, default);
        Assert.Equal((EstadoDaDemanda.Cancelada, "mudou o escopo"), (Lida(codigo).Estado, Lida(codigo).Motivo));
        Assert.DoesNotContain(ledger.Eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.ResultadoDaDemandaRegistrado);

        // A /tarefa comum não tem demanda: o encerramento não a toca, nem exige a porta.
        var tarefa = new Execucao(200, TipoDeExecucao.Tarefa, "telegram", 42, "{}", null, Agora, Guid.NewGuid());
        tarefa.Iniciar(Agora);
        tarefa.Concluir(Agora);
        await EncerramentoDaDemanda.AoEncerrarAsync(null, ledger, tarefa, null, Agora, default);
    }

    [Fact]
    public async Task CancelarDemandaEmExecucaoPedeAntesOCancelamentoDaTentativaComAutorEMotivo()
    {
        var codigo = await DemandaAsync("d-1");
        await IniciarAsync(codigo);

        // Sem o controle das execuções, nada é cancelado.
        Assert.Contains("nada foi cancelado", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            demandas.CancelarAsync(Dono, codigo, "mudou o escopo"))).Message);
        Assert.Equal(EstadoDaDemanda.EmExecucao, Lida(codigo).Estado);

        var controle = new ControleQueRegistra();
        var comControle = new DemandasAppService(sessao, sessao, sessao, sessao, null, ledger, controle);
        var cancelada = await comControle.CancelarAsync(Dono, codigo, "mudou o escopo");

        Assert.Equal((Dono, "E101", "mudou o escopo"), Assert.Single(controle.Pedidos));
        Assert.Equal((EstadoDaDemanda.Cancelada, "mudou o escopo"), (cancelada.Estado, cancelada.Motivo));
        // Pronta, sem tentativa aberta: cancela sem pedir nada à fila.
        var pronta = await DemandaAsync("d-2");
        await comControle.CancelarAsync(Dono, pronta, null);
        Assert.Single(controle.Pedidos);
    }

    [Fact]
    public void ConclusaoSoValeNaFormaPedidaComCadaCriterioUmaVez()
    {
        var valida = ConclusaoDaDemanda.Interpretar(
            "Texto.\n<<<CONCLUSAO\n2: não_atendido | falta\n1) ATENDIDO\nCONCLUSAO>>>", 2);
        Assert.Equal("Texto.", valida.Resultado);
        Assert.Equal([(1, true, ""), (2, false, "falta")],
            valida.Conclusoes!.Select(c => (c.Numero, c.Atendido, c.Justificativa)));
        Assert.False(ConclusaoDaDemanda.TodosAtendidos(valida, 2));

        // Falta, repete, sobra, linha fora da forma ou texto depois do bloco: sem conclusão, com o texto preservado.
        foreach (var bloco in new[]
                 {
                     "1: ATENDIDO", "1: ATENDIDO\n1: ATENDIDO", "1: ATENDIDO\n2: ATENDIDO\n3: ATENDIDO",
                     "1: ATENDIDO\n2: talvez"
                 })
            Assert.Null(ConclusaoDaDemanda.Interpretar($"Texto.\n<<<CONCLUSAO\n{bloco}\nCONCLUSAO>>>", 2).Conclusoes);
        var depois = ConclusaoDaDemanda.Interpretar("Texto.\n<<<CONCLUSAO\n1: ATENDIDO\n2: ATENDIDO\nCONCLUSAO>>>\nP.S.", 2);
        Assert.Null(depois.Conclusoes);
        Assert.Contains("P.S.", depois.Resultado);
        // O último bloco vale; o resultado é cortado no máximo só depois da inspeção, na entrega segura.
        var longo = ConclusaoDaDemanda.Interpretar(new string('x', ConclusaoDaDemanda.TamanhoMaximoDoResultado + 10), 1);
        Assert.Equal(ConclusaoDaDemanda.TamanhoMaximoDoResultado + 10, longo.Resultado.Length);
        Assert.Equal(ConclusaoDaDemanda.TamanhoMaximoDoResultado,
            ConclusaoDaDemanda.Segura(longo, out var protegida).Resultado.Length);
        Assert.False(protegida);
        Assert.Null(ConclusaoDaDemanda.Interpretar(null, 1).Conclusoes);
    }

    // Texto que o JSON expande (aspas, barra, controle, acento, emoji em par substituto), sem parecer credencial.
    private static string Expansivo(int tamanho, char marca)
    {
        var texto = new System.Text.StringBuilder();
        var pedaco = $"\"\\\u0001ção😀{marca} ";
        while (texto.Length + pedaco.Length <= tamanho) texto.Append(pedaco);
        return texto.Append(marca, tamanho - texto.Length).ToString();
    }

    private async Task<string> DemandaComCriteriosAsync(string chave, int quantidade)
    {
        var criada = await demandas.CriarAsync(Dono, new NovaDemandaDto("pesquisa", "Relatório", "Escreva o relatório.",
            TipoDeDestinatario.Agente, "pesquisador", OrigemDaDemanda.Pessoa, chave)
        {
            CriteriosDeAceite = [.. Enumerable.Range(1, quantidade).Select(i => $"Critério {i}.")],
            Pronta = true
        });
        return criada.Demanda.Codigo;
    }

    [Theory]
    [InlineData(1, 4000, 10)]
    [InlineData(Demanda.MaximoDeCriterios, ConclusaoDaDemanda.TamanhoMaximoDoResultado,
        ConclusaoDaDemanda.TamanhoMaximoDaJustificativa)]
    public async Task ResultadoNosLimitesDocumentadosEGravadoEmPartesEConsultadoInteiro(int criterios, int tamanho,
        int justificativa)
    {
        var codigo = await DemandaComCriteriosAsync("d-limite", criterios);
        await IniciarAsync(codigo);
        var resultado = Expansivo(tamanho, 'r');
        var justificativas = Enumerable.Range(1, criterios).Select(i => Expansivo(justificativa, (char)('a' + i % 26)))
            .ToArray();
        var bloco = string.Join('\n', justificativas.Select((texto, i) => $"{i + 1}: ATENDIDO | {texto}"));
        var entrega = ConclusaoDaDemanda.Interpretar($"{resultado}\n<<<CONCLUSAO\n{bloco}\nCONCLUSAO>>>", criterios);

        await EncerramentoDaDemanda.AoEncerrarAsync(sessao, ledger, Encerrar(EstadoDaExecucao.Concluida), entrega, Agora,
            default);

        Assert.Equal(EstadoDaDemanda.Concluida, Lida(codigo).Estado);
        // Um único resultado, com partes que cabem, cada uma, no limite dos dados do evento.
        Assert.Single(ledger.Eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.ResultadoDaDemandaRegistrado);
        var partes = ledger.Eventos.Where(e => e.Tipo == TipoDeEventoDeOrquestracao.TrechoDoResultadoDaDemanda).ToArray();
        Assert.NotEmpty(partes);
        Assert.All(ledger.Eventos, e => Assert.True(e.Dados is null || e.Dados.Length <= EventoDeOrquestracao.TamanhoMaximoDosDados));
        var lido = await execucao.ObterResultadoAsync(Dono, codigo);
        Assert.Equal(resultado.Trim(), lido!.Resultado);
        Assert.True(lido.TodosOsCriteriosAtendidos);
        Assert.Equal(justificativas.Select(texto => texto.Trim()), lido.Conclusoes!.Select(c => c.Justificativa));

        // Uma parte faltando ou adulterada não vira um resultado parcial.
        ledger.Eventos.Remove(partes[^1]);
        Assert.Null(await execucao.ObterResultadoAsync(Dono, codigo));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CredencialQueAtravessaOLimiteEReconhecidaAntesDoCorteEADemandaAguardaPessoa(bool naJustificativa)
    {
        const string chave = "sk-abcdefghijklmnopqrstuvwxyz";
        var codigo = await DemandaAsync("d-1");
        await IniciarAsync(codigo);
        var justificativa = naJustificativa
            ? new string('j', ConclusaoDaDemanda.TamanhoMaximoDaJustificativa - 10) + " " + chave : "ok";
        var resultado = naJustificativa ? "A, B e C."
            : new string('r', ConclusaoDaDemanda.TamanhoMaximoDoResultado - 10) + " " + chave;
        var entrega = ConclusaoDaDemanda.Interpretar(
            $"{resultado}\n<<<CONCLUSAO\n1: ATENDIDO | {justificativa}\n2: ATENDIDO | ok\nCONCLUSAO>>>", 2);

        Assert.True(ConclusaoDaDemanda.Segura(entrega, out var protegida).Resultado == ConclusaoDaDemanda.ConteudoProtegido);
        Assert.True(protegida);
        await EncerramentoDaDemanda.AoEncerrarAsync(sessao, ledger, Encerrar(EstadoDaExecucao.Concluida), entrega, Agora,
            default);

        Assert.Equal(EstadoDaDemanda.AguardandoPessoa, Lida(codigo).Estado);
        Assert.Contains("parece conter credencial", Lida(codigo).Motivo);
        Assert.All(ledger.Eventos, e => Assert.DoesNotContain("sk-abcdef", e.Dados ?? ""));
        var lido = await execucao.ObterResultadoAsync(Dono, codigo);
        Assert.Equal((ConclusaoDaDemanda.ConteudoProtegido, false), (lido!.Resultado, lido.TodosOsCriteriosAtendidos));
        Assert.Null(lido.Conclusoes);
    }

    [Fact]
    public async Task FalhaDaExecucaoComTextoDeCredencialNaoChegaAoMotivoDaDemanda()
    {
        var codigo = await DemandaAsync("d-1");
        await IniciarAsync(codigo);
        var tentativa = ledger.Execucoes.Last();
        tentativa.Iniciar(Agora);
        tentativa.Falhar("CLI: sk-abcdefghijklmnopqrstuvwxyz recusada", Agora);

        await EncerramentoDaDemanda.AoEncerrarAsync(sessao, ledger, tentativa, null, Agora, default);

        Assert.Equal(EstadoDaDemanda.AguardandoPessoa, Lida(codigo).Estado);
        Assert.DoesNotContain("sk-", Lida(codigo).Motivo);
        Assert.Contains(ConclusaoDaDemanda.ConteudoProtegido, Lida(codigo).Motivo);
    }

    [Fact]
    public async Task MotivoRecusadoNaoPedeCancelamentoNemMudaADemanda()
    {
        var codigo = await DemandaAsync("d-1");
        await IniciarAsync(codigo);
        var controle = new ControleQueRegistra();
        var comControle = new DemandasAppService(sessao, sessao, sessao, sessao, null, ledger, controle);

        await Assert.ThrowsAsync<ArgumentException>(() => comControle.CancelarAsync(Dono, codigo,
            new string('m', Demanda.TamanhoMaximoDoMotivo + 1)));
        await Assert.ThrowsAsync<ArgumentException>(() => comControle.CancelarAsync(Dono, codigo,
            "token=sk-abcdefghijklmnopqrstuvwxyz"));

        Assert.Empty(controle.Pedidos);
        Assert.Equal(EstadoDaDemanda.EmExecucao, Lida(codigo).Estado);
        Assert.False(ledger.Execucoes.Single().Terminal);
        // No limite, vale.
        var cancelada = await comControle.CancelarAsync(Dono, codigo, new string('m', Demanda.TamanhoMaximoDoMotivo));
        Assert.Equal(EstadoDaDemanda.Cancelada, cancelada.Estado);
        Assert.Single(controle.Pedidos);
    }

    [Fact]
    public async Task ProntaQueComecaDuranteOCancelamentoTemATentativaCanceladaComAutorEMotivo()
    {
        var codigo = await DemandaAsync("d-1");
        var lida = Lida(codigo);
        var noBanco = Copia(lida);
        var controle = new ControleQueRegistra();
        // Entre a leitura (Pronta) e a gravação, outro escopo inicia a demanda: a gravação perde para a revisão nova.
        var unidade = new UnidadeComCorrida(sessao, () =>
        {
            noBanco.Iniciar([], Agora);
            Trocar(lida, noBanco);
            ledger.Execucoes.Add(new Execucao(101, TipoDeExecucao.Tarefa, "telegram", 42, "{}", null, Agora,
                Guid.NewGuid(), idDemanda: lida.Id));
        });
        var servico = new DemandasAppService(sessao, sessao, sessao, unidade, null, ledger, controle);

        var cancelada = await servico.CancelarAsync(Dono, codigo, "mudou o escopo");

        Assert.Equal(1, unidade.Corridas);
        Assert.Equal((Dono, "E101", "mudou o escopo"), Assert.Single(controle.Pedidos));
        Assert.Equal((EstadoDaDemanda.Cancelada, "mudou o escopo"), (cancelada.Estado, cancelada.Motivo));
    }

    [Fact]
    public async Task TentativaNovaQueSubstituiAAnteriorDuranteOCancelamentoTambemRecebeOPedido()
    {
        var codigo = await DemandaAsync("d-1");
        await IniciarAsync(codigo);
        var lida = Lida(codigo);
        var noBanco = Copia(lida);
        var controle = new ControleQueRegistra();
        // A primeira tentativa termina e uma nova começa antes da gravação do cancelamento.
        var unidade = new UnidadeComCorrida(sessao, () =>
        {
            var primeira = ledger.Execucoes.Single();
            primeira.Iniciar(Agora);
            primeira.Falhar("sessão recusada", Agora);
            noBanco.AguardarPessoa("conferir", Agora);
            noBanco.Retomar(Agora);
            Trocar(lida, noBanco);
            ledger.Execucoes.Add(new Execucao(102, TipoDeExecucao.Tarefa, "telegram", 42, "{}", null, Agora,
                Guid.NewGuid(), idDemanda: lida.Id));
        });
        var servico = new DemandasAppService(sessao, sessao, sessao, unidade, null, ledger, controle);

        var cancelada = await servico.CancelarAsync(Dono, codigo, "mudou o escopo");

        Assert.Equal(["E101", "E102"], controle.Pedidos.Select(pedido => pedido.Item2));
        Assert.All(controle.Pedidos, pedido => Assert.Equal((Dono, "mudou o escopo"), (pedido.Item1, pedido.Item3)));
        Assert.Equal(EstadoDaDemanda.Cancelada, cancelada.Estado);
    }

    [Fact]
    public async Task InicioRecusadoNaGravacaoDescartaTodoOConjuntoPreparado()
    {
        var codigo = await DemandaAsync("d-1");
        var preparo = await execucao.PrepararAsync(Dono, codigo);
        var unidade = new UnidadeComCorrida(sessao, () => { });
        var recusando = new ExecucaoDeDemandasAppService(sessao, sessao, sessao, agentes, ledger, ledger, ledger, ledger,
            grupos.Agentes, grupos.Agentes, provider.GetRequiredService<IMapsterTypeAdapter>(), unidade);

        await Assert.ThrowsAsync<ConflitoDeConcorrenciaException>(() =>
            recusando.IniciarAsync(Dono, codigo, preparo.Versao.Id, 101, Geral));

        // A gravação recusada tira do escopo tudo que preparou, não só a demanda.
        Assert.Equal(1, unidade.Descartes);
    }

    // Uma cópia da demanda como está no banco: a lida pelo caso de uso continua a mesma instância.
    private static Demanda Copia(Demanda demanda) => (Demanda)typeof(object)
        .GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .Invoke(demanda, null)!;

    private void Trocar(Demanda antiga, Demanda nova)
    {
        lock (loja.Gate) loja.Demandas[loja.Demandas.IndexOf(antiga)] = nova;
    }

    // Unidade de trabalho da sessão em memória com uma corrida: na primeira gravação, outro escopo muda o banco antes e a
    // gravação perde (como o xmin no PostgreSQL); o descarte é o da sessão.
    private sealed class UnidadeComCorrida(DemandasEmMemoria sessao, Action corrida) : IUnitOfWorkDaOrquestracao
    {
        public int Corridas { get; private set; }
        public int Descartes { get; private set; }

        public Task SalvarAlteracoesAsync(CancellationToken cancellationToken = default)
        {
            if (Corridas > 0) return sessao.SalvarAlteracoesAsync(cancellationToken);
            Corridas++;
            corrida();
            throw new ConflitoDeConcorrenciaException();
        }

        public void DescartarAlteracoesPendentes()
        {
            Descartes++;
            sessao.DescartarAlteracoesPendentes();
        }
    }

    private Execucao Encerrar(EstadoDaExecucao fim)
    {
        var tentativa = ledger.Execucoes.Last();
        tentativa.Iniciar(Agora);
        switch (fim)
        {
            case EstadoDaExecucao.Concluida: tentativa.Concluir(Agora); break;
            case EstadoDaExecucao.Falhou: tentativa.Falhar("sessão recusada", Agora); break;
            default: tentativa.Cancelar("Cancelada pelo dono.", Agora); break;
        }
        return tentativa;
    }

    private sealed class ControleQueRegistra : IControleDeExecucoesAppService
    {
        public List<(ProprietarioDaExecucao, string, string?)> Pedidos { get; } = [];

        public Task<CancelamentoDeExecucaoDto> SolicitarCancelamentoAsync(ProprietarioDaExecucao proprietario, string codigo,
            string? motivo, CancellationToken cancellationToken = default)
        {
            Pedidos.Add((proprietario, codigo, motivo));
            return Task.FromResult(new CancelamentoDeExecucaoDto(ResultadoDoCancelamento.Solicitada, codigo,
                EstadoDaExecucao.EmExecucao));
        }
    }

    // O ledger e a fila em memória: cada gravação vale na hora (a unidade de trabalho é a das demandas).
    private sealed class LedgerEmMemoria : IFilaDeTrabalho, IExecucaoRepository, IEtapaDaExecucaoRepository,
        IEventoDeOrquestracaoRepository
    {
        public List<Execucao> Execucoes { get; } = [];
        public List<EtapaDaExecucao> Etapas { get; } = [];
        public List<EventoDeOrquestracao> Eventos { get; } = [];
        public List<TrabalhoDaFila> Trabalhos { get; } = [];

        public DateTimeOffset Agora => ExecucaoDeDemandasTests.Agora;

        public Task EnfileirarAsync(TrabalhoDaFila trabalho, CancellationToken cancellationToken = default)
        {
            Trabalhos.Add(trabalho);
            return Task.CompletedTask;
        }

        public Task AdicionarAsync(Execucao entidade, CancellationToken cancellationToken = default)
        {
            Execucoes.Add(entidade);
            return Task.CompletedTask;
        }

        public Task AdicionarAsync(EtapaDaExecucao entidade, CancellationToken cancellationToken = default)
        {
            Etapas.Add(entidade);
            return Task.CompletedTask;
        }

        public Task AdicionarAsync(EventoDeOrquestracao entidade, CancellationToken cancellationToken = default)
        {
            Eventos.Add(entidade);
            return Task.CompletedTask;
        }

        Task<Execucao?> IRepository<Execucao>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Execucoes.SingleOrDefault(e => e.Id == id));

        public Task<IReadOnlyList<Execucao>> ListarDaDemandaAsync(Guid idDemanda, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Execucao>>(Execucoes.Where(e => e.IdDemanda == idDemanda).ToArray());

        public Task<IReadOnlyList<EventoDeOrquestracao>> ConsultarDoTipoAsync(IReadOnlyCollection<Guid> idsExecucao,
            TipoDeEventoDeOrquestracao tipo, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EventoDeOrquestracao>>(Eventos
                .Where(e => e.Tipo == tipo && e.IdExecucao is { } id && idsExecucao.Contains(id)).ToArray());

        public void Atualizar(Execucao entidade) { }
        public void Atualizar(EtapaDaExecucao entidade) { }
        public void Atualizar(EventoDeOrquestracao entidade) => throw new NotSupportedException();
        public void Remover(Execucao entidade) => throw new NotSupportedException();
        public void Remover(EtapaDaExecucao entidade) => throw new NotSupportedException();
        public void Remover(EventoDeOrquestracao entidade) => throw new NotSupportedException();

        Task<EtapaDaExecucao?> IRepository<EtapaDaExecucao>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Etapas.SingleOrDefault(e => e.Id == id));
        Task<EventoDeOrquestracao?> IRepository<EventoDeOrquestracao>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        Task<IReadOnlyList<EtapaDaExecucao>> IEtapaDaExecucaoRepository.ListarDaExecucaoAsync(Guid idExecucao,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<EtapaDaExecucao>>(Etapas.Where(e => e.IdExecucao == idExecucao).ToArray());
        Task<IReadOnlyList<EventoDeOrquestracao>> IEventoDeOrquestracaoRepository.ListarDaExecucaoAsync(Guid idExecucao,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<EtapaDaExecucao>> ListarDoPlanoAsync(Guid idPlano, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<EtapaDaExecucao>> ConsultarDasExecucoesAsync(IReadOnlyCollection<Guid> idsExecucao,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<EventoDeOrquestracao>> ListarDaSessaoAsync(Guid idSessaoDeAgente,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<EventoDeOrquestracao>> ListarDepoisDeAsync(long depoisDe, int limite,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long> UltimaSequenciaAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ReservasEncerradasAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long> ReservarNumeroAsync(long acimaDe = 0, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Execucao?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Execucao?> ConsultarPorNumeroAsync(long numero, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Execucao?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Execucao?> TravarComAncestraisAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<Execucao>> ListarDoProprietarioAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
            int limiteDeEncerradas, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TrabalhoDaFila?> ObterPorChaveAsync(string chaveDeDeduplicacao, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task ExecutarEmTransacaoAsync(Func<CancellationToken, Task> gravacao, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<TrabalhoReivindicado?> ReivindicarAsync(IdentidadeDoProcessador processador, TimeSpan lease,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TrabalhoReivindicado?> ReivindicarAsync(IdentidadeDoProcessador processador, TimeSpan lease, RetratoDasContas retrato,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RegistrarEsperaAsync(RetratoDasContas retrato, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<DateTimeOffset?> ProximaDisponibilidadeFuturaAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<bool> RenovarAsync(PosseDoTrabalho posse, TimeSpan lease, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task GravarComPosseAsync(PosseDoTrabalho posse, Func<CancellationToken, Task>? gravacao,
            EstadoDoTrabalho? encerrarComo, string? motivo = null, DateTimeOffset? disponivelEm = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DevolverAsync(PosseDoTrabalho posse, DateTimeOffset disponivelEm, string? erro, bool contarTentativa,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DateTimeOffset?> ProximaDisponibilidadeAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<int> DevolverDeBootsAnterioresAsync(IdentidadeDoProcessador atual, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<TrabalhoDaFila>> TravarAtivosDaExecucaoAsync(Guid idExecucao,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DescartarPendenteAsync(Guid idTrabalho, string motivo, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<bool> LiberarAguardandoClaimAsync(Guid idTrabalho, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<TrabalhoDaFila>> ListarAtivosAsync(IReadOnlyCollection<Guid> idsExecucao,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
