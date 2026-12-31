using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application;
using Dante.Application.Agentes;
using Dante.Application.CapturaDeConhecimento;
using Dante.Application.Conhecimentos;
using Dante.Application.Contextos;
using Dante.Application.Demandas;
using Dante.Application.EspacosDeConhecimento;
using Dante.Application.Execucoes;
using Dante.Application.Projetos;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Agentes;
using Dante.Domain.CapturaDeConhecimento;
using Dante.Domain.Conhecimentos;
using Dante.Domain.EspacosDeConhecimento;
using Dante.Domain.Execucoes;
using Dante.Domain.Projetos;
using Dante.Infrastructure.SegurancaDoBrain;
using Dante.Worker.Brain;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;
using Dante.Worker.Sessions;
using Dante.Worker.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #421 (AD-123): memória compartilhada por projeto e equipe em sessões sem mensagem do Telegram, sem banco. O escopo é
// fixado na abertura (dono da raiz, espaço/projeto do Brain do projeto operacional, concessão da versão); com Leitura não há
// captura nem correção; captura é sempre candidato pendente com agente, equipe e demanda na proveniência; o fluxo do Telegram
// não muda.
public sealed class MemoriaDoProjetoTests
{
    private static readonly IdentidadeDoBrain Dono = new(AutorizacaoDoBrain.TenantLocal, Guid.NewGuid());
    private static readonly OrigemDaMemoriaDto Origem = new("pesquisador", 1, "vendas", null, "D3");

    // ---- resolução na Application

    [Fact]
    public async Task ResolucaoFixaODonoEOProjetoDoBrainSemConfidencialNemSecreto()
    {
        var brain = new BrainEmMemoria();
        var (espaco, projeto) = brain.Semear(Dono.IdUsuario, "Comercial", "Prospecção");
        var resolucao = await brain.ResolverAsync(Dono, new(EscopoDeMemoria.LeituraECaptura, espaco.Id, projeto.Id, Origem));

        var memoria = Assert.IsType<MemoriaDaSessaoDto>(resolucao.Memoria);
        Assert.Null(resolucao.Recusa);
        Assert.Equal(new AcessoAoBrain(Dono.IdUsuario, espaco.Id, projeto.Id), memoria.Acesso);
        Assert.False(memoria.Acesso.PermitirConfidencial || memoria.Acesso.PermitirSecreto);
        Assert.Equal((Dono, "Comercial", "Prospecção", Origem), (memoria.Identidade, memoria.Espaco, memoria.Projeto, memoria.Origem));
        Assert.True(memoria.PermiteCaptura);
        Assert.False((await brain.ResolverAsync(Dono, new(EscopoDeMemoria.Leitura, espaco.Id, projeto.Id, Origem))).Memoria!.PermiteCaptura);
    }

    [Fact]
    public async Task SemConcessaoOuSemVinculoCompletoNaoHaMemoria()
    {
        var brain = new BrainEmMemoria();
        var (espaco, projeto) = brain.Semear(Dono.IdUsuario, "Comercial", "Prospecção");
        foreach (var vinculo in new VinculoDaMemoriaDto[]
                 {
                     new(EscopoDeMemoria.Nenhuma, espaco.Id, projeto.Id, Origem),
                     new(EscopoDeMemoria.Leitura, null, null, Origem),
                     // Só o espaço daria acesso a tudo o que não tem projeto nele: não é memória de projeto.
                     new(EscopoDeMemoria.Leitura, espaco.Id, null, Origem),
                     new(EscopoDeMemoria.LeituraECaptura, null, projeto.Id, Origem)
                 })
            Assert.Equal(ResolucaoDaMemoriaDto.SemMemoria, await brain.ResolverAsync(Dono, vinculo));
        // Sem memória pedida, nem a identidade é exigida.
        Assert.Equal(ResolucaoDaMemoriaDto.SemMemoria, await brain.ResolverAsync(null, new(EscopoDeMemoria.Nenhuma, espaco.Id, projeto.Id, Origem)));
    }

    [Fact]
    public async Task VinculoDeOutroDonoArquivadoOuInconsistenteRecusa()
    {
        var brain = new BrainEmMemoria();
        var (espaco, projeto) = brain.Semear(Dono.IdUsuario, "Comercial", "Prospecção");
        var (alheio, projetoAlheio) = brain.Semear(Guid.NewGuid(), "De outro", "Outro");
        var (arquivado, projetoArquivado) = brain.Semear(Dono.IdUsuario, "Antigo", "Velho");
        arquivado.Arquivar();
        var (_, projetoEncerrado) = brain.Semear(Dono.IdUsuario, "Atual", "Encerrado");
        projetoEncerrado.Arquivar();
        var (outroTenant, projetoDoOutroTenant) = brain.Semear(Dono.IdUsuario, "Tenant", "Fora", Guid.NewGuid());

        foreach (var (idEspaco, idProjeto) in new[]
                 {
                     (alheio.Id, projetoAlheio.Id),
                     (arquivado.Id, projetoArquivado.Id),
                     (projetoEncerrado.IdEspacoDeConhecimento, projetoEncerrado.Id),
                     // Projeto de outro espaço: o vínculo não se resolve.
                     (espaco.Id, projetoAlheio.Id),
                     (outroTenant.Id, projetoDoOutroTenant.Id),
                     (Guid.NewGuid(), projeto.Id)
                 })
        {
            var resolucao = await brain.ResolverAsync(Dono, new(EscopoDeMemoria.Leitura, idEspaco, idProjeto, Origem));
            Assert.Equal((null, MemoriaDoProjetoAppService.RecusaSemAcesso), (resolucao.Memoria, resolucao.Recusa));
        }
        Assert.Equal(MemoriaDoProjetoAppService.RecusaSemIdentidade,
            (await brain.ResolverAsync(null, new(EscopoDeMemoria.Leitura, espaco.Id, projeto.Id, Origem))).Recusa);
    }

    [Fact]
    public async Task EquipesCompartilhamSoQuandoOsProjetosApontamParaOMesmoProjetoDoBrain()
    {
        var brain = new BrainEmMemoria();
        var (espaco, comum) = brain.Semear(Dono.IdUsuario, "Comercial", "Prospecção");
        var outro = brain.Projeto(espaco, "Marketing");
        var vendas = await brain.ResolverAsync(Dono, new(EscopoDeMemoria.Leitura, espaco.Id, comum.Id,
            new("pesquisador", 1, "vendas", "sdr", "D3")));
        var parceiros = await brain.ResolverAsync(Dono, new(EscopoDeMemoria.LeituraECaptura, espaco.Id, comum.Id,
            new("redator", 2, "parceiros", "conteudo", "D9")));
        var marketing = await brain.ResolverAsync(Dono, new(EscopoDeMemoria.Leitura, espaco.Id, outro.Id,
            new("redator", 2, "marketing", "conteudo", "D10")));

        Assert.Equal(vendas.Memoria!.Acesso, parceiros.Memoria!.Acesso);
        Assert.NotEqual(vendas.Memoria.Acesso, marketing.Memoria!.Acesso);
        Assert.Equal(outro.Id, marketing.Memoria.Acesso.IdProjeto);
    }

    // ---- servidor stdio e canal do Worker

