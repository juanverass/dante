using System.Text.Json;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #419 (AD-112): a autorização por projeto é a mesma AutorizacaoPrevia num formato novo. Conteúdo fechado por hash, e o pedido só é
// aprovado quando cabe inteiro nela: projeto, ação, equipe ou agente na versão, modelo do texto livre, prazo e usos. Sem banco.
public sealed class AutorizacaoPorProjetoDominioTests
{
    private const string Canal = "cli-local";
    private const long Dono = 990;
    private static readonly DateTimeOffset Quando = AutorizacaoPreviaDominioTests.Quando;
    private static readonly Guid Projeto = new("5a1d0000-0000-4000-8000-000000000419");
    private static readonly Guid VersaoDoAgente = new("5a1d0000-0000-4000-8000-0000000000a1");
    private static readonly string HashDoAgente = new('d', 64);
    // O modelo aprovado é o texto exato; o hash dele é o que o dono confirma.
    private const string TextoDoModelo = "Olá, Ana!\nSeu pedido saiu.";
    private static readonly string Modelo = AutorizacaoPrevia.HashDoModelo(TextoDoModelo);
    private static readonly GrupoAutorizado Equipe = new("vendas", new string('a', 64));
    private static readonly GrupoAutorizado Agente = new("redator", HashDoAgente);

    private static AutorizacaoPrevia Nova(IEnumerable<GrupoAutorizado>? equipes = null, IEnumerable<GrupoAutorizado>? agentes = null,
        IEnumerable<string>? acoes = null, IEnumerable<string>? modelos = null, int usos = 10, int porDia = 3, TimeSpan? validade = null,
        Guid? projeto = null) =>
        AutorizacaoPrevia.DoProjeto(projeto ?? Projeto, Canal, Dono, equipes ?? [Equipe], agentes ?? [Agente],
            acoes ?? [CatalogoDeAcoes.EnviarMensagem.Nome, CatalogoDeAcoes.ExecutarConector.Nome], modelos ?? [Modelo], usos, porDia,
            Quando, Quando + (validade ?? TimeSpan.FromDays(7)));

    private static AutorizacaoPrevia Confirmada(AutorizacaoPrevia? autorizacao = null)
    {
        autorizacao ??= Nova();
        autorizacao.Confirmar(Canal, Dono, autorizacao.Hash, Quando);
        return autorizacao;
    }

    private static readonly Dictionary<string, string> Mensagem = new()
    {
        ["canal"] = "whatsapp", ["chave_de_idempotencia"] = "pedido-7", ["conteudo"] = TextoDoModelo,
        ["destinatario"] = "+55 11 90000-0000", ["modelo"] = "aviso_de_entrega", ["modelo_hash"] = Modelo
    };

    // JSON sem texto: só número, booleano e nulo.
    private const string Numerico = "[1,2.5,true,null,{}]";

    private static Dictionary<string, string> Conector(string argumentos) => new()
    {
        ["argumentos"] = argumentos, ["catalogo_hash"] = new('b', 64), ["conector"] = "agenda", ["ferramenta"] = "criar_evento"
    };

    private static Dictionary<string, string> Planilha(string valores) => new()
    {
        ["alias"] = "vendas", ["intervalo"] = "A1:B2", ["valores"] = valores, ["valores_anteriores_hash"] = new('c', 64)
    };

    // Pedido de um agente numa execução do dono; o solicitante dono é o caso que a autorização não cobre.
    private static AprovacaoDeAcao Pedido(DefinicaoDeAcao? acao = null, Dictionary<string, string>? parametros = null, bool doDono = false,
        string? hashDoAgente = null)
    {
        var raiz = new Execucao(1, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, Quando);
        var solicitante = doDono ? SolicitanteDaAcao.Dono(Canal, Dono) : SolicitanteDaAcao.Agente(VersaoDoAgente, hashDoAgente ?? HashDoAgente);
        var payload = PayloadDaAcao.Montar(acao ?? CatalogoDeAcoes.EnviarMensagem, raiz.Id, null, null, [], solicitante,
            JsonSerializer.Serialize(parametros ?? Mensagem));
        return AprovacaoDeAcao.Solicitar(payload, raiz, raiz, null, Quando);
    }

    private static FatosDoPedido Fatos(Guid? projeto = null, GrupoAutorizado? agente = null, GrupoAutorizado? equipe = null,
        bool naEquipe = false) =>
        new(projeto ?? Projeto, agente, equipe, naEquipe);

