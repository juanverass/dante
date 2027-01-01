using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Application.Planilhas;
using Dante.Domain.Agentes;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Worker.Planilhas;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #430 (AD-130): planilhas em execuções automáticas pelo gateway. Só as planilhas concedidas ao projeto da demanda existem; a leitura é
// livre; a escrita vira pedido planilha.escrever, preso ao hash das células lidas, e na execução as células são relidas: se mudaram,
// nada é escrito. Cadastro, auditoria e Google Sheets reais (emulador); ledger e gateway falsos, com as regras do domínio.
public sealed class PlanilhasDaExecucaoTests : IDisposable
{
    private const string Canal = "telegram";
    private const long Dono = 4242;
    private readonly AmbienteDePlanilhas ambiente = new();
    private readonly Cenario cenario;

    public PlanilhasDaExecucaoTests()
    {
        ambiente.Google.AdicionarAba("Contatos");
        ambiente.Google.Definir("Contatos", "A2", "Ana");
        ambiente.Google.Definir("Contatos", "B2", "pendente");
        ambiente.Google.Definir("Contatos", "A3", "Bruno");
        ambiente.Google.Definir("Contatos", "B3", "pendente");
        Cadastrar("clientes", "vendas").GetAwaiter().GetResult();
        Cadastrar("folha", "rh").GetAwaiter().GetResult();
        cenario = new Cenario(ambiente, "vendas");
    }

    public void Dispose() => ambiente.Dispose();

    private Task Cadastrar(string alias, params string[] projetos) => ambiente.Cadastro.SalvarAsync(new PlanilhaCadastradaDto
    {
        Alias = alias, IdDaPlanilha = ambiente.Google.IdDaPlanilha, Titulo = ambiente.Google.Titulo, Projetos = projetos,
        CadastradaEm = DateTimeOffset.UnixEpoch
    });

    private static IReadOnlyList<IReadOnlyList<ValorDeCelula>> Valores(params string[][] linhas) =>
        linhas.Select(l => (IReadOnlyList<ValorDeCelula>)l.Select(ValorDeCelula.DeTexto).ToArray()).ToArray();

    // Critério: planilha de outro projeto é indistinguível de inexistente.
    [Fact]
    public async Task PlanilhaDeOutroProjetoEhIndistinguivelDeInexistente()
    {
        var servico = cenario.Servico;
        var escopo = cenario.Escopo;
        Assert.Equal(["clientes"], (await servico.ListarAsync(escopo)).Select(p => p.Alias));
        Assert.Equal("Ana", (await servico.LerAsync(escopo, "clientes", "Contatos!A2")).Celulas.Single().ValorExibido);

        async Task<FalhaDePlanilhaException> Recusa(Func<Task> acao) => await Assert.ThrowsAsync<FalhaDePlanilhaException>(acao);
        foreach (var (outra, inexistente) in new (Func<string, Task>, Func<string, Task>)[]
                 {
                     (p => servico.LerAsync(escopo, p, "Contatos!A2"), p => servico.LerAsync(escopo, p, "Contatos!A2")),
                     (p => servico.DescreverAsync(escopo, p), p => servico.DescreverAsync(escopo, p)),
                     (p => servico.BuscarAsync(escopo, p, "Ana"), p => servico.BuscarAsync(escopo, p, "Ana")),
                     (p => servico.SolicitarEscritaAsync(escopo, p, "Contatos!B2", Valores(["ok"])),
                      p => servico.SolicitarEscritaAsync(escopo, p, "Contatos!B2", Valores(["ok"])))
                 })
        {
            var deOutro = await Recusa(() => outra("folha"));
            var naoExiste = await Recusa(() => inexistente("sumida"));
            Assert.Equal(MotivoDaFalhaDePlanilha.NaoCadastrada, deOutro.Motivo);
            Assert.Equal(naoExiste.Motivo, deOutro.Motivo);
            Assert.Equal(naoExiste.Message.Replace("sumida", "X"), deOutro.Message.Replace("folha", "X"));
        }
        // Nada foi pedido nem escrito, e a planilha do outro projeto continua existindo para ele.
        Assert.Empty(cenario.Pedidos);
        Assert.Empty(ambiente.Google.Escritas);
        var rh = new Cenario(ambiente, "rh");
        Assert.Equal(["folha"], (await rh.Servico.ListarAsync(rh.Escopo)).Select(p => p.Alias));
    }

    [Fact]
    public async Task ExecucaoSemDemandaDeProjetoAtivoNaoTemPlanilhas()
    {
        var semDemanda = new Cenario(ambiente, "vendas", comDemanda: false);
        Assert.Equal(PlanilhasDaExecucaoAppService.MotivoSemProjeto, await semDemanda.Servico.ConferirAsync(semDemanda.Escopo));
        var falha = await Assert.ThrowsAsync<FalhaDePlanilhaException>(() => semDemanda.Servico.ListarAsync(semDemanda.Escopo));
        Assert.Equal(MotivoDaFalhaDePlanilha.Indisponivel, falha.Motivo);
        var arquivado = new Cenario(ambiente, "vendas", arquivado: true);
        Assert.Equal(PlanilhasDaExecucaoAppService.MotivoSemProjeto, await arquivado.Servico.ConferirAsync(arquivado.Escopo));
        Assert.Null(await cenario.Servico.ConferirAsync(cenario.Escopo));
    }