    [Fact]
    public void ServidorDaMemoriaListaSoAsFerramentasDaConcessao()
    {
        string[] Nomes(EscopoDeMemoria concessao) => ServidorMcpDoBrain.Lista(ServidorMcpDoBrain.FerramentasDaMemoria(concessao))["tools"]!
            .AsArray().Select(f => (string)f!["name"]!).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["brain_buscar_conhecimento", "brain_listar_candidatos", "brain_obter_escopo"], Nomes(EscopoDeMemoria.Leitura));
        Assert.Equal(["brain_buscar_conhecimento", "brain_capturar_conhecimento", "brain_corrigir_candidato", "brain_listar_candidatos",
            "brain_obter_escopo"], Nomes(EscopoDeMemoria.LeituraECaptura));
        Assert.Empty(Nomes(EscopoDeMemoria.Nenhuma));
        // Confirmar e o que exige pessoa nunca aparecem: confirmar é ato do dono.
        foreach (var concessao in new[] { EscopoDeMemoria.Leitura, EscopoDeMemoria.LeituraECaptura })
            Assert.DoesNotContain(Nomes(concessao), nome => nome is "brain_confirmar_candidato" or "brain_cancelar_candidato" or
                "brain_atualizar_conhecimento" or "brain_consolidar_duplicatas" or "brain_criar_relacao" or "brain_capturar_em_outro_projeto" or
                "brain_registrar_evidencia" or "brain_atualizar_contexto_de_trabalho" or "brain_mostrar_origem");
        // Sem filtro, o servidor do Telegram continua com todas.
        Assert.Equal(ServidorMcpDoBrain.Ferramentas.Count, ServidorMcpDoBrain.Lista()["tools"]!.AsArray().Count);
    }

    [Fact]
    public async Task ServidorComLeituraRecusaCapturaECorrecaoSemEncaminhar()
    {
        var encaminhadas = new List<string>();
        var pedidos = string.Join("\n",
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"brain_capturar_conhecimento","arguments":{"conteudo":"x","natureza":"ConclusaoDoAgente","justificativa":"y"}}}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"brain_corrigir_candidato","arguments":{"id":"x","revisao":1,"conteudo":"x","natureza":"ConclusaoDoAgente","justificativa":"y"}}}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"brain_confirmar_candidato","arguments":{"id":"x","revisao":1}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"brain_obter_escopo","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":5,"method":"initialize"}""") + "\n";
        var saida = new StringWriter();
        await ServidorMcpDoBrain.ExecutarAsync(new StringReader(pedidos), saida, (nome, _, _) =>
        {
            encaminhadas.Add(nome);
            return Task.FromResult(ServidorMcpDoBrain.Resultado(new { ok = true }));
        }, permitidas: ServidorMcpDoBrain.FerramentasDaMemoria(EscopoDeMemoria.Leitura));

        var respostas = saida.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToArray();
        Assert.Equal(["brain_obter_escopo"], encaminhadas);
        foreach (var recusada in respostas.Take(3))
        {
            Assert.True((bool)recusada["result"]!["isError"]!);
            Assert.Contains("entrada_invalida", (string)recusada["result"]!["content"]![0]!["text"]!);
        }
        Assert.Contains("memória do projeto", (string)respostas[4]["result"]!["instructions"]!);
        // Argumento de memória desconhecido: o processo não sobe.
        Assert.Equal(1, await ServidorMcpDoBrain.ExecutarProcessoAsync([ServidorMcpDoBrain.Argumento, "--pipe", "dante-brain-x",
            ServidorMcpDoBrain.ArgumentoDaMemoria, "tudo"]));
    }

    [Fact]
    public async Task ComLeituraCapturaECorrecaoSaoRecusadasAntesDeQualquerEscopo()
    {
        var escopos = new EscoposContados();
        var operacoes = new OperacoesDaMemoriaDoProjeto(escopos);
        var memoria = Memoria(EscopoDeMemoria.Leitura);
        foreach (var (nome, args) in new (string, object)[]
                 {
                     ("brain_capturar_conhecimento", new { conteudo = "x", natureza = "ConclusaoDoAgente", justificativa = "y" }),
                     ("brain_corrigir_candidato", new { id = Guid.NewGuid().ToString(), revisao = 1, conteudo = "x", natureza = "ConclusaoDoAgente", justificativa = "y" }),
                     ("brain_confirmar_candidato", new { id = Guid.NewGuid().ToString(), revisao = 1 }),
                     ("brain_atualizar_conhecimento", new { id = Guid.NewGuid().ToString(), revisao = 1, conteudo = "x", natureza = "ConclusaoDoAgente", justificativa = "y" })
                 })
        {
            var erro = await Assert.ThrowsAnyAsync<Exception>(() =>
                operacoes.ExecutarAsync(memoria, "i", "S1", nome, JsonSerializer.SerializeToElement(args)));
            Assert.Equal(CategoriaDeErroMcp.EntradaInvalida, ErrosDoBrainMcp.Classificar(erro));
        }
        Assert.Equal(0, escopos.Criados);
    }

    [Fact]
    public async Task CapturaGeraCandidatoDoProjetoComAgenteEquipeEDemandaNaProveniencia()
    {
        var (servicos, captura, _) = Servicos();
        var memoria = Memoria(EscopoDeMemoria.LeituraECaptura, servicos.Projeto) with { Origem = new("pesquisador", 3, "vendas", "sdr", "D3") };
        var operacoes = new OperacoesDaMemoriaDoProjeto(servicos.Escopos);
        var resposta = JsonSerializer.SerializeToElement(await operacoes.ExecutarAsync(memoria, "a1b2", "S7", "brain_capturar_conhecimento",
            JsonSerializer.SerializeToElement(new { conteudo = "Clientes do varejo pedem prazo de 30 dias.", natureza = "ConclusaoDoAgente", justificativa = "visto na demanda" })));

        var dto = Assert.Single(captura.Capturadas);
        Assert.Equal((servicos.Espaco.Id, (Guid?)servicos.Projeto.Id), (dto.IdEspacoDeConhecimento, dto.IdProjeto));
        Assert.Equal(NaturezaDoConteudo.ConclusaoDoAgente, dto.Natureza);
        Assert.Equal(Dono.IdUsuario, dto.Proveniencia.IdResponsavel);
        Assert.Equal("MCP/agente:pesquisador@v3;equipe:sdr;demanda:D3;sessao:a1b2:S7", dto.Proveniencia.Origem);
        Assert.Equal("projeto-operacional:vendas;demanda:D3", dto.Proveniencia.ReferenciaDaFonte);
        Assert.False(resposta.GetProperty("confirmado").GetBoolean());
        Assert.Equal("Pendente", resposta.GetProperty("candidato").GetProperty("estado").GetString());
        Assert.Empty(captura.AtosDoDono);

        // Sem mensagem do usuário não há declaração literal dele, nem fundamento em fonte.
        foreach (var args in new object[]
                 {
                     new { conteudo = "x", natureza = "DitoPeloUsuario", justificativa = "y" },
                     new { conteudo = "x", natureza = "ConclusaoDoAgente", justificativa = "y", fundamento = new { fonte = "fonte:x@1", citacao = "x" } }
                 })
        {
            var erro = await Assert.ThrowsAsync<ErroDoBrainMcp>(() => operacoes.ExecutarAsync(memoria, "a1b2", "S7",
                "brain_capturar_conhecimento", JsonSerializer.SerializeToElement(args)));
            Assert.Equal(CategoriaDeErroMcp.EntradaInvalida, erro.Categoria);
        }
        Assert.Single(captura.Capturadas);
    }

    [Fact]
    public async Task AgenteNaoListaNemCorrigeCandidatoDeOutroProjeto()
    {
        var (servicos, captura, brain) = Servicos();
        var outro = brain.Projeto(servicos.Espaco, "Marketing");
        var meu = captura.Semear(servicos.Espaco.Id, servicos.Projeto.Id);
        var alheio = captura.Semear(servicos.Espaco.Id, outro.Id);
        var operacoes = new OperacoesDaMemoriaDoProjeto(servicos.Escopos);
        var memoria = Memoria(EscopoDeMemoria.LeituraECaptura, servicos.Projeto);

        var lista = JsonSerializer.SerializeToElement(await operacoes.ExecutarAsync(memoria, "i", "S1", "brain_listar_candidatos",
            JsonSerializer.SerializeToElement(new { })));
        Assert.Equal([meu.Id], lista.GetProperty("candidatos").EnumerateArray().Select(c => c.GetProperty("Id").GetGuid()));

        // De outro projeto ou inexistente: a mesma recusa, sem oráculo.
        foreach (var id in new[] { alheio.Id, Guid.NewGuid() })
        {
            var erro = await Assert.ThrowsAsync<ErroDoBrainMcp>(() => operacoes.ExecutarAsync(memoria, "i", "S1", "brain_corrigir_candidato",
                JsonSerializer.SerializeToElement(new { id = id.ToString(), revisao = 1, conteudo = "x", natureza = "ConclusaoDoAgente", justificativa = "y" })));
            Assert.Equal(CategoriaDeErroMcp.NaoEncontradoOuNaoAutorizado, erro.Categoria);
        }
        Assert.Empty(captura.Corrigidas);
        await operacoes.ExecutarAsync(memoria, "i", "S1", "brain_corrigir_candidato",
            JsonSerializer.SerializeToElement(new { id = meu.Id.ToString(), revisao = 1, conteudo = "novo", natureza = "ConclusaoDoAgente", justificativa = "y" }));
        Assert.Equal((meu.Id, servicos.Projeto.Id), Assert.Single(captura.Corrigidas));
    }

    [Fact]
    public async Task EspacoArquivadoDuranteASessaoEncerraOCanal()
    {
        var (servicos, _, _) = Servicos();
        var operacoes = new OperacoesDaMemoriaDoProjeto(servicos.Escopos);
        var memoria = Memoria(EscopoDeMemoria.Leitura, servicos.Projeto);
        Assert.NotNull(await operacoes.ExecutarAsync(memoria, "i", "S1", "brain_obter_escopo", JsonSerializer.SerializeToElement(new { })));
        servicos.Espaco.Arquivar();
        var erro = await Assert.ThrowsAsync<ErroDoBrainMcp>(() =>
            operacoes.ExecutarAsync(memoria, "i", "S1", "brain_obter_escopo", JsonSerializer.SerializeToElement(new { })));
        Assert.Equal(CategoriaDeErroMcp.EscopoMudou, erro.Categoria);
    }

    [Fact]
    public async Task ProvedorAbreAMemoriaSoSemConversaENaVersaoQueAConcede()
    {
        using var vazio = new ServiceCollection().BuildServiceProvider();
        var escopos = vazio.GetRequiredService<IServiceScopeFactory>();
        var registro = new RegistroDeOperacoesBrain();
        var brain = new TelegramBrain(escopos, new ConfigurationBuilder().Build(), registro);
        using var ferramentas = new FerramentasDoBrainParaAgentes(brain, new OperacoesMcpDoBrain(escopos, registro, brain), registro,
            NullLogger<FerramentasDoBrainParaAgentes>.Instance, memoria: new OperacoesDaMemoriaDoProjeto(escopos));
        var memoria = Memoria(EscopoDeMemoria.Leitura);

        var servidor = Assert.Single(await ferramentas.ForSessionAsync("S1", Pedido(Agente(EscopoDeMemoria.Leitura) with { Memoria = memoria })));
        Assert.Equal(ServidorMcpDoBrain.Nome, servidor.Name);
        Assert.Equal([ServidorMcpDoBrain.ArgumentoDaMemoria, ServidorMcpDoBrain.MemoriaDeLeitura], servidor.Arguments.TakeLast(2));
        Assert.Equal(["brain_obter_escopo", "brain_buscar_conhecimento", "brain_listar_candidatos"], servidor.ReadOnlyTools);
        Assert.NotNull(servidor.Confinado);
        Assert.Contains("memória do projeto", ContratoDoBrainParaAgentes.ParaSessao([servidor]));
        ferramentas.EndSession("S1");

        // Concessão diferente da versão, outro agente ou outra versão, versão sem Brain, sem escopo: nada.
        Assert.Empty(await ferramentas.ForSessionAsync("S2", Pedido(Agente(EscopoDeMemoria.LeituraECaptura) with { Memoria = memoria })));
        Assert.Empty(await ferramentas.ForSessionAsync("S3", Pedido(Agente(EscopoDeMemoria.Leitura) with
        { Memoria = memoria with { Origem = memoria.Origem with { Agente = "outro" } } })));
        Assert.Empty(await ferramentas.ForSessionAsync("S4", Pedido(Agente(EscopoDeMemoria.Leitura) with
        { Memoria = memoria with { Origem = memoria.Origem with { VersaoDoAgente = 2 } } })));
        Assert.Empty(await ferramentas.ForSessionAsync("S5", Pedido(Agente(EscopoDeMemoria.Nenhuma, brain: false) with { Memoria = memoria })));
        Assert.Empty(await ferramentas.ForSessionAsync("S6", Pedido(Agente(EscopoDeMemoria.Leitura))));
        // Com conversa autenticada vale o fluxo do Telegram (aqui sem Brain configurado: nada), não a memória do projeto.
        Assert.Empty(await ferramentas.ForSessionAsync("S7", Pedido(Agente(EscopoDeMemoria.Leitura) with { Memoria = memoria }) with
        { BrainConversation = new ContextoDeFerramentas(42, 42, null, 1, "oi", null) }));
        // Sem o canal da memória composto, também nada.
        using var semMemoria = new FerramentasDoBrainParaAgentes(brain, new OperacoesMcpDoBrain(escopos, registro, brain), registro,
            NullLogger<FerramentasDoBrainParaAgentes>.Instance);
        Assert.Empty(await semMemoria.ForSessionAsync("S8", Pedido(Agente(EscopoDeMemoria.Leitura) with { Memoria = memoria })));
    }

    [Fact]
    public void InstrucoesDaSessaoDoTelegramNaoMudam()
    {
        var telegram = new AgentToolServer(ServidorMcpDoBrain.Nome, "dotnet", [ServidorMcpDoBrain.Argumento, "--pipe", "dante-brain-x"],
            new Dictionary<string, string>(), []);
        Assert.Equal(ContratoDoBrainParaAgentes.Instrucoes + "\n" +
            "O servidor dante_brain foi disponibilizado nesta sessão; use suas ferramentas internas.", ContratoDoBrainParaAgentes.ParaSessao([telegram]));
        Assert.StartsWith(ContratoDoBrainParaAgentes.Instrucoes, ContratoDoBrainParaAgentes.ParaSessao([]));
    }

    // ---- abertura pelo orquestrador (demanda)

    [Fact]
    public async Task DemandaAbreASessaoComAMemoriaDoVinculoLidoNaTentativaETrocarOVinculoValeParaASeguinte()
    {
        await using var ambiente = await AmbienteDaDemanda.CriarAsync(EscopoDeMemoria.LeituraECaptura);
        var (espaco, primeiro) = ambiente.Brain.Semear(ambiente.Dono.IdUsuario, "Comercial", "Prospecção");
        var segundo = ambiente.Brain.Projeto(espaco, "Parcerias");

        ambiente.Pedidos.Pedido = ambiente.Pedido() with { IdEspacoDoBrain = espaco.Id, IdProjetoDoBrain = primeiro.Id };
        var memoria = await ambiente.ExecutarAsync();
        Assert.Equal(new AcessoAoBrain(ambiente.Dono.IdUsuario, espaco.Id, primeiro.Id), memoria!.Acesso);
        Assert.Equal((EscopoDeMemoria.LeituraECaptura, new OrigemDaMemoriaDto("pesquisador", ambiente.Versao.Numero, "vendas", null, "D3")),
            (memoria.Concessao, memoria.Origem));

        // O dono troca o vínculo do projeto: a sessão já aberta guardou o escopo antigo; a tentativa seguinte abre no novo.
        ambiente.Pedidos.Pedido = ambiente.Pedido() with { IdEspacoDoBrain = espaco.Id, IdProjetoDoBrain = segundo.Id };
        var seguinte = await ambiente.ExecutarAsync();
        Assert.Equal(segundo.Id, seguinte!.Acesso.IdProjeto);
        Assert.Equal(primeiro.Id, memoria.Acesso.IdProjeto);

        // Sem vínculo, a sessão abre sem memória.
        ambiente.Pedidos.Pedido = ambiente.Pedido();
        Assert.Null(await ambiente.ExecutarAsync());
    }

    [Fact]
    public async Task MemoriaPedidaSemAcessoRecusaAEtapaSemAbrirSessao()
    {
        await using var ambiente = await AmbienteDaDemanda.CriarAsync(EscopoDeMemoria.Leitura);
        var (alheio, projetoAlheio) = ambiente.Brain.Semear(Guid.NewGuid(), "De outro", "Outro");
        ambiente.Pedidos.Pedido = ambiente.Pedido() with { IdEspacoDoBrain = alheio.Id, IdProjetoDoBrain = projetoAlheio.Id };
        var erro = await ambiente.RecusadaAsync();
        Assert.Equal("memória do projeto: " + MemoriaDoProjetoAppService.RecusaSemAcesso, erro);

        // Dono fora do canal com identidade no Brain (aqui a CLI supervisionada): recusa, sem memória alternativa.
        var (espaco, projeto) = ambiente.Brain.Semear(ambiente.Dono.IdUsuario, "Comercial", "Prospecção");
        ambiente.Pedidos.Pedido = ambiente.Pedido() with { IdEspacoDoBrain = espaco.Id, IdProjetoDoBrain = projeto.Id };
        Assert.Equal("memória do projeto: " + MemoriaDoProjetoAppService.RecusaSemIdentidade,
            await ambiente.RecusadaAsync(ExecutorDeDemandasTests.Alvo with { Canal = "cli-local" }));
    }

    [Fact]
    public async Task SemBrainNoHostAMemoriaPedidaRecusaEANenhumaAbreComoAntes()
    {
        await using var ambiente = await AmbienteDaDemanda.CriarAsync(EscopoDeMemoria.Leitura, semBrain: true);
        ambiente.Pedidos.Pedido = ambiente.Pedido() with { IdEspacoDoBrain = Guid.NewGuid(), IdProjetoDoBrain = Guid.NewGuid() };
        Assert.Equal("memória do projeto: " + AberturaDaMemoriaDoProjeto.RecusaIndisponivel, await ambiente.RecusadaAsync());

        await using var nenhuma = await AmbienteDaDemanda.CriarAsync(EscopoDeMemoria.Nenhuma, semBrain: true);
        nenhuma.Pedidos.Pedido = nenhuma.Pedido() with { IdEspacoDoBrain = Guid.NewGuid(), IdProjetoDoBrain = Guid.NewGuid() };
        Assert.Null(await nenhuma.ExecutarAsync());
    }

    // ---- demandas em plan: só a captura da concessão roda sem pessoa (#421)

    [Fact]
    public async Task ProvedorPreAutorizaSoCriarECorrigirCandidatoComLeituraECaptura()
    {
        var captura = await ServidorDoProvedorAsync(EscopoDeMemoria.LeituraECaptura);
        Assert.Equal(["brain_capturar_conhecimento", "brain_corrigir_candidato"], captura.PreAuthorizedTools);
        Assert.Null((await ServidorDoProvedorAsync(EscopoDeMemoria.Leitura)).PreAuthorizedTools);

        // Claude em plan (o perfil das demandas): a captura entra em --allowedTools só com LeituraECaptura; confirmar,
        // descartar e o resto nunca.
        string[] Permitidas(AgentToolServer servidor)
        {
            var argumentos = ClaudeSessionDriver.BuildArguments("s", new AgentSessionStartOptions(AppContext.BaseDirectory,
                Profile: AgentPermissionProfile.Plan, ToolServers: [servidor]));
            return argumentos[argumentos.IndexOf("--allowedTools") + 1].Split(',');
        }
        Assert.Equal(["mcp__dante_brain__brain_obter_escopo", "mcp__dante_brain__brain_buscar_conhecimento",
            "mcp__dante_brain__brain_listar_candidatos", "mcp__dante_brain__brain_capturar_conhecimento",
            "mcp__dante_brain__brain_corrigir_candidato"], Permitidas(captura));
        Assert.Equal(["mcp__dante_brain__brain_obter_escopo", "mcp__dante_brain__brain_buscar_conhecimento",
            "mcp__dante_brain__brain_listar_candidatos"], Permitidas(await ServidorDoProvedorAsync(EscopoDeMemoria.Leitura)));
    }

    // Codex em plan: com LeituraECaptura, só criar e corrigir candidato do dante_brain da memória são aceitos sem chegar a
    // ninguém. Com Leitura nada de escrita, e o dante_brain do Telegram (sem --memoria) não pré-autoriza nada, mesmo que
    // declare: confirmar e o resto continuam recusados.
    [Theory]
    [InlineData(EscopoDeMemoria.LeituraECaptura, "mcp-memoria-captura", "accept")]
    [InlineData(EscopoDeMemoria.LeituraECaptura, "mcp-memoria-corrigir", "accept")]
    [InlineData(EscopoDeMemoria.LeituraECaptura, "mcp-memoria-confirmar", "decline")]
    [InlineData(EscopoDeMemoria.LeituraECaptura, "mcp-outro-servidor", "decline")]
    [InlineData(EscopoDeMemoria.LeituraECaptura, "mcp", "decline")]
    [InlineData(EscopoDeMemoria.Leitura, "mcp-memoria-captura", "decline")]
    [InlineData(EscopoDeMemoria.Leitura, "mcp-memoria-corrigir", "decline")]
    [InlineData(EscopoDeMemoria.Nenhuma, "mcp-memoria-captura", "decline")]
    public async Task CodexEmPlanAceitaSoACapturaDaMemoriaConcedida(EscopoDeMemoria concessao, string cenario, string acao)
    {
        // Nenhuma: o servidor do Telegram, sem modo de memória, que declara a captura como pré-autorizada.
        var servidor = concessao == EscopoDeMemoria.Nenhuma
            ? new AgentToolServer(ServidorMcpDoBrain.Nome, "dotnet", [ServidorMcpDoBrain.Argumento, "--pipe", "dante-brain-x"],
                new Dictionary<string, string>(), [], ["brain_capturar_conhecimento"])
            : await ServidorDoProvedorAsync(concessao);
        await using var driver = new CodexSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, Profile: AgentPermissionProfile.Plan,
            ToolServers: [servidor]));
        await using var eventos = driver.ReadEventsAsync().GetAsyncEnumerator();
        await driver.StartTurnAsync(cenario);
        var turno = new List<AgentEvent>();
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            Assert.True(await eventos.MoveNextAsync().AsTask().WaitAsync(prazo.Token));
            turno.Add(eventos.Current);
            if (eventos.Current is TurnCompletedEvent) break;
        }
        Assert.Empty(turno.OfType<ApprovalRequestedEvent>());
        Assert.Equal($"mcp:{acao}", turno.OfType<MessageCompletedEvent>().Single().Text);
    }

    [Fact]
    public void AvisoDaDemandaSoAbreExcecaoParaACapturaNaMemoria()
    {
        Assert.Equal(ConclusaoDaDemanda.AvisoDaExecucao, ConclusaoDaDemanda.Aviso(false));
        Assert.StartsWith(ConclusaoDaDemanda.AvisoDaExecucao, ConclusaoDaDemanda.Aviso(true));
        Assert.Contains("brain_capturar_conhecimento e brain_corrigir_candidato", ConclusaoDaDemanda.Aviso(true));
        Assert.Contains("não confirmada", ConclusaoDaDemanda.Aviso(true));
        var pedido = new PedidoDaDemandaDto { CodigoDaDemanda = "D3", Titulo = "t", Objetivo = "o", CriteriosDeAceite = ["c"] };
        Assert.DoesNotContain("A única exceção", ConclusaoDaDemanda.Prompt(pedido));
        Assert.Contains(ConclusaoDaDemanda.AvisoDaExecucaoComCaptura, ConclusaoDaDemanda.Prompt(pedido, capturaNaMemoria: true));
    }

    [Theory]
    [InlineData(EscopoDeMemoria.LeituraECaptura, true)]
    [InlineData(EscopoDeMemoria.Leitura, false)]
    public async Task DemandaComMemoriaEntregueAlinhaAvisoEPromptAConcessao(EscopoDeMemoria concessao, bool captura)
    {
        await using var ambiente = await AmbienteDaDemanda.CriarAsync(concessao);
        var (espaco, projeto) = ambiente.Brain.Semear(ambiente.Dono.IdUsuario, "Comercial", "Prospecção");
        ambiente.Pedidos.Pedido = ambiente.Pedido() with { IdEspacoDoBrain = espaco.Id, IdProjetoDoBrain = projeto.Id };
        Assert.NotNull(await ambiente.ExecutarAsync());
        var driver = ambiente.UltimoDriver!;
        Assert.Equal(AgentPermissionProfile.Plan, driver.StartOptions!.Profile);
        var turno = Assert.Single(driver.TurnInputs).Text;
        Assert.Contains(ConclusaoDaDemanda.Aviso(captura), driver.StartOptions.ContextInstructions);
        Assert.Contains(ConclusaoDaDemanda.Aviso(captura), turno);
        Assert.Equal(captura, turno.Contains("A única exceção é a memória do projeto", StringComparison.Ordinal));
        Assert.Equal(captura, driver.StartOptions.ContextInstructions!.Contains("A única exceção", StringComparison.Ordinal));
    }

    // ---- memória resolvida e não entregue (#421)

    [Fact]
    public async Task MemoriaResolvidaENaoEntregueRecusaAntesDeIniciarODriverComRepositorio()
    {
        await using var ambiente = await AmbienteDaDemanda.CriarAsync(EscopoDeMemoria.LeituraECaptura);
        var (espaco, projeto) = ambiente.Brain.Semear(ambiente.Dono.IdUsuario, "Comercial", "Prospecção");
        ambiente.Pedidos.Pedido = ambiente.Pedido() with { IdEspacoDoBrain = espaco.Id, IdProjetoDoBrain = projeto.Id };
        Assert.False(ambiente.Pedidos.Pedido.SemRepositorio);
        ambiente.EntregarMemoria = false;
        Assert.Equal("a sessão do agente não foi aberta; o detalhe do driver não é gravado.", await ambiente.NaoIniciadaAsync());

        // Sem memória resolvida, a mesma falta de servidor não muda nada: a sessão abre como antes.
        ambiente.Pedidos.Pedido = ambiente.Pedido();
        Assert.Null(await ambiente.ExecutarAsync());
    }

    [Fact]
    public void SoODanteBrainNoModoDaMemoriaContaComoMemoriaEntregue()
    {
        Assert.False(SessionRegistry.MemoriaEntregue(null));
        Assert.False(SessionRegistry.MemoriaEntregue([]));
        Assert.False(SessionRegistry.MemoriaEntregue([new AgentToolServer(ServidorMcpDoBrain.Nome, "dotnet",
            [ServidorMcpDoBrain.Argumento, "--pipe", "dante-brain-x"], new Dictionary<string, string>(), [])]));
        Assert.False(SessionRegistry.MemoriaEntregue([new AgentToolServer("dante_planilhas", "dotnet",
            ["--mcp-planilhas", ServidorMcpDoBrain.ArgumentoDaMemoria], new Dictionary<string, string>(), [])]));
        Assert.True(SessionRegistry.MemoriaEntregue([ServidorNoModoDaMemoria(EscopoDeMemoria.Leitura)]));
    }

    [Fact]
    public async Task ProvedorSemCanalDaMemoriaFazORegistroRecusarASessao()
    {
        // O provedor real sem o canal da memória composto devolve nada; o registro recusa antes do driver iniciar.
        using var vazio = new ServiceCollection().BuildServiceProvider();
        var escopos = vazio.GetRequiredService<IServiceScopeFactory>();
        var registro = new RegistroDeOperacoesBrain();
        var brain = new TelegramBrain(escopos, new ConfigurationBuilder().Build(), registro);
        using var ferramentas = new FerramentasDoBrainParaAgentes(brain, new OperacoesMcpDoBrain(escopos, registro, brain), registro,
            NullLogger<FerramentasDoBrainParaAgentes>.Instance);
        var drivers = new FakeSessionDriverFactory();
        await using var sessoes = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance, toolServers: ferramentas);
        var agente = Agente(EscopoDeMemoria.Leitura) with { Memoria = Memoria(EscopoDeMemoria.Leitura) };
        var resultado = await sessoes.StartAsync(Pedido(agente));
        Assert.False(resultado.Accepted);
        Assert.Contains("memória do projeto fixada para esta sessão não foi entregue", resultado.Error);
        Assert.All(drivers.Created, d => Assert.Null(d.StartOptions));

        // Sem memória fixada, a mesma sessão abre como antes.
        var comum = await sessoes.StartAsync(Pedido(Agente(EscopoDeMemoria.Leitura)) with { OwnerUserId = 43 });
        Assert.True(comum.Accepted, comum.Error);
    }

    // ---- desfecho real da captura (#421)

    [Theory]
    [InlineData(EstadoDoCandidato.Promovido)]
    [InlineData(EstadoDoCandidato.Rejeitado)]
    [InlineData(EstadoDoCandidato.Descartado)]
    public async Task CapturaDeEquivalenteEncerradoInformaOEstadoRealESemPendenteNovo(EstadoDoCandidato estado)
    {
        var (servicos, captura, _) = Servicos();
        var encerrado = captura.Semear(servicos.Espaco.Id, servicos.Projeto.Id) with
        { Estado = estado, Revisao = 3, IdConhecimento = estado == EstadoDoCandidato.Promovido ? Guid.NewGuid() : null };
        captura.Equivalente = encerrado;
        var operacoes = new OperacoesDaMemoriaDoProjeto(servicos.Escopos);
        var resposta = JsonSerializer.SerializeToElement(await operacoes.ExecutarAsync(Memoria(EscopoDeMemoria.LeituraECaptura, servicos.Projeto),
            "i", "S1", "brain_capturar_conhecimento", JsonSerializer.SerializeToElement(new { conteudo = "pendente", natureza = "ConclusaoDoAgente", justificativa = "y" })));

        Assert.Equal("EquivalenteEncerrado", resposta.GetProperty("desfecho").GetString());
        Assert.Equal(estado.ToString(), resposta.GetProperty("estado").GetString());
        Assert.Equal(estado.ToString(), resposta.GetProperty("equivalente").GetProperty("estado").GetString());
        Assert.Equal(encerrado.Id, resposta.GetProperty("equivalente").GetProperty("Id").GetGuid());
        Assert.False(resposta.GetProperty("candidatoCriado").GetBoolean());
        Assert.False(resposta.GetProperty("origemRegistrada").GetBoolean());
        Assert.False(resposta.GetProperty("confirmado").GetBoolean());
        Assert.False(resposta.TryGetProperty("candidato", out _));
        var instrucao = resposta.GetProperty("instrucao").GetString()!;
        Assert.Contains(estado.ToString(), instrucao);
        Assert.Contains("Nenhum candidato pendente foi criado", instrucao);
        Assert.DoesNotContain("Candidato pendente", instrucao);
        // A deduplicação é a do caso de uso: a captura foi pedida uma vez e nenhum pendente novo apareceu.
        Assert.Single(captura.Capturadas);
        Assert.DoesNotContain(captura.Pendentes, c => c.Id != encerrado.Id);
    }

    [Fact]
    public async Task CapturaInformaCandidatoNovoOuOrigemAcrescentadaAoPendenteEquivalente()
    {
        var (servicos, captura, _) = Servicos();
        var operacoes = new OperacoesDaMemoriaDoProjeto(servicos.Escopos);
        var memoria = Memoria(EscopoDeMemoria.LeituraECaptura, servicos.Projeto);
        var args = JsonSerializer.SerializeToElement(new { conteudo = "Prazo de 30 dias.", natureza = "ConclusaoDoAgente", justificativa = "y" });

        var nova = JsonSerializer.SerializeToElement(await operacoes.ExecutarAsync(memoria, "i", "S1", "brain_capturar_conhecimento", args));
        Assert.Equal(("CandidatoCriado", true, true, false), (nova.GetProperty("desfecho").GetString(), nova.GetProperty("candidatoCriado").GetBoolean(),
            nova.GetProperty("origemRegistrada").GetBoolean(), nova.GetProperty("possivelDuplicidade").GetBoolean()));
        Assert.Equal(OperacoesDaMemoriaDoProjeto.InstrucaoDoCandidato, nova.GetProperty("instrucao").GetString());

        captura.Equivalente = captura.Semear(servicos.Espaco.Id, servicos.Projeto.Id) with { Revisao = 2 };
        var repetida = JsonSerializer.SerializeToElement(await operacoes.ExecutarAsync(memoria, "i", "S1", "brain_capturar_conhecimento", args));
        Assert.Equal(("OrigemAcrescentada", false, true, true), (repetida.GetProperty("desfecho").GetString(), repetida.GetProperty("candidatoCriado").GetBoolean(),
            repetida.GetProperty("origemRegistrada").GetBoolean(), repetida.GetProperty("possivelDuplicidade").GetBoolean()));
        Assert.Equal("Pendente", repetida.GetProperty("estado").GetString());
        Assert.Contains("nenhum candidato novo foi criado", repetida.GetProperty("instrucao").GetString());
    }

    [Fact]
    public void EquivalenteEncerradoAcimaDaSensibilidadeDaMemoriaSoMostraOEstado()
    {
        var segredo = new CandidatoDeConhecimentoDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), TipoDeConhecimento.Nota, "reservado",
            Sensibilidade.Confidencial, NaturezaDoConteudo.ConclusaoDoAgente, ModoDeCaptura.Explicita, EstadoDoCandidato.Promovido, 2, Guid.NewGuid(), []);
        var resposta = JsonSerializer.SerializeToElement(OperacoesDaMemoriaDoProjeto.RespostaDaCaptura(segredo));
        Assert.DoesNotContain("reservado", resposta.GetRawText());
        Assert.Equal("Promovido", resposta.GetProperty("equivalente").GetProperty("estado").GetString());
    }

    // ---- busca pela operação da memória, no banco real (#421)

    [PostgreSqlFact]
    public async Task BuscaDaMemoriaEncontraOCompartilhadoSemOutroProjetoNemConfidencialNemSecretoENemMudaAPaginacao()
    {
        await using var c = await CenarioNoBanco.CriarAsync();
        var outro = await c.ProjetoAsync("Marketing");
        var compartilhados = new List<Guid>();
        for (var i = 1; i <= 3; i++) compartilhados.Add((await c.ConhecimentoAsync(c.IdProjeto, $"Prazo do varejo combinado {i}")).Id);
        // Mais relevantes que os compartilhados (termos repetidos) e fora da memória: se o índice os deixasse passar, ocupariam
        // a primeira página e mudariam o TemMais.
        var foraDoProjeto = new List<Guid>();
        for (var i = 1; i <= 3; i++) foraDoProjeto.Add((await c.ConhecimentoAsync(outro, $"Prazo prazo do varejo varejo outro {i}")).Id);
        var protegidos = new List<Guid>
        {
            (await c.ConhecimentoAsync(c.IdProjeto, "Prazo prazo do varejo varejo confidencial", Sensibilidade.Confidencial)).Id,
            (await c.ConhecimentoAsync(c.IdProjeto, "Prazo prazo do varejo varejo secreto", Sensibilidade.Secreto)).Id,
            (await c.ConhecimentoAsync(null, "Prazo prazo do varejo varejo do espaço")).Id
        };

        // Duas equipes, projetos operacionais diferentes, o mesmo projeto do Brain: a mesma memória.
        var vendas = await c.MemoriaAsync(c.IdProjeto, EscopoDeMemoria.Leitura, new("pesquisador", 1, "vendas", "sdr", "D3"));
        var parceiros = await c.MemoriaAsync(c.IdProjeto, EscopoDeMemoria.LeituraECaptura, new("redator", 2, "parceiros", "conteudo", "D9"));
        var marketing = await c.MemoriaAsync(outro, EscopoDeMemoria.Leitura, new("redator", 2, "marketing", "conteudo", "D10"));

        foreach (var memoria in new[] { vendas, parceiros })
        {
            var primeira = await c.BuscarAsync(memoria, "prazo varejo", limite: 2);
            Assert.True(primeira.TemMais);
            Assert.Equal(2, primeira.Resultados.Count);
            var segunda = await c.BuscarAsync(memoria, "prazo varejo", limite: 2, deslocamento: 2);
            Assert.False(segunda.TemMais);
            var vistos = primeira.Resultados.Concat(segunda.Resultados).Select(r => r.Item.Id).ToArray();
            Assert.Equal(compartilhados.Order(), vistos.Order());
            var tudo = await c.BuscarAsync(memoria, "prazo varejo", limite: 10);
            Assert.False(tudo.TemMais);
            Assert.Equal(compartilhados.Order(), tudo.Resultados.Select(r => r.Item.Id).Order());
            Assert.DoesNotContain(tudo.Resultados, r => r.Item.ConteudoProtegido);
            // Nem por alternativa com o termo exclusivo dos outros aparecem.
            Assert.Empty((await c.BuscarAsync(memoria, "confidencial or secreto or outro or espaço")).Resultados);
        }

        var deMarketing = await c.BuscarAsync(marketing, "prazo varejo", limite: 10);
        Assert.Equal(foraDoProjeto.Order(), deMarketing.Resultados.Select(r => r.Item.Id).Order());
        Assert.DoesNotContain(deMarketing.Resultados, r => compartilhados.Contains(r.Item.Id) || protegidos.Contains(r.Item.Id));
    }

    [PostgreSqlFact]
    public async Task CapturaNoBancoDeduplicaEInformaOEquivalenteEncerradoSemNovoPendente()
    {
        await using var c = await CenarioNoBanco.CriarAsync();
        var memoria = await c.MemoriaAsync(c.IdProjeto, EscopoDeMemoria.LeituraECaptura, new("pesquisador", 1, "vendas", "sdr", "D3"));
        var args = JsonSerializer.SerializeToElement(new { conteudo = "Clientes do varejo pedem prazo de 30 dias.", natureza = "ConclusaoDoAgente", justificativa = "visto na demanda" });

        var primeira = JsonSerializer.SerializeToElement(await c.Operacoes.ExecutarAsync(memoria, "i", "S1", "brain_capturar_conhecimento", args));
        Assert.Equal("CandidatoCriado", primeira.GetProperty("desfecho").GetString());
        var id = primeira.GetProperty("candidato").GetProperty("Id").GetGuid();
        var repetida = JsonSerializer.SerializeToElement(await c.Operacoes.ExecutarAsync(memoria, "i", "S2", "brain_capturar_conhecimento", args));
        Assert.Equal(("OrigemAcrescentada", id), (repetida.GetProperty("desfecho").GetString(), repetida.GetProperty("candidato").GetProperty("Id").GetGuid()));

        // O dono descarta (ato fora da sessão); a mesma captura não cria pendente nem registra origem, e diz o estado real.
        await c.DescartarAsync(id, repetida.GetProperty("candidato").GetProperty("Revisao").GetInt32());
        var encerrada = JsonSerializer.SerializeToElement(await c.Operacoes.ExecutarAsync(memoria, "i", "S3", "brain_capturar_conhecimento", args));
        Assert.Equal(("EquivalenteEncerrado", "Descartado", false), (encerrada.GetProperty("desfecho").GetString(),
            encerrada.GetProperty("estado").GetString(), encerrada.GetProperty("candidatoCriado").GetBoolean()));
        var pendentes = JsonSerializer.SerializeToElement(await c.Operacoes.ExecutarAsync(memoria, "i", "S3", "brain_listar_candidatos",
            JsonSerializer.SerializeToElement(new { })));
        Assert.Empty(pendentes.GetProperty("candidatos").EnumerateArray());
    }

    // ---- apoio

    private static MemoriaDaSessaoDto Memoria(EscopoDeMemoria concessao, Projeto? projeto = null) => new(Dono,
        new AcessoAoBrain(Dono.IdUsuario, projeto?.IdEspacoDeConhecimento ?? Guid.NewGuid(), projeto?.Id ?? Guid.NewGuid()),
        concessao, "Comercial", projeto?.Nome ?? "Prospecção", new("revisor", 1, "vendas", null, "D3"));

    private static AgenteDaSessao Agente(EscopoDeMemoria memoria, bool brain = true) => new("revisor", AgentesDominioTests.Versao(
        new ConfiguracaoDoAgente(AgentKind.Claude, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
            ferramentas: brain ? [FerramentaDoDante.Brain] : [], repositorios: ["*"], memoria: memoria)));

    private static SessionStartRequest Pedido(AgenteDaSessao agente) => new(42, AgentKind.Claude,
        JobExecutionContext.General(AppContext.BaseDirectory), Profile: AgentPermissionProfile.Plan, RegisteredAgent: agente);

    // O servidor que o provedor real entrega para a concessão, já sem o canal (só a descrição importa aos drivers).
    private static async Task<AgentToolServer> ServidorDoProvedorAsync(EscopoDeMemoria concessao)
    {
        using var vazio = new ServiceCollection().BuildServiceProvider();
        var escopos = vazio.GetRequiredService<IServiceScopeFactory>();
        var registro = new RegistroDeOperacoesBrain();
        var brain = new TelegramBrain(escopos, new ConfigurationBuilder().Build(), registro);
        using var ferramentas = new FerramentasDoBrainParaAgentes(brain, new OperacoesMcpDoBrain(escopos, registro, brain), registro,
            NullLogger<FerramentasDoBrainParaAgentes>.Instance, memoria: new OperacoesDaMemoriaDoProjeto(escopos));
        var servidor = Assert.Single(await ferramentas.ForSessionAsync("S1", Pedido(Agente(concessao) with { Memoria = Memoria(concessao) })));
        ferramentas.EndSession("S1");
        return servidor;
    }

    // Brain real (PostgreSQL): espaço e projeto do dono criados pelo Telegram, conhecimentos gravados direto no banco, a
    // memória resolvida pela Application e as operações pela nova operação do Worker.
    private sealed class CenarioNoBanco : IAsyncDisposable
    {
        private readonly Banco banco;
        private readonly ServiceProvider app;

        private CenarioNoBanco(Banco banco, ServiceProvider app, IdentidadeDoBrain dono, Guid idEspaco, Guid idProjeto)
        {
            (this.banco, this.app, Dono, IdEspaco, IdProjeto) = (banco, app, dono, idEspaco, idProjeto);
            Operacoes = new OperacoesDaMemoriaDoProjeto(app.GetRequiredService<IServiceScopeFactory>());
        }

        public IdentidadeDoBrain Dono { get; }
        public Guid IdEspaco { get; }
        public Guid IdProjeto { get; }
        public OperacoesDaMemoriaDoProjeto Operacoes { get; }

        public static async Task<CenarioNoBanco> CriarAsync()
        {
            var banco = await Banco.CriarAsync();
            try
            {
                var app = BrainMcpTests.CriarApp(banco.ConnectionString);
                var brain = app.GetRequiredService<TelegramBrain>();
                await BrainMcpTests.SelecionarAsync(brain);
                var mensagem = BrainMcpTests.Mensagem("memória #421");
                app.GetRequiredService<RegistroDeOperacoesBrain>().RegistrarSessao("S421", mensagem);
                var escopo = (await brain.ResolverEscopoMcpAsync(mensagem))!;
                return new(banco, app, escopo.Identidade, escopo.Acesso.IdEspacoDeConhecimento, escopo.Acesso.IdProjeto!.Value);
            }
            catch
            {
                await banco.DisposeAsync();
                throw;
            }
        }

        public async Task<Guid> ProjetoAsync(string nome)
        {
            var projeto = new Projeto(IdEspaco, nome);
            await using var db = banco.Contexto(); db.Add(projeto); await db.SaveChangesAsync();
            return projeto.Id;
        }

        public async Task<Conhecimento> ConhecimentoAsync(Guid? idProjeto, string texto, Sensibilidade classe = Sensibilidade.Trabalho)
        {
            var conhecimento = new Conhecimento(IdEspaco, idProjeto, TipoDeConhecimento.Fato, texto, null, StatusDoConhecimento.Inferido,
                null, classe, null, null, [], new(Dono.IdUsuario, "teste-421", "fonte:421", trechoDaFonte: texto), DateTimeOffset.UtcNow,
                NaturezaDoConteudo.DitoPeloUsuario);
            await using var db = banco.Contexto(); db.Add(conhecimento); await db.SaveChangesAsync();
            return conhecimento;
        }

        public async Task<MemoriaDaSessaoDto> MemoriaAsync(Guid idProjeto, EscopoDeMemoria concessao, OrigemDaMemoriaDto origem)
        {
            await using var escopo = app.CreateAsyncScope();
            var resolucao = await escopo.ServiceProvider.GetRequiredService<MemoriaDoProjetoAppService>()
                .ResolverAsync(Dono, new(concessao, IdEspaco, idProjeto, origem));
            return Assert.IsType<MemoriaDaSessaoDto>(resolucao.Memoria);
        }

        public async Task<Dante.Application.BuscaDoBrain.BuscaDoBrainDto> BuscarAsync(MemoriaDaSessaoDto memoria, string texto,
            int limite = 10, int deslocamento = 0) =>
            Assert.IsType<Dante.Application.BuscaDoBrain.BuscaDoBrainDto>(await Operacoes.ExecutarAsync(memoria, "i", "S421",
                "brain_buscar_conhecimento", JsonSerializer.SerializeToElement(new { texto, limite, deslocamento })));

        // Ato do dono, fora da sessão da memória.
        public async Task DescartarAsync(Guid idCandidato, int revisao)
        {
            await using var escopo = app.CreateAsyncScope();
            var acesso = new AcessoAoBrain(Dono.IdUsuario, IdEspaco, IdProjeto);
            escopo.ServiceProvider.GetRequiredService<AutorizacaoDoBrain>().Estabelecer(Dono, acesso);
            await escopo.ServiceProvider.GetRequiredService<ICapturaDeConhecimentoAppService>().DescartarAsync(IdEspaco, IdProjeto, idCandidato,
                revisao, new ProvenienciaDto { IdResponsavel = Dono.IdUsuario, Origem = "Telegram/dono", ReferenciaDaFonte = "conversa:421", TrechoDaFonte = "descartar" });
        }

        public async ValueTask DisposeAsync()
        {
            await app.DisposeAsync();
            await banco.DisposeAsync();
        }
    }

    // O Codex falso do ProcessProbe no lugar da CLI, como nos testes da delegação (#309).
    private sealed class ProbeLauncher : Dante.Infrastructure.Agentes.IInteractiveAgentProcessLauncher
    {
        private static readonly string ProbeAssembly = typeof(Dante.ProcessProbe.ProbeMarker).Assembly.Location;
        private static readonly string RuntimeConfig = Path.Combine(AppContext.BaseDirectory, "Dante.Tests.runtimeconfig.json");
        private readonly Dante.Infrastructure.Agentes.InteractiveAgentProcessLauncher inner = new(new DotnetResolver(),
            new Dante.Infrastructure.Agentes.OpcoesContencaoAgentes { Modo = Dante.Infrastructure.Agentes.ModoContencaoAgentes.Compatibilidade });

        public Task<Dante.Infrastructure.Agentes.InteractiveAgentProcess> StartAsync(Dante.Infrastructure.Agentes.AgentProcessRequest request,
            Func<string, string>? redactOutput = null, CancellationToken cancellationToken = default) =>
            inner.StartAsync(request with
            {
                Arguments = ["exec", "--runtimeconfig", RuntimeConfig, ProbeAssembly, "fake-codex", .. request.Arguments]
            }, redactOutput, cancellationToken);
    }

    private sealed class DotnetResolver : Dante.Infrastructure.Agentes.IAgentExecutableResolver
    {
        public string? Resolve(AgentKind agent) =>
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
            .FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("dotnet host must be on PATH to run process tests.");
    }

    private sealed record ServicosDoBrain(IServiceScopeFactory Escopos, EspacoDeConhecimento Espaco, Projeto Projeto);

    private static (ServicosDoBrain Servicos, CapturaEmMemoria Captura, BrainEmMemoria Brain) Servicos()
    {
        var brain = new BrainEmMemoria();
        var (espaco, projeto) = brain.Semear(Dono.IdUsuario, "Comercial", "Prospecção");
        var captura = new CapturaEmMemoria();
        var services = new ServiceCollection().AddApplication();
        brain.Registrar(services);
        services.AddSingleton<ICapturaDeConhecimentoAppService>(captura);
        return (new(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), espaco, projeto), captura, brain);
    }

    // Espaços e projetos do Brain em memória; o repositório de conhecimentos não é consultado por estas regras.
    internal sealed class BrainEmMemoria : IEspacoDeConhecimentoRepository, IProjetoRepository
    {
        private readonly Dictionary<Guid, EspacoDeConhecimento> espacos = [];
        private readonly Dictionary<Guid, Projeto> projetos = [];

        public (EspacoDeConhecimento, Projeto) Semear(Guid usuario, string espaco, string projeto, Guid? tenant = null)
        {
            var novo = new EspacoDeConhecimento(usuario, espaco, idTenant: tenant);
            espacos[novo.Id] = novo;
            return (novo, Projeto(novo, projeto));
        }

        public Projeto Projeto(EspacoDeConhecimento espaco, string nome)
        {
            var projeto = new Projeto(espaco.Id, nome);
            projetos[projeto.Id] = projeto;
            return projeto;
        }

        public void Registrar(IServiceCollection services)
        {
            services.AddSingleton<IEspacoDeConhecimentoRepository>(this);
            services.AddSingleton<IProjetoRepository>(this);
            services.AddSingleton(Inerte<IConhecimentoRepository>.Criar());
        }

        public async Task<ResolucaoDaMemoriaDto> ResolverAsync(IdentidadeDoBrain? dono, VinculoDaMemoriaDto vinculo)
        {
            var services = new ServiceCollection().AddApplication();
            Registrar(services);
            await using var provider = services.BuildServiceProvider();
            await using var escopo = provider.CreateAsyncScope();
            return await escopo.ServiceProvider.GetRequiredService<MemoriaDoProjetoAppService>().ResolverAsync(dono, vinculo);
        }

        Task<EspacoDeConhecimento?> Dante.Application.Comum.IRepository<EspacoDeConhecimento>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(espacos.GetValueOrDefault(id));
        Task<Projeto?> Dante.Application.Comum.IRepository<Projeto>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(projetos.GetValueOrDefault(id));
        public Task AdicionarAsync(EspacoDeConhecimento entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AdicionarAsync(Projeto entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(EspacoDeConhecimento entidade) => throw new NotSupportedException();
        public void Atualizar(Projeto entidade) => throw new NotSupportedException();
        public void Remover(EspacoDeConhecimento entidade) => throw new NotSupportedException();
        public void Remover(Projeto entidade) => throw new NotSupportedException();
        public Task<IReadOnlyList<EspacoDeConhecimento>> ListarDoUsuarioAsync(Guid idUsuario, string? trechoDoNome, bool incluirArquivados,
            int limite, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Projeto>> ListarDoEspacoAsync(Guid idEspacoDeConhecimento, string? trechoDoNome, bool incluirArquivados,
            int limite, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // Captura com o mesmo escopo do caso de uso real: candidato de outro espaço/projeto não existe para quem pergunta.
    private sealed class CapturaEmMemoria : ICapturaDeConhecimentoAppService
    {
        private readonly List<CandidatoDeConhecimentoDto> candidatos = [];
        public List<CapturaDeConhecimentoDto> Capturadas { get; } = [];
        public List<(Guid Id, Guid? Projeto)> Corrigidas { get; } = [];
        public List<string> AtosDoDono { get; } = [];
        public IReadOnlyList<CandidatoDeConhecimentoDto> Pendentes => candidatos.Where(c => c.Estado == EstadoDoCandidato.Pendente).ToArray();
        // O equivalente que o caso de uso real devolveria (pendente com esta origem acrescentada ou já encerrado); null cria.
        public CandidatoDeConhecimentoDto? Equivalente { get; set; }

        public CandidatoDeConhecimentoDto Semear(Guid espaco, Guid? projeto)
        {
            var candidato = Novo(espaco, projeto, "pendente");
            candidatos.Add(candidato);
            return candidato;
        }

        private static CandidatoDeConhecimentoDto Novo(Guid espaco, Guid? projeto, string conteudo) => new(Guid.NewGuid(), espaco, projeto,
            TipoDeConhecimento.Nota, conteudo, Sensibilidade.Pessoal, NaturezaDoConteudo.ConclusaoDoAgente, ModoDeCaptura.Explicita,
            EstadoDoCandidato.Pendente, 1, null, []);

        public Task<CandidatoDeConhecimentoDto> CapturarAsync(CapturaDeConhecimentoDto captura, CancellationToken cancellationToken = default)
        {
            Capturadas.Add(captura);
            if (Equivalente is { } equivalente) return Task.FromResult(equivalente);
            return Task.FromResult(Novo(captura.IdEspacoDeConhecimento, captura.IdProjeto, captura.Conteudo));
        }

        public Task<CandidatoDeConhecimentoDto> CorrigirAsync(Guid idEspaco, Guid? idProjeto, Guid idCandidato, int revisaoEsperada,
            CapturaDeConhecimentoDto correcao, CancellationToken cancellationToken = default)
        {
            Corrigidas.Add((idCandidato, idProjeto));
            return ObterCandidatoAsync(idEspaco, idProjeto, idCandidato, cancellationToken);
        }

        public Task<IReadOnlyList<CandidatoDeConhecimentoDto>> ListarPendentesAsync(Guid idEspaco, Guid? idProjeto, int limite = 50,
            CancellationToken cancellationToken = default, int deslocamento = 0, IReadOnlyList<string>? tags = null, string? texto = null) =>
            Task.FromResult<IReadOnlyList<CandidatoDeConhecimentoDto>>(candidatos
                .Where(c => c.IdEspacoDeConhecimento == idEspaco && c.IdProjeto == idProjeto).ToArray());

        public Task<CandidatoDeConhecimentoDto> ObterCandidatoAsync(Guid idEspaco, Guid? idProjeto, Guid id,
            CancellationToken cancellationToken = default) =>
            candidatos.SingleOrDefault(c => c.Id == id && c.IdEspacoDeConhecimento == idEspaco && c.IdProjeto == idProjeto) is { } candidato
                ? Task.FromResult(candidato) : throw new ArgumentException("Candidato não encontrado.");

        public Task<Guid> ConfirmarAsync(Guid idEspaco, Guid? idProjeto, Guid idCandidato, int revisaoEsperada, ProvenienciaDto responsavel,
            CancellationToken cancellationToken = default) => Ato<Guid>("confirmar");
        public Task RejeitarAsync(Guid idEspaco, Guid? idProjeto, Guid idCandidato, int revisaoEsperada, ProvenienciaDto responsavel,
            CancellationToken cancellationToken = default) => Ato<bool>("rejeitar");
        public Task DescartarAsync(Guid idEspaco, Guid? idProjeto, Guid idCandidato, int revisaoEsperada, ProvenienciaDto responsavel,
            CancellationToken cancellationToken = default) => Ato<bool>("descartar");
        public Task<VinculoEntreCandidatosDto> VincularAsync(Guid idEspaco, Guid? idProjeto, Guid idIncidente, int revisaoIncidente,
            Guid idSolucao, int revisaoSolucao, ProvenienciaDto responsavel, CancellationToken cancellationToken = default) =>
            Ato<VinculoEntreCandidatosDto>("vincular");
        public Task<IReadOnlyList<VinculoEntreCandidatosDto>> ListarVinculosAsync(Guid idEspaco, Guid? idProjeto, Guid idCandidato,
            CancellationToken cancellationToken = default) => Ato<IReadOnlyList<VinculoEntreCandidatosDto>>("vinculos");

        private Task<T> Ato<T>(string ato)
        {
            AtosDoDono.Add(ato);
            throw new NotSupportedException(ato);
        }
    }

    // Conta os escopos abertos: a recusa da concessão acontece antes de qualquer serviço.
    private sealed class EscoposContados : IServiceScopeFactory
    {
        public int Criados { get; private set; }
        public IServiceScope CreateScope()
        {
            Criados++;
            return new ServiceCollection().BuildServiceProvider().CreateScope();
        }
    }

    // Porta que não deve ser chamada por estas regras.
    public class Inerte<T> : DispatchProxy where T : class
    {
        public static T Criar() => Create<T, Inerte<T>>();
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException(targetMethod?.Name);
    }

    // O executor de demandas (#406) com Brain em memória e um registro de sessões que guarda a memória de cada abertura.
    private sealed class AmbienteDaDemanda : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly SessionRegistry sessoes;
        private readonly FakeSessionDriverFactory drivers = new();
        private readonly MemoriasAbertas memorias = new();
        private readonly string raiz = Path.Combine(Path.GetTempPath(), "dante-memoria-" + Guid.NewGuid().ToString("N"));

        private AmbienteDaDemanda(ServiceProvider provider)
        {
            this.provider = provider;
            sessoes = new SessionRegistry(drivers, NullLogger<SessionRegistry>.Instance, toolServers: memorias);
            Directory.CreateDirectory(Path.Combine(raiz, "dante"));
        }

        public BrainEmMemoria Brain { get; private init; } = new();
        public bool EntregarMemoria { get => memorias.Entregar; set => memorias.Entregar = value; }
        public FakeSessionDriver? UltimoDriver { get; private set; }
        public ExecutorDeDemandasTests.PedidosFixos Pedidos { get; private init; } = new();
        public VersaoDoAgenteDto Versao { get; private set; } = null!;
        public IdentidadeDoBrain Dono => provider.GetRequiredService<IdentidadeTelegramDoBrain>().Resolver(42);

        public static async Task<AmbienteDaDemanda> CriarAsync(EscopoDeMemoria memoria, bool semBrain = false)
        {
            var cadastro = new CadastroDeAgentesEmMemoria();
            var services = new ServiceCollection().AddApplication();
            services.AddSingleton<IAgenteRepository>(cadastro);
            services.AddSingleton<IVersaoDoAgenteRepository>(cadastro);
            services.AddSingleton<IUnitOfWorkDaOrquestracao>(cadastro);
            services.AddSingleton<IAgentModelCatalog>(new CatalogoDeModelosFixo());
            var configuracao = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Dante"] = semBrain ? null : "Host=nenhum",
                ["Telegram:AllowedUserIds"] = "42"
            }).Build();
            services.AddSingleton<IConfiguration>(configuracao);
            services.AddSingleton(new IdentidadeTelegramDoBrain(configuracao));
            var pedidos = new ExecutorDeDemandasTests.PedidosFixos();
            services.AddSingleton<IExecucaoDeDemandasAppService>(pedidos);
            var brain = new BrainEmMemoria();
            if (!semBrain) brain.Registrar(services);
            var ambiente = new AmbienteDaDemanda(services.BuildServiceProvider()) { Brain = brain, Pedidos = pedidos };
            var agentes = ambiente.provider.GetRequiredService<ICadastroDeAgentesAppService>();
            await agentes.CriarAsync(new NovoAgenteDto("pesquisador", new ConfiguracaoDoAgenteDto
            {
                Driver = AgentKind.Claude, Modelo = "opus", Capacidades = [CapacidadeDoAgente.Pesquisar], Repositorios = ["@dante"],
                Ferramentas = [FerramentaDoDante.Brain], Memoria = memoria
            }, 1));
            ambiente.Versao = (await agentes.ResolverAsync("pesquisador")).Versao!;
            return ambiente;
        }

        public PedidoDaDemandaDto Pedido() => new()
        {
            IdDemanda = ExecutorDeDemandasTests.Alvo.IdDemanda!.Value, CodigoDaDemanda = "D3", Titulo = "Concorrentes",
            Objetivo = "Liste três concorrentes.", CriteriosDeAceite = ["Três nomes."], Handle = "pesquisador", Versao = Versao,
            Contexto = LedgerDeExecucoesAppService.SerializarContexto(JobExecutionContext.Repository("@dante", Path.Combine(raiz, "dante"))),
            IdDoUsuarioNoCanal = 42, ChaveDoProjeto = "vendas"
        };

        private ExecutorDeTarefasDaFila Executor() => new(provider.GetRequiredService<IServiceScopeFactory>(), new JobRegistry(),
            new EspelhoDoLedger(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<EspelhoDoLedger>.Instance),
            new SinalDaFila(), NullLogger<ExecutorDeTarefasDaFila>.Instance, registroDeSessoes: () => sessoes);

        // Abre a sessão da tentativa, encerra o turno e devolve a memória com que ela foi aberta.
        public async Task<MemoriaDaSessaoDto?> ExecutarAsync()
        {
            var antes = drivers.Created.Count;
            var abertas = memorias.Abertas.Count;
            var (controle, _) = ExecutorDeDemandasTests.Controle();
            var execucao = Executor().ExecutarAsync(ExecutorDeDemandasTests.Alvo, controle, CancellationToken.None);
            FakeSessionDriver? driver = null;
            for (var i = 0; i < 400 && (driver = drivers.Created.Skip(antes).FirstOrDefault(d =>
                     d.Calls.Any(c => c.StartsWith("turn:", StringComparison.Ordinal)))) is null; i++)
                await Task.Delay(25);
            Assert.NotNull(driver);
            UltimoDriver = driver;
            driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "fim"));
            await execucao.WaitAsync(TimeSpan.FromSeconds(10));
            return Assert.Single(memorias.Abertas.Skip(abertas));
        }

        // A tentativa recusada não abre sessão nem driver; devolve o erro gravado com a etapa.
        public async Task<string?> RecusadaAsync(AlvoDoTrabalhoDto? alvo = null)
        {
            var antes = drivers.Created.Count;
            var (controle, gravacoes) = ExecutorDeDemandasTests.Controle();
            await Executor().ExecutarAsync(alvo ?? ExecutorDeDemandasTests.Alvo, controle, CancellationToken.None);
            Assert.Equal(antes, drivers.Created.Count);
            var gravado = Assert.Single(gravacoes);
            Assert.Equal(EstadoDaEtapa.Falhou, gravado.EstadoFinal);
            return gravado.Erro;
        }

        // A tentativa cuja sessão o registro recusa depois de criar o driver: nenhum driver chega a iniciar a CLI.
        public async Task<string?> NaoIniciadaAsync()
        {
            var antes = drivers.Created.Count;
            var (controle, gravacoes) = ExecutorDeDemandasTests.Controle();
            await Executor().ExecutarAsync(ExecutorDeDemandasTests.Alvo, controle, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(drivers.Created.Skip(antes), d => Assert.Null(d.StartOptions));
            Assert.DoesNotContain(drivers.Created.Skip(antes), d => d.Calls.Any(c => c.StartsWith("turn:", StringComparison.Ordinal)));
            var gravado = Assert.Single(gravacoes);
            Assert.Equal(EstadoDaEtapa.Falhou, gravado.EstadoFinal);
            return gravado.Erro;
        }

        public async ValueTask DisposeAsync()
        {
            await sessoes.DisposeAsync();
            await provider.DisposeAsync();
            Directory.Delete(raiz, true);
        }
    }

    // Registra a memória de cada abertura e entrega o dante_brain no modo da memória, como o provedor real, ou nada quando
    // Entregar é falso (o canal não abriu): nesse caso a sessão precisa ser recusada antes da CLI.
    private sealed class MemoriasAbertas : IAgentToolServers
    {
        public System.Collections.Concurrent.ConcurrentQueue<MemoriaDaSessaoDto?> Abertas { get; } = new();
        public bool Entregar { get; set; } = true;
        public Task<IReadOnlyList<AgentToolServer>> ForAsync(long ownerUserId, AgentKind agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentToolServer>>([]);
        public Task<IReadOnlyList<AgentToolServer>> ForSessionAsync(string sessionId, SessionStartRequest request,
            CancellationToken cancellationToken = default)
        {
            var memoria = request.RegisteredAgent?.Memoria;
            Abertas.Enqueue(memoria);
            return Task.FromResult<IReadOnlyList<AgentToolServer>>(memoria is null || !Entregar ? [] :
                [ServidorNoModoDaMemoria(memoria.Concessao)]);
        }
    }

    private static AgentToolServer ServidorNoModoDaMemoria(EscopoDeMemoria concessao) => new(ServidorMcpDoBrain.Nome, "dotnet",
        [ServidorMcpDoBrain.Argumento, "--pipe", "dante-brain-x", ServidorMcpDoBrain.ArgumentoDaMemoria, ServidorMcpDoBrain.ArgumentoDe(concessao)],
        new Dictionary<string, string>(), ServidorMcpDoBrain.FerramentasDaMemoria(concessao).Where(ServidorMcpDoBrain.FerramentasDeLeitura.Contains).ToArray());
}