    [Fact]
    public void ConteudoEhDeterministicoFechadoEFicaNoFormatoQuatro()
    {
        var a = Nova();
        Assert.True(a.PorProjeto);
        Assert.Null(a.Alias);
        Assert.Null(a.HashDaPolitica);
        Assert.Null(a.Paralelismo);
        Assert.False(a.EhPermanente);
        Assert.Equal("{\"acoes\":[\"conector.executar\",\"mensagem.enviar\"],\"agentes\":[\"" + Agente + "\"],\"canal\":\"cli-local\"," +
            "\"criadaEm\":\"2026-12-17T12:00:00.000000Z\",\"dono\":990,\"formato\":\"4\",\"grupos\":[\"" + Equipe + "\"]," +
            "\"maximoDeUsos\":10,\"maximoDeUsosPorDia\":3,\"modelos\":[\"" + Modelo + "\"],\"projeto\":\"" + Projeto.ToString("D") + "\"," +
            "\"validaAte\":\"2026-12-24T12:00:00.000000Z\"}", a.Conteudo);
        Assert.Equal(a.Hash, Nova(acoes: [CatalogoDeAcoes.ExecutarConector.Nome, CatalogoDeAcoes.EnviarMensagem.Nome,
            CatalogoDeAcoes.EnviarMensagem.Nome]).Hash);
        Assert.Equal(6, new[] { a, Nova(usos: 11), Nova(porDia: 2), Nova(projeto: Guid.NewGuid()), Nova(agentes: []),
            Nova(equipes: []) }.Select(x => x.Hash).Distinct().Count());
    }

    [Fact]
    public void SoAcoesSemRepositorioComLimitesEPrazoDeAteTrintaDias()
    {
        Assert.Equal(["conector.executar", "mensagem.enviar", "planilha.escrever"], AutorizacaoPrevia.AcoesAutorizaveisPorProjeto);
        foreach (var invalida in new Action[]
                 {
                     () => Nova(equipes: [], agentes: []), () => Nova(acoes: []), () => Nova(acoes: [CatalogoDeAcoes.ReivindicarIssue.Nome]),
                     () => Nova(acoes: [CatalogoDeAcoes.ComentarRevisao.Nome]), () => Nova(acoes: [AutorizacaoPrevia.DecidirArtefato]),
                     () => Nova(acoes: ["github.merge"]),
                     // Texto longo sem modelo aprovado, e modelo que não é hash.
                     () => Nova(modelos: []), () => Nova(modelos: ["x"]),
                     () => Nova(usos: 0), () => Nova(usos: AutorizacaoPrevia.TetoDeUsos + 1), () => Nova(porDia: 0),
                     () => Nova(usos: 2, porDia: 3), () => Nova(validade: TimeSpan.FromDays(31)), () => Nova(validade: TimeSpan.Zero),
                     () => Nova(projeto: Guid.Empty), () => Nova(agentes: [Agente, new GrupoAutorizado("redator", new string('f', 64))])
                 })
            Assert.ThrowsAny<ArgumentException>(invalida);
        Assert.Empty(Nova(acoes: [CatalogoDeAcoes.ExecutarConector.Nome], modelos: []).Modelos);
        // JSON leva texto livre: admite modelos para os textos de dentro dele.
        Assert.Equal([Modelo], Nova(acoes: [CatalogoDeAcoes.ExecutarConector.Nome]).Modelos);
    }