    // Escrita em demanda vira pedido no gateway, com valor anterior e novo; sem aprovação, nada é escrito.
    [Fact]
    public async Task EscritaViraPedidoComValorAnteriorENovo()
    {
        var pedido = await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2:B3",
            Valores(["contatado"], ["sem resposta"]));
        Assert.Equal(SituacaoDaEscritaPedida.AguardandoDono, pedido.Situacao);
        Assert.Equal("'Contatos'!B2:B3", pedido.Intervalo);
        Assert.Equal([("B2", "pendente", "contatado"), ("B3", "pendente", "sem resposta")],
            pedido.Celulas.Select(c => (c.Endereco, c.ValorAnterior, c.ValorNovo)));
        var solicitacao = Assert.Single(cenario.Solicitacoes);
        Assert.Equal((CatalogoDeAcoes.EscreverPlanilha.Nome, cenario.Escopo.IdExecucao, (Guid?)cenario.Escopo.IdEtapa, (string?)null, (object?)null),
            (solicitacao.Acao, solicitacao.IdExecucao, solicitacao.IdEtapa, solicitacao.Alvo, (object?)solicitacao.Dono));
        var gravado = Assert.Single(cenario.Pedidos);
        Assert.Equal("clientes", PayloadDaAcao.Parametro(gravado.Payload, "alias"));
        Assert.Equal("'Contatos'!B2:B3", PayloadDaAcao.Parametro(gravado.Payload, "intervalo"));
        Assert.Equal("[[\"contatado\"],[\"sem resposta\"]]", PayloadDaAcao.Parametro(gravado.Payload, "valores"));
        Assert.Matches("^[0-9a-f]{64}$", PayloadDaAcao.Parametro(gravado.Payload, "valores_anteriores_hash"));
        Assert.Equal(EstadoDaAprovacaoDeAcao.Pendente, gravado.Estado);
        Assert.Empty(ambiente.Google.Escritas);
        Assert.Equal("pendente", ambiente.Google.Exibido("Contatos", "B2"));
        // O mesmo pedido de novo é o mesmo payload e o mesmo hash: o gateway devolve o vigente.
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2:B3", Valores(["contatado"], ["sem resposta"]));
        Assert.Single(cenario.Pedidos);
    }

    // Critério: célula alterada por outra pessoa entre pedido e execução não é sobrescrita.
    [Fact]
    public async Task CelulaAlteradaEntrePedidoEExecucaoNaoEhSobrescrita()
    {
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2", Valores(["contatado"]));
        var pedido = Assert.Single(cenario.Pedidos);
        ambiente.Google.Definir("Contatos", "B2", "recusou (pela Carla)");
        pedido.Aprovar(Canal, Dono, pedido.Hash, DateTimeOffset.UtcNow);
        var resultado = await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), pedido.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado!.Resultado);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Cancelada, pedido.Estado);
        Assert.Equal(PlanilhasDaExecucaoAppService.AvisoCelulasAlteradas, pedido.Motivo);
        Assert.Empty(ambiente.Google.Escritas);
        Assert.Equal("recusou (pela Carla)", ambiente.Google.Exibido("Contatos", "B2"));
        // Uma célula vazia que outra pessoa preencheu também conta.
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!C2", Valores(["ligar"]));
        var vazia = cenario.Pedidos.Last();
        ambiente.Google.Definir("Contatos", "C2", "já ligado");
        vazia.Aprovar(Canal, Dono, vazia.Hash, DateTimeOffset.UtcNow);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada,
            (await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), vazia.Id))!.Resultado);
        Assert.Equal("já ligado", ambiente.Google.Exibido("Contatos", "C2"));
        Assert.Empty(ambiente.Google.Escritas);
    }

    [Fact]
    public async Task AprovadaSemMudancaEscreveUmaVezComAuditoria()
    {
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2", Valores(["contatado"]));
        var pedido = Assert.Single(cenario.Pedidos);
        var dono = new ProprietarioDaExecucao(Canal, Dono);
        // De outro dono, ou ainda pendente, nada roda.
        Assert.Null(await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, 1), pedido.Id));
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada, (await cenario.Servico.ExecutarAprovadaAsync(dono, pedido.Id))!.Resultado);
        pedido.Aprovar(Canal, Dono, pedido.Hash, DateTimeOffset.UtcNow);
        var resultado = await cenario.Servico.ExecutarAprovadaAsync(dono, pedido.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, resultado!.Resultado);
        Assert.Equal("contatado", ambiente.Google.Exibido("Contatos", "B2"));
        Assert.Contains("B2 \"pendente\" → \"contatado\"", pedido.Resultado);
        Assert.Single(ambiente.Google.Escritas);
        Assert.Contains(ambiente.LinhasDeAuditoria(), l => l.Contains("gateway:telegram:4242") && l.Contains("contatado"));
        // Execução única: repetir não escreve de novo.
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada, (await cenario.Servico.ExecutarAprovadaAsync(dono, pedido.Id))!.Resultado);
        Assert.Single(ambiente.Google.Escritas);
    }

    // A autorização do projeto aprova no lugar do dono quando limita a escrita e ela cabe: o pedido é executado na hora, ainda conferindo
    // as células. A autorização é a do domínio, e a aprovação passa por FaltaParaAprovar.
    [Fact]
    public async Task AutorizacaoDoProjetoComLimitesAprovaEExecutaNaHora()
    {
        cenario.Autorizacao = cenario.Autorizar(new LimiteDePlanilha("clientes", GoogleSheetsFalso.IdPadrao, "'Contatos'!B2:B10", 2));
        var pedido = await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B3", Valores(["contatado"]));
        Assert.Equal(SituacaoDaEscritaPedida.Executada, pedido.Situacao);
        Assert.Equal("contatado", ambiente.Google.Exibido("Contatos", "B3"));
        var gravado = Assert.Single(cenario.Pedidos);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Executada, (Guid?)cenario.Autorizacao.Id), (gravado.Estado, gravado.IdAutorizacaoPrevia));
        Assert.True(cenario.Gravacoes > 0);
    }

    // Critério: a autorização prévia limita planilha, intervalo e quantidade. Sem limites explícitos (que a #419 ainda aceita), ou fora
    // deles, a autorização nem é consultada e o pedido fica com o dono; nada é escrito.
    [Fact]
    public async Task SemLimitesOuForaDelesOPedidoFicaComODono()
    {
        foreach (var (autorizacao, intervalo, valores) in new (AutorizacaoPrevia?, string, string[][])[]
                 {
                     (null, "Contatos!B2", [["contatado"]]),
                     (cenario.Autorizar(), "Contatos!B2", [["contatado"]]),
                     (cenario.Autorizar(new LimiteDePlanilha("clientes", GoogleSheetsFalso.IdPadrao, "'Contatos'!B2:B10", 2)), "Contatos!C2", [["contatado"]]),
                     (cenario.Autorizar(new LimiteDePlanilha("clientes", GoogleSheetsFalso.IdPadrao, "'Contatos'!B2:B10", 2)), "Contatos!B2:B4",
                         [["contatado"], ["contatado"], ["contatado"]]),
                     (cenario.Autorizar(new LimiteDePlanilha("folha", GoogleSheetsFalso.IdPadrao, "'Contatos'!B2:B10", 2)), "Contatos!B2", [["contatado"]])
                 })
        {
            cenario.Autorizacao = autorizacao;
            var pedido = await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", intervalo, Valores(valores));
            Assert.Equal(SituacaoDaEscritaPedida.AguardandoDono, pedido.Situacao);
            Assert.Equal(PlanilhasDaExecucaoAppService.MotivoSemLimites, pedido.Motivo);
            Assert.Equal(EstadoDaAprovacaoDeAcao.Pendente, cenario.Pedidos.Last().Estado);
        }
        // A autorização sem limites cobriria o pedido pelo domínio (#419); o fluxo automático é que não a deixa decidir.
        Assert.Null(cenario.Autorizar().FaltaParaAprovar(cenario.Pedidos[0], cenario.Fatos, 0, 0, DateTimeOffset.UtcNow));
        Assert.DoesNotContain(cenario.ChamadasAoGateway, m => m is nameof(IAprovacoesDeAcaoAppService.AprovarPorAutorizacaoPreviaAsync)
            or nameof(IAprovacoesDeAcaoAppService.AprovarEscritaEmPlanilhaPorAutorizacaoAsync));
        Assert.Empty(ambiente.Google.Escritas);
    }

    // Um pedido aprovado por uma autorização sem limites (por qualquer caminho) nunca é executado: o dono precisa decidir.
    [Fact]
    public async Task AprovadoPorAutorizacaoSemLimitesNaoEhExecutado()
    {
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2", Valores(["contatado"]));
        var pedido = Assert.Single(cenario.Pedidos);
        var semLimites = cenario.Autorizar();
        cenario.Autorizacao = semLimites;
        pedido.AprovarPorAutorizacaoDoProjeto(semLimites, cenario.Fatos, 0, 0, DateTimeOffset.UtcNow);
        var resultado = await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), pedido.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado!.Resultado);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Cancelada, PlanilhasDaExecucaoAppService.AvisoSemLimites), (pedido.Estado, pedido.Motivo));
        Assert.Null(pedido.IniciadaEm);
        Assert.Empty(ambiente.Google.Escritas);
        Assert.Equal("pendente", ambiente.Google.Exibido("Contatos", "B2"));
        // A mesma escrita aprovada por uma autorização com limites que a cobrem roda.
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B3", Valores(["contatado"]));
        var outro = cenario.Pedidos.Last();
        var comLimites = cenario.Autorizar(new LimiteDePlanilha("clientes", GoogleSheetsFalso.IdPadrao, "'Contatos'!B3", 1));
        outro.AprovarPorAutorizacaoDoProjeto(comLimites, cenario.Fatos, 0, 0, DateTimeOffset.UtcNow);
        cenario.Autorizacao = comLimites;
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada,
            (await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), outro.Id))!.Resultado);
        Assert.Single(ambiente.Google.Escritas);
    }

    // O dono, antes de decidir, vê o anterior e o novo de cada célula, vinculados ao pedido pelo hash do instantâneo.
    [Fact]
    public async Task DonoConsultaAnteriorENovoDoPedidoAntesDeDecidir()
    {
        ambiente.Google.Definir("Contatos", "C2", 3, exibido: "3,00");
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2:C2", Valores(["contatado", "4"]));
        var pedido = Assert.Single(cenario.Pedidos);
        var dono = new ProprietarioDaExecucao(Canal, Dono);
        var consulta = await cenario.Servico.ConsultarPedidoAsync(dono, pedido.Id);
        Assert.NotNull(consulta);
        Assert.Null(consulta.Motivo);
        Assert.Equal((pedido.Id, pedido.Hash, EstadoDaAprovacaoDeAcao.Pendente, "clientes", "'Contatos'!B2:C2"),
            (consulta.IdAprovacao, consulta.HashDoPedido, consulta.Estado, consulta.Planilha, consulta.Intervalo));
        Assert.Equal([("B2", "pendente", "contatado"), ("C2", "3,00", "4")],
            consulta.Celulas.Select(c => (c.Endereco, c.ValorAnterior, c.ValorNovo)));
        // O anterior é o do pedido, não o de agora: mudar a planilha não muda a consulta.
        ambiente.Google.Definir("Contatos", "B2", "mudou");
        Assert.Equal("pendente", (await cenario.Servico.ConsultarPedidoAsync(dono, pedido.Id))!.Celulas[0].ValorAnterior);
        // O instantâneo é o do hash do pedido; de outro dono, nada.
        var hash = PayloadDaAcao.Parametro(pedido.Payload, "valores_anteriores_hash")!;
        Assert.NotNull(await cenario.Instantaneos.ObterAsync(hash));
        Assert.Null(await cenario.Servico.ConsultarPedidoAsync(new ProprietarioDaExecucao(Canal, 1), pedido.Id));
        // Instantâneo adulterado não vale: nenhum valor, e a execução não escreve.
        var conteudo = (await cenario.Instantaneos.ObterAsync(hash))!;
        await cenario.Instantaneos.GuardarAsync(hash, conteudo.Replace("pendente", "pendentf"));
        var adulterado = await cenario.Servico.ConsultarPedidoAsync(dono, pedido.Id);
        Assert.Equal((PlanilhasDaExecucaoAppService.AvisoSemInstantaneo, 0), (adulterado!.Motivo, adulterado.Celulas.Count));
        ambiente.Google.Definir("Contatos", "B2", "pendente");
        pedido.Aprovar(Canal, Dono, pedido.Hash, DateTimeOffset.UtcNow);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, (await cenario.Servico.ExecutarAprovadaAsync(dono, pedido.Id))!.Resultado);
        Assert.Equal(PlanilhasDaExecucaoAppService.AvisoSemInstantaneo, pedido.Motivo);
        Assert.Empty(ambiente.Google.Escritas);
    }

    // Mesma aparência, outro estado: trocar o número 1 pelo texto «1», ou mudar o bruto sem mudar o exibido, também é mudança.
    [Fact]
    public async Task MudancaDeTipoOuDeBrutoSemMudancaVisualNaoEhSobrescrita()
    {
        foreach (var (endereco, antes, depois) in new (string, Action<string>, Action<string>)[]
                 {
                     ("D2", e => ambiente.Google.Definir("Contatos", e, 1, exibido: "1"), e => ambiente.Google.Definir("Contatos", e, "1")),
                     ("D3", e => ambiente.Google.Definir("Contatos", e, 1, exibido: "1"),
                         e => ambiente.Google.Definir("Contatos", e, 1.0000001, exibido: "1")),
                     ("D4", e => ambiente.Google.Definir("Contatos", e, true), e => ambiente.Google.Definir("Contatos", e, "TRUE"))
                 })
        {
            antes(endereco);
            await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!" + endereco, Valores(["novo"]));
            var pedido = cenario.Pedidos.Last();
            var exibido = ambiente.Google.Exibido("Contatos", endereco);
            depois(endereco);
            Assert.Equal(exibido, ambiente.Google.Exibido("Contatos", endereco));
            pedido.Aprovar(Canal, Dono, pedido.Hash, DateTimeOffset.UtcNow);
            Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada,
                (await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), pedido.Id))!.Resultado);
            Assert.Equal(PlanilhasDaExecucaoAppService.AvisoCelulasAlteradas, pedido.Motivo);
        }
        Assert.Empty(ambiente.Google.Escritas);
    }

    // A conferência vale até a última leitura antes do efeito: mudança entre a releitura da remontagem e a da escrita também barra.
    [Fact]
    public async Task MudancaEntreAsDuasReleiturasNaoEhSobrescrita()
    {
        foreach (var (endereco, mudar) in new (string, Action<string>)[]
                 {
                     ("E2", e => ambiente.Google.Definir("Contatos", e, "1")),
                     ("E3", e => ambiente.Google.Definir("Contatos", e, 1.0000001, exibido: "1")),
                     ("E4", e => ambiente.Google.Definir("Contatos", e, "outra pessoa"))
                 })
        {
            ambiente.Google.Definir("Contatos", endereco, 1, exibido: "1");
            await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!" + endereco, Valores(["novo"]));
            var pedido = cenario.Pedidos.Last();
            pedido.Aprovar(Canal, Dono, pedido.Hash, DateTimeOffset.UtcNow);
            var leituras = 0;
            // A primeira leitura é a da remontagem; a segunda, a da própria escrita.
            cenario.AntesDeLer = () => { if (++leituras == 2) mudar(endereco); };
            var resultado = await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), pedido.Id);
            cenario.AntesDeLer = null;
            Assert.Equal(2, leituras);
            Assert.Equal(ResultadoDaExecucaoDeAcao.Falhou, resultado!.Resultado);
            Assert.Equal((EstadoDaAprovacaoDeAcao.Falhou, PlanilhasDaExecucaoAppService.AvisoCelulasAlteradas), (pedido.Estado, pedido.Motivo));
        }
        Assert.Empty(ambiente.Google.Escritas);
    }

    // O pedido é da planilha pelo ID: o alias removido e reutilizado para outra planilha, concedida ao mesmo projeto e com o intervalo
    // igual, não recebe a escrita, nem quando a troca acontece entre a remontagem e a escrita.
    [Fact]
    public async Task AliasReutilizadoParaOutraPlanilhaNaoRecebeAEscrita()
    {
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!C2", Valores(["ligar"]));
        var antes = cenario.Pedidos.Last();
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!C3", Valores(["ligar"]));
        var durante = cenario.Pedidos.Last();
        var dono = new ProprietarioDaExecucao(Canal, Dono);

        await TrocarAPlanilhaDoAlias("1OutraPlanilhaComOMesmoAliasXYZ0123456789ab");
        antes.Aprovar(Canal, Dono, antes.Hash, DateTimeOffset.UtcNow);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, (await cenario.Servico.ExecutarAprovadaAsync(dono, antes.Id))!.Resultado);
        Assert.Equal(PlanilhasDaExecucaoAppService.AvisoForaDoProjeto, antes.Motivo);
        Assert.Equal(PlanilhasDaExecucaoAppService.AvisoForaDoProjeto, (await cenario.Servico.ConsultarPedidoAsync(dono, antes.Id))!.Motivo);

        await TrocarAPlanilhaDoAlias(GoogleSheetsFalso.IdPadrao);
        durante.Aprovar(Canal, Dono, durante.Hash, DateTimeOffset.UtcNow);
        var leituras = 0;
        cenario.AntesDeLer = () =>
        {
            // Só o cadastro muda: a leitura da remontagem ainda é da planilha do pedido, e a troca vale para a escrita.
            if (++leituras == 1) TrocarAPlanilhaDoAlias("1OutraPlanilhaComOMesmoAliasXYZ0123456789ab", noProvedor: false).GetAwaiter().GetResult();
        };
        var resultado = await cenario.Servico.ExecutarAprovadaAsync(dono, durante.Id);
        cenario.AntesDeLer = null;
        Assert.Equal(ResultadoDaExecucaoDeAcao.Falhou, resultado!.Resultado);
        Assert.Equal(PlanilhasDaExecucaoAppService.AvisoForaDoProjeto, durante.Motivo);
        Assert.Equal(1, leituras);
        Assert.Empty(ambiente.Google.Escritas);
    }

    // A autorização com limites é da planilha pelo ID que o alias tinha na proposta. Removido o cadastro e o alias reutilizado para outra
    // planilha, concedida ao mesmo projeto, o pedido novo nasce com o ID novo e fica com o dono: a autorização nem é consultada, e uma
    // aprovação por ela (pela regra do domínio, que só vê o alias) não é executada.
    [Fact]
    public async Task LimiteDeAutorizacaoNaoCobreAPlanilhaQueReutilizaOAlias()
    {
        cenario.Autorizacao = cenario.Autorizar(new LimiteDePlanilha("clientes", GoogleSheetsFalso.IdPadrao, "'Contatos'!B2:B10", 2));
        await TrocarAPlanilhaDoAlias("1OutraPlanilhaComOMesmoAliasXYZ0123456789ab");
        var pedido = await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2", Valores(["contatado"]));
        Assert.Equal(SituacaoDaEscritaPedida.AguardandoDono, pedido.Situacao);
        Assert.Equal(PlanilhasDaExecucaoAppService.MotivoSemLimites, pedido.Motivo);
        var gravado = Assert.Single(cenario.Pedidos);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Pendente, (Guid?)null), (gravado.Estado, gravado.IdAutorizacaoPrevia));
        Assert.DoesNotContain(cenario.ChamadasAoGateway, m => m is nameof(IAprovacoesDeAcaoAppService.AprovarPorAutorizacaoPreviaAsync)
            or nameof(IAprovacoesDeAcaoAppService.AprovarEscritaEmPlanilhaPorAutorizacaoAsync));
        // O domínio, só com o payload, aprovaria pelo alias; a execução confere o ID do instantâneo e não escreve.
        Assert.Null(cenario.Autorizacao.FaltaParaAprovar(gravado, cenario.Fatos, 0, 0, DateTimeOffset.UtcNow));
        gravado.AprovarPorAutorizacaoDoProjeto(cenario.Autorizacao, cenario.Fatos, 0, 0, DateTimeOffset.UtcNow);
        var resultado = await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), gravado.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado!.Resultado);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Cancelada, PlanilhasDaExecucaoAppService.AvisoSemLimites), (gravado.Estado, gravado.Motivo));
        Assert.Null(gravado.IniciadaEm);
        Assert.Empty(ambiente.Google.Escritas);
        // O dono decide o pedido novo e ele segue pelo fluxo de sempre.
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B3", Valores(["contatado"]));
        var doDono = cenario.Pedidos.Last();
        doDono.Aprovar(Canal, Dono, doDono.Hash, DateTimeOffset.UtcNow);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada,
            (await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), doDono.Id))!.Resultado);
        Assert.Single(ambiente.Google.Escritas);
    }

    // Mesclagem que surge depois do pedido sobre o alvo vazio, com a âncora vazia (que a leitura não materializa como célula), também é
    // mudança: na remontagem e entre as duas releituras. Nada é escrito.
    [Fact]
    public async Task MesclagemNovaComAncoraAusenteNaoEhSobrescrita()
    {
        foreach (var (alvo, mesclagem, entreAsReleituras) in new[]
                 {
                     ("F2", "F2:G2", false), ("F3", "F3:G3", true), ("F4:F5", "F5:G5", false), ("F6", "E6:F6", false)
                 })
        {
            await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!" + alvo,
                Valores(alvo.Contains(':') ? [["x"], ["y"]] : [["x"]]));
            var pedido = cenario.Pedidos.Last();
            pedido.Aprovar(Canal, Dono, pedido.Hash, DateTimeOffset.UtcNow);
            var leituras = 0;
            if (entreAsReleituras) cenario.AntesDeLer = () => { if (++leituras == 2) ambiente.Google.Mesclar("Contatos", mesclagem); };
            else ambiente.Google.Mesclar("Contatos", mesclagem);
            var lido = await ambiente.Adapter.LerAsync(GoogleSheetsFalso.IdPadrao, IntervaloA1.Interpretar("Contatos!" + alvo), 10);
            // A âncora não vira célula na leitura (antes da mesclagem, nas releituras): só a lista de mesclagens a mostra.
            Assert.Empty(lido.Celulas);
            var resultado = await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), pedido.Id);
            cenario.AntesDeLer = null;
            Assert.Equal(entreAsReleituras ? ResultadoDaExecucaoDeAcao.Falhou : ResultadoDaExecucaoDeAcao.Revogada, resultado!.Resultado);
            Assert.Equal(PlanilhasDaExecucaoAppService.AvisoCelulasAlteradas, pedido.Motivo);
        }
        Assert.Empty(ambiente.Google.Escritas);
    }

    // O instantâneo guarda as mesclagens que intersectam o alvo, ordenadas, em A1 sem a aba; as de fora não entram.
    [Fact]
    public void InstantaneoIncluiAsMesclagensQueIntersectamOAlvo()
    {
        var alvo = IntervaloA1.Interpretar("'Contatos'!B2:C3");
        var lido = new IntervaloDaPlanilhaDto { Aba = "Contatos", Intervalo = alvo.ToString(), Mesclagens = ["C3:D4", "A1:B2", "E5:F6"] };
        var instantaneo = InstantaneoDoPedidoDeEscrita.DaLeitura("clientes", GoogleSheetsFalso.IdPadrao, alvo, lido);
        Assert.Equal(["A1:B2", "C3:D4"], instantaneo.Mesclagens);
        Assert.NotEqual(InstantaneoDoPedidoDeEscrita.DaLeitura("clientes", GoogleSheetsFalso.IdPadrao, alvo, lido with { Mesclagens = [] }).Hash,
            instantaneo.Hash);
        Assert.Equal(instantaneo.Hash, InstantaneoDoPedidoDeEscrita.DaLeitura("clientes", GoogleSheetsFalso.IdPadrao, alvo,
            lido with { Mesclagens = ["E5:F6", "C3:D4", "A1:B2"] }).Hash);
        var relido = InstantaneoDoPedidoDeEscrita.Ler(instantaneo.Hash, instantaneo.Conteudo);
        Assert.Equal(instantaneo.Mesclagens, relido!.Mesclagens);
        // Sem a lista de mesclagens no conteúdo, o instantâneo não vale.
        Assert.Null(InstantaneoDoPedidoDeEscrita.Ler(instantaneo.Hash, instantaneo.Conteudo.Replace(",\"mesclagens\":[\"A1:B2\",\"C3:D4\"]", "")));
    }

    // Remove o alias e o cadastra de novo, para o mesmo projeto, apontando para outra planilha (no provedor também, por padrão).
    private async Task TrocarAPlanilhaDoAlias(string id, bool noProvedor = true)
    {
        await ambiente.Cadastro.RemoverAsync("clientes");
        var provedor = ambiente.Google.IdDaPlanilha;
        ambiente.Google.IdDaPlanilha = id;
        await Cadastrar("clientes", "vendas");
        if (!noProvedor) ambiente.Google.IdDaPlanilha = provedor;
    }

    // O estado de um incerto só é lido dentro do projeto, da concessão e do ID do pedido; fora disso, nada é consultado nem devolvido.
    [Fact]
    public async Task ObservacaoDeIncertoSoDentroDaConcessaoEDoIdDoPedido()
    {
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2", Valores(["contatado"]));
        var pedido = Assert.Single(cenario.Pedidos);
        var observador = new ObservadorDaEscritaEmPlanilha(() => cenario.Servico);
        Assert.Equal("Agora em clientes 'Contatos'!B2: B2 \"pendente\";", await observador.ObservarAsync(pedido));
        Assert.Null(await new ObservadorDaEscritaEmPlanilha(() => null).ObservarAsync(pedido));

        int Leituras() => cenario.Provedor.Chamadas.Count(c => c.Metodo == nameof(IPlanilhaService.LerAsync));
        var lidas = Leituras();
        await ambiente.Servico.RevogarDoProjetoAsync("clientes", "vendas");
        Assert.Null(await observador.ObservarAsync(pedido));
        await ambiente.Servico.ConcederAoProjetoAsync("clientes", "vendas");
        await TrocarAPlanilhaDoAlias("1OutraPlanilhaComOMesmoAliasXYZ0123456789ab");
        Assert.Null(await observador.ObservarAsync(pedido));
        // Execução de outro projeto (o mesmo pedido visto por outro ledger): nada.
        Assert.Null(await new Cenario(ambiente, "vendas", comDemanda: false).Servico.ObservarAsync(pedido));
        Assert.Equal(lidas, Leituras());
    }

    // Se o agente diz que leu A e a célula já tem B, nada é pedido: B nunca vira a base de um pedido que o sobrescreveria.
    [Fact]
    public async Task ValoresEsperadosDivergentesImpedemOPedido()
    {
        IReadOnlyList<IReadOnlyList<string?>> Esperados(params string?[][] linhas) => linhas;
        var falha = await Assert.ThrowsAsync<FalhaDePlanilhaException>(() => cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes",
            "Contatos!B2:B3", Valores(["contatado"], ["contatado"]), Esperados(["pendente"], ["outro"])));
        Assert.Equal(MotivoDaFalhaDePlanilha.Conflito, falha.Motivo);
        Assert.Contains("B3: esperado \"outro\", atual \"pendente\"", falha.Message);
        // Sem espaços aparados: " pendente" não é "pendente".
        await Assert.ThrowsAsync<FalhaDePlanilhaException>(() => cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes",
            "Contatos!B2", Valores(["contatado"]), Esperados([" pendente"])));
        await Assert.ThrowsAsync<ArgumentException>(() => cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes",
            "Contatos!B2:B3", Valores(["contatado"], ["contatado"]), Esperados(["pendente"])));
        Assert.Empty(cenario.Pedidos);
        // Pelo canal da execução, valores_esperados chega ao caso de uso.
        var servicos = new ServiceCollection().AddScoped<IPlanilhasDaExecucaoAppService>(_ => cenario.Servico).BuildServiceProvider();
        var servidor = new ServidorMcpDePlanilhas(servicos.GetRequiredService<IServiceScopeFactory>(),
            new OrigemDaSolicitacao("mcp", "telegram:4242", "claude"), cenario.Escopo);
        var divergente = await servidor.ChamarAsync("atualizar_celulas", JsonNode.Parse("""
            {"planilha":"clientes","alteracoes":[{"intervalo":"Contatos!B2","valores":[["contatado"]],"valores_esperados":[["A"]]}]}
            """)!.AsObject(), CancellationToken.None);
        Assert.True(divergente["isError"]!.GetValue<bool>());
        Assert.Empty(cenario.Pedidos);
        // O que confere (mesmo um nulo, sem expectativa para a célula) vira pedido.
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2:B3", Valores(["contatado"], ["contatado"]),
            Esperados(["pendente"], [null]));
        var certo = await servidor.ChamarAsync("atualizar_celulas", JsonNode.Parse("""
            {"planilha":"clientes","alteracoes":[{"intervalo":"Contatos!A2","valores":[["Ana Maria"]],"valores_esperados":[["Ana"]]}]}
            """)!.AsObject(), CancellationToken.None);
        Assert.False(certo["isError"]!.GetValue<bool>());
        Assert.Equal(2, cenario.Pedidos.Count);
        Assert.Empty(ambiente.Google.Escritas);
    }

    [Fact]
    public async Task PlanilhaRetiradaDoProjetoDepoisDoPedidoNaoEhEscrita()
    {
        await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2", Valores(["contatado"]));
        var pedido = Assert.Single(cenario.Pedidos);
        await ambiente.Servico.RevogarDoProjetoAsync("clientes", "vendas");
        pedido.Aprovar(Canal, Dono, pedido.Hash, DateTimeOffset.UtcNow);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada,
            (await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), pedido.Id))!.Resultado);
        Assert.Equal(PlanilhasDaExecucaoAppService.AvisoForaDoProjeto, pedido.Motivo);
        Assert.Empty(ambiente.Google.Escritas);
    }

    [Fact]
    public async Task FormulaNoAlvoEForaDaFormaRecusamSemPedido()
    {
        ambiente.Google.Definir("Contatos", "D2", 3, formula: "=1+2", exibido: "3");
        var formula = await Assert.ThrowsAsync<FalhaDePlanilhaException>(() =>
            cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!D2", Valores(["x"])));
        Assert.Contains("fórmula", formula.Message);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2:B3", Valores(["só uma"])));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "B2", Valores(["sem aba"])));
        Assert.Empty(cenario.Pedidos);
    }

    [Fact]
    public async Task ConcessaoAoProjetoSobreviveAoRecadastroEAoDeclarar()
    {
        var concedida = await ambiente.Servico.ConcederAoProjetoAsync("folha", "vendas");
        Assert.Equal(["rh", "vendas"], concedida.Projetos);
        Assert.Equal(["clientes", "folha"], (await cenario.Servico.ListarAsync(cenario.Escopo)).Select(p => p.Alias).Order());
        Assert.Equal(["rh", "vendas"], (await ambiente.Servico.ConcederAoProjetoAsync("folha", "vendas")).Projetos);
        await Assert.ThrowsAsync<ArgumentException>(() => ambiente.Servico.ConcederAoProjetoAsync("folha", "Vendas!"));
        await ambiente.Servico.AnotarRegiaoAsync("folha", "nomes", "Contatos!A1:A10");
        Assert.Equal(["rh", "vendas"], (await ambiente.Cadastro.ObterAsync("folha"))!.Projetos);
        Assert.Equal(["rh"], (await ambiente.Servico.RevogarDoProjetoAsync("folha", "vendas")).Projetos);
    }

    // AD-130: recadastrar o mesmo alias com o mesmo ID preserva a lista de projetos persistida (e as regiões); a planilha continua
    // existindo para a execução do projeto. Remover e cadastrar de novo começa sem concessão. ID único: outro alias não pode ter o mesmo.
    [Fact]
    public async Task RecadastroDoMesmoAliasEIdPreservaAsConcessoes()
    {
        const string id = "1RecadastroDoMesmoAliasXYZ0123456789abcdEFG";
        ambiente.Google.IdDaPlanilha = id;
        await ambiente.Servico.CadastrarAsync("agenda", id);
        await ambiente.Servico.ConcederAoProjetoAsync("agenda", "vendas");
        await ambiente.Servico.ConcederAoProjetoAsync("agenda", "rh");
        await ambiente.Servico.AnotarRegiaoAsync("agenda", "nomes", "Contatos!A1:A10");

        var recadastrada = await ambiente.Servico.CadastrarAsync("agenda", id, "Agenda de contatos");
        Assert.Equal(["rh", "vendas"], recadastrada.Projetos);
        var persistida = (await ambiente.Cadastro.ObterAsync("agenda"))!;
        Assert.Equal((id, "Agenda de contatos"), (persistida.IdDaPlanilha, persistida.Descricao));
        Assert.Equal(["rh", "vendas"], persistida.Projetos);
        Assert.Equal("nomes", Assert.Single(persistida.Regioes).Nome);
        Assert.Contains("agenda", (await cenario.Servico.ListarAsync(cenario.Escopo)).Select(p => p.Alias));

        // Removido e cadastrado de novo, não herda a concessão: para o projeto, não existe.
        await ambiente.Servico.RemoverAsync("agenda");
        Assert.Empty((await ambiente.Servico.CadastrarAsync("agenda", id)).Projetos);
        Assert.Empty((await ambiente.Cadastro.ObterAsync("agenda"))!.Projetos);
        Assert.DoesNotContain("agenda", (await cenario.Servico.ListarAsync(cenario.Escopo)).Select(p => p.Alias));
    }

    // A decisão fica presa à autorização conferida. Conferida A (com limites), ela é revogada e B (sem limites, que pela #419 cobriria o
    // pedido) entra em vigor antes de o gateway decidir: o gateway não consulta de novo a em vigor, encontra A revogada com ela travada e o
    // pedido fica com o dono, sem uso contado nem escrita. Direto no gateway, a conferida sem limites ou de outra planilha também não aprova.
    [Fact]
    public async Task AutorizacaoTrocadaEntreAConferenciaEADecisaoNaoAprova()
    {
        var conferida = cenario.Autorizar(new LimiteDePlanilha("clientes", GoogleSheetsFalso.IdPadrao, "'Contatos'!B2:B10", 2));
        var semLimites = cenario.Autorizar();
        cenario.Autorizacao = conferida;
        cenario.DepoisDeConsultarAEmVigor = () =>
        {
            cenario.DepoisDeConsultarAEmVigor = null;
            conferida.Revogar(Canal, Dono, "trocada", DateTimeOffset.UtcNow);
            cenario.Autorizacao = semLimites;
        };
        var pedido = await cenario.Servico.SolicitarEscritaAsync(cenario.Escopo, "clientes", "Contatos!B2", Valores(["contatado"]));

        Assert.Equal(SituacaoDaEscritaPedida.AguardandoDono, pedido.Situacao);
        Assert.NotEqual(PlanilhasDaExecucaoAppService.MotivoSemLimites, pedido.Motivo);
        Assert.Contains("não está em vigor", pedido.Motivo);
        Assert.Contains(cenario.ChamadasAoGateway, m => m == nameof(IAprovacoesDeAcaoAppService.AprovarEscritaEmPlanilhaPorAutorizacaoAsync));
        var gravado = Assert.Single(cenario.Pedidos);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Pendente, (Guid?)null), (gravado.Estado, gravado.IdAutorizacaoPrevia));
        Assert.Equal(0, cenario.Gravacoes);
        // B cobriria o pedido pela regra da #419, se fosse consultada.
        Assert.Null(semLimites.FaltaParaAprovar(gravado, cenario.Fatos, 0, 0, DateTimeOffset.UtcNow));

        var comLimites = cenario.Autorizar(new LimiteDePlanilha("clientes", GoogleSheetsFalso.IdPadrao, "'Contatos'!B2:B10", 2));
        foreach (var (autorizacao, idDaPlanilha) in new[]
                 {
                     (semLimites, GoogleSheetsFalso.IdPadrao), (comLimites, "1OutraPlanilhaComOMesmoAliasXYZ0123456789ab")
                 })
        {
            var decisao = await cenario.Gateway.AprovarEscritaEmPlanilhaPorAutorizacaoAsync(gravado.Id, autorizacao.Id, idDaPlanilha);
            Assert.Equal((DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, EstadoDaAprovacaoDeAcao.Pendente),
                (decisao.Desfecho, decisao.Aprovacao!.Estado));
            Assert.Contains("limites", decisao.Motivo);
        }
        Assert.Equal((EstadoDaAprovacaoDeAcao.Pendente, (Guid?)null, 0), (gravado.Estado, gravado.IdAutorizacaoPrevia, cenario.Gravacoes));
        Assert.Empty(ambiente.Google.Escritas);
        Assert.Equal("pendente", ambiente.Google.Exibido("Contatos", "B2"));

        // O pedido continua com o dono, que decide pelo fluxo de sempre.
        gravado.Aprovar(Canal, Dono, gravado.Hash, DateTimeOffset.UtcNow);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada,
            (await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), gravado.Id))!.Resultado);
        Assert.Single(ambiente.Google.Escritas);
    }

    // O servidor do canal da execução automática: só leitura e o pedido de escrita, nada de cadastro ou escrita direta.
    [Fact]
    public async Task CanalDaExecucaoSoTemLeituraEPedidoDeEscrita()
    {
        var servicos = new ServiceCollection().AddScoped<IPlanilhasDaExecucaoAppService>(_ => cenario.Servico).BuildServiceProvider();
        var servidor = new ServidorMcpDePlanilhas(servicos.GetRequiredService<IServiceScopeFactory>(),
            new OrigemDaSolicitacao("mcp", "telegram:4242", "claude"), cenario.Escopo);
        var lista = await servidor.ResponderAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" },
            CancellationToken.None);
        Assert.Equal(["listar_planilhas", "descrever_planilha", "ler_intervalo", "buscar_na_planilha", "atualizar_celulas"],
            lista!["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()));
        foreach (var proibida in new[] { "cadastrar_planilha", "anotar_regiao", "adicionar_linha", "atualizar_por_referencia" })
            Assert.True((await servidor.ChamarAsync(proibida, [], CancellationToken.None))["isError"]!.GetValue<bool>());
        var outra = await servidor.ChamarAsync("ler_intervalo", new JsonObject { ["planilha"] = "folha", ["intervalo"] = "Contatos!A2" },
            CancellationToken.None);
        Assert.True(outra["isError"]!.GetValue<bool>());
        var pedido = await servidor.ChamarAsync("atualizar_celulas", JsonNode.Parse("""
            {"planilha":"clientes","alteracoes":[{"intervalo":"Contatos!B2","valores":[["contatado"]]}]}
            """)!.AsObject(), CancellationToken.None);
        var texto = pedido["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("aguarda a aprovação do dono", texto);
        Assert.Contains("'Contatos'!B2: \"pendente\" → \"contatado\"", texto);
        Assert.Empty(ambiente.Google.Escritas);
        var dois = await servidor.ChamarAsync("atualizar_celulas", JsonNode.Parse("""
            {"planilha":"clientes","alteracoes":[{"intervalo":"Contatos!B2","valores":[["a"]]},{"intervalo":"Contatos!B3","valores":[["b"]]}]}
            """)!.AsObject(), CancellationToken.None);
        Assert.True(dois["isError"]!.GetValue<bool>());
        // O servidor stdio no modo da execução lista as mesmas ferramentas.
        var pipe = new ServidorMcpDePlanilhas((_, _, _) => Task.FromResult(new JsonObject()), execucaoAutomatica: true);
        Assert.Equal(5, (await pipe.ResponderAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" },
            CancellationToken.None))!["result"]!["tools"]!.AsArray().Count);
    }

    // O provedor do Worker só dá planilhas à execução automática pelo canal da leitura isolada, com o caso de uso respondendo; sem ele
    // (sem banco), nenhuma, e a sessão isolada que as concede é recusada antes da CLI (AD-105). As sessões interativas não mudam.
    [Fact]
    public async Task ProvedorDoWorkerSoDaPlanilhasAExecucaoPeloCanalIsolado()
    {
        var raiz = Directory.CreateTempSubdirectory("dante-430-").FullName;
        var agente = new Dante.Worker.Sessions.AgenteDaSessao("contatos", AgentesDominioTests.Versao(new Dante.Domain.Agentes.ConfiguracaoDoAgente(
            AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            ferramentas: [Dante.Domain.Agentes.FerramentaDoDante.Planilhas], repositorios: ["*"])))
        {
            LeituraIsolada = true, PlanilhasDaExecucao = cenario.Escopo
        };
        Dante.Worker.Sessions.SessionStartRequest Pedido(Dante.Worker.Sessions.AgenteDaSessao registrado) => new(42, AgentKind.Claude,
            JobExecutionContext.General(raiz), Profile: AgentPermissionProfile.Plan, ModelSelection: AgentModelSelection.CliDefault,
            RegisteredAgent: registrado);
        var configuracao = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<FerramentasDePlanilhaParaAgentes>.Instance;
        try
        {
            // Sem as portas do ledger, o caso de uso não resolve: nenhuma planilha.
            using (var semBanco = new FerramentasDePlanilhaParaAgentes(ambiente.Provider.GetRequiredService<IServiceScopeFactory>(), configuracao,
                       logger, ("/usr/bin/dotnet", [TestesDeServidorConfinado.WorkerDll])))
                Assert.Empty(await semBanco.ForSessionAsync("S0", Pedido(agente)));

            await using var provider = new ServiceCollection().AddApplication()
                .AddSingleton<IConexaoDePlanilha>(ambiente.OAuth).AddSingleton<IPlanilhaService>(ambiente.Adapter)
                .AddSingleton<ICadastroDePlanilhas>(ambiente.Cadastro).AddSingleton<IAuditoriaDePlanilhas>(ambiente.Auditoria)
                .AddScoped<IPlanilhasDaExecucaoAppService>(_ => cenario.Servico).BuildServiceProvider();
            using var ferramentas = new FerramentasDePlanilhaParaAgentes(provider.GetRequiredService<IServiceScopeFactory>(), configuracao, logger,
                ("/usr/bin/dotnet", [TestesDeServidorConfinado.WorkerDll]));
            // Execução automática fora da leitura isolada: nenhuma planilha (nunca o servidor comum, que vê o cadastro inteiro).
            Assert.Empty(await ferramentas.ForSessionAsync("S1", Pedido(agente with { LeituraIsolada = false })));
            var servidor = Assert.Single(await ferramentas.ForSessionAsync("S2", Pedido(agente)));
            Assert.Equal(ServidorMcpDePlanilhas.ArgumentoDaExecucao, servidor.Confinado!.Argumentos[^1]);
            Assert.Equal([ServidorMcpDePlanilhas.EscritaPorPedido], servidor.PreAuthorizedTools);
            ferramentas.EndSession("S2");
            // Execução que não é de demanda de projeto ativo: nenhuma.
            var semDemanda = new Cenario(ambiente, "vendas", comDemanda: false);
            Assert.Empty(await ferramentas.ForSessionAsync("S3", Pedido(agente with { PlanilhasDaExecucao = semDemanda.Escopo })));
            // A sessão isolada interativa continua com o servidor e o canal de sempre.
            var comum = Assert.Single(await ferramentas.ForSessionAsync("S4", Pedido(agente with { PlanilhasDaExecucao = null })));
            Assert.Equal(ServidorMcpDePlanilhas.Argumento, comum.Confinado!.Argumentos[^3]);
            Assert.Null(comum.PreAuthorizedTools);
            ferramentas.EndSession("S4");
        }
        finally
        {
            Directory.Delete(raiz, recursive: true);
        }
    }

    // Ledger, autorizações e gateway falsos: o pedido e a autorização são o domínio de verdade (payload, hash, estados, FaltaParaAprovar), e
    // a execução segue o gateway (AD-72): remontar, cancelar com o aviso, conferir o hash, executar e encerrar. O provedor é o adaptador
    // real do Google sobre o emulador, com um gancho antes de cada leitura.
    private sealed class Cenario
    {
        private static readonly string HashDoAgente = new('e', 64);

        public Cenario(AmbienteDePlanilhas ambiente, string chave, bool comDemanda = true, bool arquivado = false)
        {
            var agora = DateTimeOffset.UtcNow;
            Projeto = new ProjetoOperacional(chave, "Projeto " + chave, Canal, Dono, null, null, ["contatos"], null, null, agora);
            var projeto = Projeto;
            var demanda = new Demanda(1, projeto, "Contatar clientes", "Atualizar o status", ["Status atualizado"], TipoDeDestinatario.Agente,
                "contatos", PrioridadeDaDemanda.Media, null, OrigemDaDemanda.Pessoa, null, "d-" + chave, true, agora);
            if (arquivado) projeto.Arquivar(agora);
            // O agente da etapa de verdade, na versão do pedido: o gateway real confere que ele segue ativo nela.
            var agenteDaEtapa = new Dante.Domain.Agentes.Agente("contatos", null, null, 1, agora);
            var versaoDoAgente = agenteDaEtapa.NovaVersao(new Dante.Domain.Agentes.ConfiguracaoDoAgente(AgentKind.Claude,
                AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false), 1, agora);
            var versao = versaoDoAgente.Id;
            var execucao = new Execucao(7, TipoDeExecucao.Tarefa, Canal, Dono, "{}", null, agora, versao,
                idDemanda: comDemanda ? demanda.Id : null);
            Escopo = new EscopoDePlanilhasDaExecucao(execucao.Id, Guid.NewGuid());
            Fatos = new FatosDoPedido(projeto.Id, new GrupoAutorizado("contatos", HashDoAgente), null);
            var execucoes = Falso<IExecucaoRepository>.Criar((m, a) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult((Guid)a[0]! == execucao.Id ? execucao : null) : throw new NotSupportedException(m.Name));
            var demandas = Falso<IDemandaRepository>.Criar((m, a) => m.Name == nameof(IDemandaRepository.ObterPorIdAsync)
                ? Task.FromResult((Guid)a[0]! == demanda.Id ? demanda : null) : throw new NotSupportedException(m.Name));
            var projetos = Falso<IProjetoOperacionalRepository>.Criar((m, a) => m.Name == nameof(IProjetoOperacionalRepository.ObterPorIdAsync)
                ? Task.FromResult((Guid)a[0]! == projeto.Id ? projeto : null) : throw new NotSupportedException(m.Name));
            var aprovacoes = Falso<IAprovacaoDeAcaoRepository>.Criar((m, a) => m.Name == nameof(IAprovacaoDeAcaoRepository.ObterPorIdAsync)
                ? Task.FromResult(Pedidos.FirstOrDefault(p => p.Id == (Guid)a[0]!)) : throw new NotSupportedException(m.Name));
            var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((m, a) => m.Name switch
            {
                nameof(IAutorizacaoPreviaRepository.ObterIdEmVigorDoProjetoAsync) => Task.FromResult(EmVigor((Guid)a[0]!)),
                nameof(IAutorizacaoPreviaRepository.ObterPorIdAsync) or nameof(IAutorizacaoPreviaRepository.ObterParaAtualizarAsync) =>
                    Task.FromResult(Autorizadas.LastOrDefault(x => x.Id == (Guid)a[0]!)),
                nameof(IAutorizacaoPreviaRepository.LerFatosDoPedidoAsync) => Task.FromResult(Fatos),
                nameof(IAutorizacaoPreviaRepository.ContarUsosAsync) => Task.FromResult(Usos((Guid)a[0]!)),
                _ => throw new NotSupportedException(m.Name)
            });
            Func<System.Reflection.MethodInfo, object?[], object?> naoUsado = (m, _) => throw new NotSupportedException(m.Name);
            var versoes = Falso<IVersaoDoAgenteRepository>.Criar((m, a) => m.Name == nameof(IVersaoDoAgenteRepository.ObterPorIdAsync)
                ? Task.FromResult((Guid)a[0]! == versao ? versaoDoAgente : null) : throw new NotSupportedException(m.Name));
            var agentes = Falso<IAgenteRepository>.Criar((m, a) => m.Name == nameof(IAgenteRepository.ObterPorIdAsync)
                ? Task.FromResult((Guid)a[0]! == agenteDaEtapa.Id ? agenteDaEtapa : null) : throw new NotSupportedException(m.Name));
            var unidade = Falso<IUnitOfWorkDaOrquestracao>.Criar((m, _) =>
            {
                if (m.Name != nameof(IUnitOfWorkDaOrquestracao.SalvarAlteracoesAsync)) throw new NotSupportedException(m.Name);
                Gravacoes++;
                return Task.CompletedTask;
            });
            var fila = Falso<IFilaDeTrabalho>.Criar((m, a) => m.Name == nameof(IFilaDeTrabalho.ExecutarEmTransacaoAsync)
                ? ((Func<CancellationToken, Task>)a[0]!)((CancellationToken)a[1]!) : throw new NotSupportedException(m.Name));
            // O gateway de verdade decide pela autorização conferida, com ela travada e os usos contados (#419, #430).
            var real = new AprovacoesDeAcaoAppService(aprovacoes.Servico, execucoes.Servico, Falso<IEtapaDaExecucaoRepository>.Criar(naoUsado).Servico,
                versoes.Servico, agentes.Servico, unidade.Servico, autorizacoes.Servico, Falso<IIssueDaEsteiraRepository>.Criar(naoUsado).Servico,
                Falso<IEventoDeOrquestracaoRepository>.Criar(naoUsado).Servico, fila: fila.Servico);
            Gateway = real;
            gateway = Falso<IAprovacoesDeAcaoAppService>.Criar((m, a) => m.Name switch
            {
                nameof(IAprovacoesDeAcaoAppService.SolicitarAsync) => Task.FromResult(Solicitar((SolicitacaoDeAcaoDto)a[0]!, execucao, versao)),
                nameof(IAprovacoesDeAcaoAppService.AprovarEscritaEmPlanilhaPorAutorizacaoAsync) =>
                    real.AprovarEscritaEmPlanilhaPorAutorizacaoAsync((Guid)a[0]!, (Guid)a[1]!, (string)a[2]!, (CancellationToken)a[3]!),
                nameof(IAprovacoesDeAcaoAppService.ExecutarAsync) => ExecutarAsync((Guid)a[0]!, (ExecucaoDaAcaoProtegida)a[1]!,
                    (CancellationToken)a[2]!),
                _ => throw new NotSupportedException(m.Name)
            });
            Provedor = Falso<IPlanilhaService>.Criar((m, a) =>
            {
                if (m.Name == nameof(IPlanilhaService.LerAsync)) AntesDeLer?.Invoke();
                try
                {
                    return m.Invoke(ambiente.Adapter, a);
                }
                catch (System.Reflection.TargetInvocationException erro) when (erro.InnerException is not null)
                {
                    throw erro.InnerException;
                }
            });
            Instantaneos = new Dante.Infrastructure.Planilhas.InstantaneosDePedidosDePlanilhaEmArquivo(Path.Combine(ambiente.Diretorio, "planilhas"));
            Servico = new PlanilhasDaExecucaoAppService(Provedor.Servico, ambiente.OAuth, ambiente.Cadastro, ambiente.Auditoria, Instantaneos,
                execucoes.Servico, demandas.Servico, projetos.Servico, aprovacoes.Servico, autorizacoes.Servico, gateway.Servico);
        }

        private readonly Falso<IAprovacoesDeAcaoAppService> gateway;
        private AutorizacaoPrevia? autorizacao;

        public PlanilhasDaExecucaoAppService Servico { get; }
        public EscopoDePlanilhasDaExecucao Escopo { get; }
        public ProjetoOperacional Projeto { get; }
        public FatosDoPedido Fatos { get; }
        public Falso<IPlanilhaService> Provedor { get; }
        public IInstantaneosDePedidosDePlanilha Instantaneos { get; }
        public Action? AntesDeLer { get; set; }
        public List<AprovacaoDeAcao> Pedidos { get; } = [];
        public List<SolicitacaoDeAcaoDto> Solicitacoes { get; } = [];
        public List<AutorizacaoPrevia> Autorizadas { get; } = [];
        public IEnumerable<string> ChamadasAoGateway => gateway.Chamadas.Select(c => c.Metodo);
        public AprovacoesDeAcaoAppService Gateway { get; }
        // Gravações do ledger pelo gateway real: decisão gravada é uso contado.
        public int Gravacoes { get; private set; }
        // Chamado depois de cada consulta da autorização em vigor do projeto: o que muda nela entre a conferência e a decisão.
        public Action? DepoisDeConsultarAEmVigor { get; set; }

        private Guid? EmVigor(Guid idProjeto)
        {
            var id = idProjeto == Projeto.Id ? Autorizacao?.Id : null;
            DepoisDeConsultarAEmVigor?.Invoke();
            return id;
        }

        private (int Total, int Desde) Usos(Guid idAutorizacao)
        {
            var usos = Pedidos.Count(p => p.IdAutorizacaoPrevia == idAutorizacao);
            return (usos, usos);
        }

        // A autorização do projeto em vigor; nula, nenhuma.
        public AutorizacaoPrevia? Autorizacao
        {
            get => autorizacao;
            set
            {
                autorizacao = value;
                if (value is not null) Autorizadas.Add(value);
            }
        }

        // Autorização por projeto confirmada, para o agente da etapa, com planilha.escrever, o modelo do texto escrito e os limites dados.
        public AutorizacaoPrevia Autorizar(params LimiteDePlanilha[] limites)
        {
            var quando = DateTimeOffset.UtcNow.AddMinutes(-1);
            var nova = AutorizacaoPrevia.DoProjeto(Projeto.Id, Canal, Dono, [], [Fatos.Agente!], [CatalogoDeAcoes.EscreverPlanilha.Nome],
                [AutorizacaoPrevia.HashDoModelo("contatado")], 10, 10, quando, quando.AddDays(7), limites);
            nova.Confirmar(Canal, Dono, nova.Hash, quando);
            Autorizadas.Add(nova);
            return nova;
        }

        private PedidoDeAcaoDto Solicitar(SolicitacaoDeAcaoDto solicitacao, Execucao execucao, Guid versao)
        {
            Solicitacoes.Add(solicitacao);
            var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.Obter(solicitacao.Acao)!, solicitacao.IdExecucao, null, solicitacao.Alvo, [],
                SolicitanteDaAcao.Agente(versao, HashDoAgente), solicitacao.ParametrosJson);
            if (Pedidos.FirstOrDefault(p => p.Hash == payload.Hash && !p.Terminal) is { } vigente) return new(Dto(vigente), false);
            var pedido = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, DateTimeOffset.UtcNow);
            Pedidos.Add(pedido);
            return new(Dto(pedido), true);
        }

        private async Task<ExecucaoDeAcaoDto> ExecutarAsync(Guid id, ExecucaoDaAcaoProtegida execucao, CancellationToken token)
        {
            var pedido = Pedidos.Single(p => p.Id == id);
            if (!ReferenceEquals(execucao.Acao, CatalogoDeAcoes.EscreverPlanilha) || pedido.Estado != EstadoDaAprovacaoDeAcao.Aprovada)
                return new(ResultadoDaExecucaoDeAcao.NaoAutorizada, Dto(pedido));
            PayloadDaAcao atual;
            try
            {
                atual = await execucao.RemontarPayload(pedido, token);
            }
            catch (RemontagemRecusadaComAvisoException aviso)
            {
                pedido.Cancelar(aviso.Message, DateTimeOffset.UtcNow);
                return new(ResultadoDaExecucaoDeAcao.Revogada, Dto(pedido));
            }
            if (pedido.IniciarExecucao(atual, DateTimeOffset.UtcNow) != InicioDaExecucaoDaAcao.Iniciada)
                return new(ResultadoDaExecucaoDeAcao.PayloadAlterado, Dto(pedido));
            switch (await execucao.Executar(pedido, token))
            {
                case DesfechoDaAcaoProtegida.Executada executada:
                    pedido.Concluir(executada.Resultado, DateTimeOffset.UtcNow);
                    return new(ResultadoDaExecucaoDeAcao.Executada, Dto(pedido));
                case DesfechoDaAcaoProtegida.SemEfeito semEfeito:
                    pedido.Falhar(semEfeito.Motivo, DateTimeOffset.UtcNow);
                    return new(ResultadoDaExecucaoDeAcao.Falhou, Dto(pedido));
                default:
                    pedido.MarcarIncerta("incerta", null, DateTimeOffset.UtcNow);
                    return new(ResultadoDaExecucaoDeAcao.Incerta, Dto(pedido));
            }
        }

        private static AprovacaoDeAcaoDto Dto(AprovacaoDeAcao a) => new(a.Id, a.Acao, a.Acao, a.Risco, a.Alvo, "E7", "agente",
            a.CanalDoDono, a.IdDoDono, a.Hash, a.Estado, a.CriadaEm, a.ExpiraEm, a.DecididaEm, a.Motivo, a.Resultado,
            AprovacoesDeAcaoAppService.Parametros(a.Payload), a.IdAutorizacaoPrevia);
    }
}