    [Fact]
    public void AprovaSoOQueCabeInteiroNoConteudoConfirmado()
    {
        var a = Confirmada();
        // Pelo agente, na versão do pedido, ou pela equipe da execução, na versão congelada nela.
        Assert.Null(a.FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 0, 0, Quando));
        Assert.Null(a.FaltaParaAprovar(Pedido(), Fatos(agente: new GrupoAutorizado("outro", HashDoAgente), equipe: Equipe, naEquipe: true), 0, 0,
            Quando));
        Assert.Null(a.FaltaParaAprovar(Pedido(CatalogoDeAcoes.ExecutarConector, Conector(Numerico)), Fatos(agente: Agente), 0, 0, Quando));
        var foraDoConteudo = new (AprovacaoDeAcao Pedido, FatosDoPedido Fatos)[]
        {
            // Ação não concedida.
            (Pedido(CatalogoDeAcoes.EscreverPlanilha, new()
            {
                ["alias"] = "vendas", ["intervalo"] = "A1:B2", ["valores"] = "[[1]]", ["valores_anteriores_hash"] = new('c', 64)
            }), Fatos(agente: Agente)),
            // Outro projeto, ou execução sem demanda.
            (Pedido(), Fatos(projeto: Guid.NewGuid(), agente: Agente)), (Pedido(), new FatosDoPedido(null, Agente, null)),
            // Agente de outra versão, ou que só confere no nome.
            (Pedido(hashDoAgente: new string('f', 64)), Fatos(agente: new GrupoAutorizado("redator", new string('f', 64)))),
            (Pedido(), Fatos(agente: new GrupoAutorizado("outro", HashDoAgente))),
            // Equipe em outra versão.
            (Pedido(), Fatos(agente: new GrupoAutorizado("outro", HashDoAgente), equipe: new GrupoAutorizado("vendas", new string('9', 64)))),
            // O próprio dono pediu: decide ele, não a autorização.
            (Pedido(doDono: true), Fatos(equipe: Equipe)),
            // Agente fora da versão da equipe congelada na execução: a equipe não o cobre, nem sem a leitura do agente.
            (Pedido(), Fatos(agente: new GrupoAutorizado("outro", HashDoAgente), equipe: Equipe)),
            (Pedido(), Fatos(equipe: Equipe, naEquipe: true)),
            // Da equipe, mas noutra versão do agente que a do pedido.
            (Pedido(), Fatos(agente: new GrupoAutorizado("outro", new string('f', 64)), equipe: Equipe, naEquipe: true)),
            // Texto livre em JSON sem modelo aprovado: string isolada, aninhada em objeto ou lista, ou chave.
            (Pedido(CatalogoDeAcoes.ExecutarConector, Conector("\"Reunião\"")), Fatos(agente: Agente)),
            (Pedido(CatalogoDeAcoes.ExecutarConector, Conector("{\"assunto\":\"Reunião\"}")), Fatos(agente: Agente)),
            (Pedido(CatalogoDeAcoes.ExecutarConector, Conector("{\"evento\":{\"dias\":[1,{\"nota\":\"Reunião\"}]}}")), Fatos(agente: Agente)),
            (Pedido(CatalogoDeAcoes.ExecutarConector, Conector("[1,[\"Reunião\"]]")), Fatos(agente: Agente)),
            (Pedido(CatalogoDeAcoes.ExecutarConector, Conector("{\"Reunião amanhã\":1}")), Fatos(agente: Agente)),
            // Texto livre de um modelo que não foi aprovado, mesmo com o hash certo do próprio texto.
            (Pedido(parametros: new(Mensagem) { ["modelo_hash"] = new string('0', 64) }), Fatos(agente: Agente)),
            (Pedido(parametros: new(Mensagem) { ["conteudo"] = "Pague agora.", ["modelo_hash"] = AutorizacaoPrevia.HashDoModelo("Pague agora.") }),
                Fatos(agente: Agente)),
            // Texto trocado mantendo o hash de um modelo aprovado: o hash declarado não prova a origem do texto.
            (Pedido(parametros: new(Mensagem) { ["conteudo"] = "Olá, Ana!\nClique neste link." }), Fatos(agente: Agente)),
            (Pedido(parametros: new(Mensagem) { ["conteudo"] = TextoDoModelo + "!" }), Fatos(agente: Agente, equipe: Equipe, naEquipe: true))
        };
        Assert.All(foraDoConteudo, caso => Assert.NotNull(a.FaltaParaAprovar(caso.Pedido, caso.Fatos, 0, 0, Quando)));
        Assert.NotNull(a.FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 10, 0, Quando));
        Assert.NotNull(a.FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 5, 3, Quando));
        Assert.NotNull(a.FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 0, 0, a.ValidaAte!.Value));
        Assert.NotNull(Nova().FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 0, 0, Quando));
        a.Pausar(Canal, Dono, null);
        Assert.NotNull(a.FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 0, 0, Quando));
    }

    // O trigger da migration confere o mesmo, com estas listas fixas: texto longo só em conteudo de mensagem.enviar, e JSON em argumentos de
    // conector.executar e valores de planilha.escrever. Outro parâmetro de texto livre no catálogo exige levar a regra ao banco antes.
    [Fact]
    public void TextoLivreAutorizavelEhOConteudoDaMensagemEOsJsonConhecidos()
    {
        var definicoes = AutorizacaoPrevia.AcoesAutorizaveisPorProjeto.Select(n => CatalogoDeAcoes.Obter(n)!).ToArray();
        Assert.Equal([(CatalogoDeAcoes.EnviarMensagem.Nome, "conteudo")],
            definicoes.SelectMany(acao => AutorizacaoPrevia.ParametrosDeTextoLivre(acao).Select(p => (acao.Nome, p))));
        Assert.Equal([(CatalogoDeAcoes.ExecutarConector.Nome, "argumentos"), (CatalogoDeAcoes.EscreverPlanilha.Nome, "valores")],
            definicoes.SelectMany(acao => AutorizacaoPrevia.ParametrosJson(acao).Select(p => (acao.Nome, p))));
        Assert.All(definicoes, d => Assert.True(AutorizacaoPrevia.TextoLivre(d)));
        Assert.Equal("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9", AutorizacaoPrevia.HashDoModelo("hello world"));
    }

    // Texto livre em JSON (#419, AD-112): cada texto, valor ou chave, isolado ou aninhado, precisa ser byte a byte um modelo aprovado. Sem
    // modelo, só JSON sem texto é aprovado; o resto fica com o dono.
    [Fact]
    public void TextoEmJsonSoComModeloAprovadoParaCadaTexto()
    {
        var semModelos = Confirmada(Nova(acoes: [CatalogoDeAcoes.ExecutarConector.Nome, CatalogoDeAcoes.EscreverPlanilha.Nome], modelos: []));
        var comModelos = Confirmada(Nova(acoes: [CatalogoDeAcoes.ExecutarConector.Nome, CatalogoDeAcoes.EscreverPlanilha.Nome],
            modelos: new[] { "assunto", "Reunião", "evento", "Total" }.Select(AutorizacaoPrevia.HashDoModelo)));
        string? Falta(AutorizacaoPrevia a, DefinicaoDeAcao acao, Dictionary<string, string> parametros) =>
            a.FaltaParaAprovar(Pedido(acao, parametros), Fatos(agente: Agente), 0, 0, Quando);

        foreach (var a in new[] { semModelos, comModelos })
        {
            Assert.Null(Falta(a, CatalogoDeAcoes.ExecutarConector, Conector(Numerico)));
            Assert.Null(Falta(a, CatalogoDeAcoes.EscreverPlanilha, Planilha("[[1,2],[3,4.5]]")));
        }
        var comTexto = new (DefinicaoDeAcao Acao, Dictionary<string, string> Parametros)[]
        {
            (CatalogoDeAcoes.ExecutarConector, Conector("\"Reunião\"")),
            (CatalogoDeAcoes.ExecutarConector, Conector("{\"assunto\":\"Reunião\"}")),
            (CatalogoDeAcoes.ExecutarConector, Conector("{\"evento\":{\"assunto\":[\"Reunião\"]}}")),
            (CatalogoDeAcoes.EscreverPlanilha, Planilha("[[\"Total\",1]]")),
            (CatalogoDeAcoes.EscreverPlanilha, Planilha("[[1,{\"assunto\":\"Reunião\"}]]"))
        };
        foreach (var (acao, parametros) in comTexto)
        {
            Assert.NotNull(Falta(semModelos, acao, parametros));
            Assert.Null(Falta(comModelos, acao, parametros));
        }
        // Um texto fora dos modelos, mesmo aninhado entre aprovados, ou uma chave não aprovada, deixa o pedido com o dono.
        foreach (var (acao, parametros) in new (DefinicaoDeAcao, Dictionary<string, string>)[]
                 {
                     (CatalogoDeAcoes.ExecutarConector, Conector("\"Reunião!\"")),
                     (CatalogoDeAcoes.ExecutarConector, Conector("{\"assunto\":\"Reunião\",\"link\":1}")),
                     (CatalogoDeAcoes.ExecutarConector, Conector("{\"evento\":{\"assunto\":[\"Reunião\",\"Pague agora\"]}}")),
                     (CatalogoDeAcoes.EscreverPlanilha, Planilha("[[\"Total\",\"=HYPERLINK()\"]]"))
                 })
            Assert.NotNull(Falta(comModelos, acao, parametros));
    }

    // Criação ≤ confirmação ≤ uso < vencimento: confirmar ou usar antes da criação estenderia a cobertura além dos 30 dias. Ex.: criada em
    // 01/02, vencendo em 03/03, não pode ser confirmada nem aprovar pedidos em 01/01.
    [Fact]
    public void NaoValeAntesDaCriacaoNemDaConfirmacao()
    {
        var criadaEm = Quando + TimeSpan.FromDays(31);
        var confirmadaEm = criadaEm + TimeSpan.FromHours(2);
        var antes = new[] { Quando, criadaEm - TimeSpan.FromTicks(10), criadaEm, confirmadaEm - TimeSpan.FromTicks(10) };
        AutorizacaoPrevia Futura() => AutorizacaoPrevia.DoProjeto(Projeto, Canal, Dono, [Equipe], [Agente],
            [CatalogoDeAcoes.EnviarMensagem.Nome], [Modelo], 10, 3, criadaEm, criadaEm + AutorizacaoPrevia.ValidadeMaxima);

        var a = Futura();
        Assert.Throws<InvalidOperationException>(() => a.Confirmar(Canal, Dono, a.Hash, Quando));
        Assert.Throws<InvalidOperationException>(() => a.Confirmar(Canal, Dono, a.Hash, criadaEm - TimeSpan.FromTicks(10)));
        Assert.Equal(EstadoDaAutorizacaoPrevia.Proposta, a.Estado);
        a.Confirmar(Canal, Dono, a.Hash, confirmadaEm);
        foreach (var quando in antes)
        {
            Assert.False(a.Vigente(quando));
            Assert.False(a.Cobre(CatalogoDeAcoes.EnviarMensagem.Nome, null, quando));
            Assert.NotNull(a.FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 0, 0, quando));
            var pedido = Pedido();
            Assert.Throws<InvalidOperationException>(() => pedido.AprovarPorAutorizacaoDoProjeto(a, Fatos(agente: Agente), 0, 0, quando));
            Assert.Equal(EstadoDaAprovacaoDeAcao.Pendente, pedido.Estado);
        }
        Assert.Null(a.FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 0, 0, confirmadaEm));
        Assert.NotNull(a.FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 0, 0, a.ValidaAte!.Value));
        // Retomar também não antecipa a vigência.
        a.Pausar(Canal, Dono, null);
        Assert.Throws<InvalidOperationException>(() => a.Retomar(Canal, Dono, Quando));
        Assert.Throws<InvalidOperationException>(() => a.Retomar(Canal, Dono, criadaEm));
        a.Retomar(Canal, Dono, confirmadaEm);
        Assert.True(a.Vigente(confirmadaEm));
    }

    [Fact]
    public void AprovacaoGravaAAutorizacaoEForaDelaOPedidoContinuaPendente()
    {
        var a = Confirmada();
        var fora = Pedido(doDono: true);
        Assert.Throws<InvalidOperationException>(() => fora.AprovarPorAutorizacaoDoProjeto(a, Fatos(equipe: Equipe), 0, 0, Quando));
        Assert.Equal((EstadoDaAprovacaoDeAcao.Pendente, (Guid?)null), (fora.Estado, fora.IdAutorizacaoPrevia));

        var pedido = Pedido();
        pedido.AprovarPorAutorizacaoDoProjeto(a, Fatos(agente: Agente), 0, 0, Quando);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Aprovada, (Guid?)a.Id, Canal, (long?)Dono),
            (pedido.Estado, pedido.IdAutorizacaoPrevia, pedido.CanalDoDecisor, pedido.IdDoDecisor));
        // O que ela aprovou deixa de valer na execução quando sai de vigor.
        Assert.True(a.Cobre(pedido.Acao, pedido.Alvo, Quando));
        a.Revogar(Canal, Dono, "fim", Quando);
        Assert.False(a.Cobre(pedido.Acao, pedido.Alvo, Quando));
    }

    [Fact]
    public void NaoSeMisturaComOFormatoDaEsteira()
    {
        var a = Confirmada();
        // Nem conduz Issue, nem aprova pedido da esteira, nem cobre ação com repositório.
        var raiz = new Execucao(1, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, Quando);
        Assert.Throws<InvalidOperationException>(() => new IssueDaEsteira(a, raiz, 7, Quando));
        Assert.False(a.Cobre(CatalogoDeAcoes.ReivindicarIssue.Nome, "@app", Quando));
        var esteira = AutorizacaoPreviaDominioTests.Nova(canal: Canal, dono: Dono);
        esteira.Confirmar(Canal, Dono, esteira.Hash, Quando);
        Assert.False(esteira.Cobre(CatalogoDeAcoes.EnviarMensagem.Nome, null, Quando));
        Assert.NotNull(esteira.FaltaParaAprovar(Pedido(), Fatos(agente: Agente), 0, 0, Quando));
        var vinculo = new IssueDaEsteira(esteira, raiz, 7, Quando);
        Assert.Throws<InvalidOperationException>(() => Pedido(doDono: true).AprovarPorAutorizacaoPrevia(a, vinculo, Quando));
    }
}
