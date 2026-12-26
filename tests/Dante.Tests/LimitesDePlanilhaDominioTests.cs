using System.Text.Json;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #430 (AD-130): a autorização por projeto limita a escrita em planilha pela planilha, pelo intervalo e pela quantidade de células. Os
// limites vivem só no conteúdo canônico, presos ao hash; sem eles, o conteúdo e o hash das autorizações não mudam. Sem banco.
public sealed class LimitesDePlanilhaDominioTests
{
    private const string Canal = "cli-local";
    private const long Dono = 990;
    private static readonly DateTimeOffset Quando = AutorizacaoPreviaDominioTests.Quando;
    private static readonly Guid Projeto = new("5a1d0000-0000-4000-8000-000000000430");
    private static readonly Guid VersaoDoAgente = new("5a1d0000-0000-4000-8000-0000000000b1");
    private static readonly string HashDoAgente = new('d', 64);
    private static readonly GrupoAutorizado Agente = new("contatos", HashDoAgente);
    private const string IdDeClientes = "id-clientes-a";
    private static readonly LimiteDePlanilha Contatos = new("clientes", IdDeClientes, "'Contatos'!B2:C50", 4);

    private static AutorizacaoPrevia Nova(IEnumerable<LimiteDePlanilha>? planilhas = null, IEnumerable<string>? acoes = null)
    {
        var autorizacao = AutorizacaoPrevia.DoProjeto(Projeto, Canal, Dono, [], [Agente], acoes ?? [CatalogoDeAcoes.EscreverPlanilha.Nome], null,
            10, 5, Quando, Quando.AddDays(7), planilhas);
        autorizacao.Confirmar(Canal, Dono, autorizacao.Hash, Quando);
        return autorizacao;
    }

    private static AprovacaoDeAcao Pedido(string alias, string intervalo, string valores)
    {
        var raiz = new Execucao(1, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, Quando);
        var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.EscreverPlanilha, raiz.Id, null, null, [],
            SolicitanteDaAcao.Agente(VersaoDoAgente, HashDoAgente), JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["alias"] = alias, ["intervalo"] = intervalo, ["valores"] = valores, ["valores_anteriores_hash"] = new('c', 64)
            }));
        return AprovacaoDeAcao.Solicitar(payload, raiz, raiz, null, Quando);
    }

    private static string? Falta(AutorizacaoPrevia autorizacao, AprovacaoDeAcao pedido) =>
        autorizacao.FaltaParaAprovar(pedido, new FatosDoPedido(Projeto, Agente, null), 0, 0, Quando.AddHours(1));

    [Fact]
    public void LimitesEntramNoConteudoCanonicoEMudamOHash()
    {
        var sem = Nova();
        var com = Nova([Contatos]);
        Assert.DoesNotContain("planilhas", sem.Conteudo);
        Assert.Empty(sem.Planilhas);
        // O apóstrofo da aba sai escapado pelo escritor JSON, como em todo o conteúdo canônico; a leitura o desfaz.
        Assert.Contains("\"modelos\":[],\"planilhas\":[{\"alias\":\"clientes\",\"idDaPlanilha\":\"id-clientes-a\",\"intervalo\":\"\\u0027Contatos\\u0027!B2:C50\",\"maximoDeCelulas\":4}]," +
            "\"projeto\":", com.Conteudo);
        Assert.NotEqual(sem.Hash, com.Hash);
        Assert.NotEqual(com.Hash, Nova([new LimiteDePlanilha("clientes", IdDeClientes, "'Contatos'!B2:C50", 5)]).Hash);
        Assert.NotEqual(com.Hash, Nova([new LimiteDePlanilha("clientes", IdDeClientes, "'Contatos'!B2:C51", 4)]).Hash);
        // A ordem dada não muda o conteúdo.
        var outro = new LimiteDePlanilha("agenda", "id-agenda", "'Hoje'!A1", 1);
        Assert.Equal(Nova([Contatos, outro]).Hash, Nova([outro, Contatos]).Hash);
    }

    // A autorização gravada só tem o conteúdo: os limites são lidos dele, como o banco a devolve.
    [Fact]
    public void LimitesSaoLidosDoConteudoGravado()
    {
        var gravada = Nova([Contatos]);
        var lida = (AutorizacaoPrevia)Activator.CreateInstance(typeof(AutorizacaoPrevia), nonPublic: true)!;
        typeof(AutorizacaoPrevia).GetProperty(nameof(AutorizacaoPrevia.Conteudo))!.SetValue(lida, gravada.Conteudo);
        Assert.Equal([Contatos], lida.Planilhas);
        typeof(AutorizacaoPrevia).GetProperty(nameof(AutorizacaoPrevia.Conteudo))!.SetValue(lida = (AutorizacaoPrevia)Activator.CreateInstance(
            typeof(AutorizacaoPrevia), nonPublic: true)!, Nova().Conteudo);
        Assert.Empty(lida.Planilhas);
    }

    [Fact]
    public void LimitesExigemAEscritaEmPlanilhaEFormaFechada()
    {
        Assert.Throws<ArgumentException>(() => Nova([Contatos], [CatalogoDeAcoes.ExecutarConector.Nome]));
        Assert.Throws<ArgumentException>(() => Nova([Contatos, new LimiteDePlanilha("clientes", IdDeClientes, "'Contatos'!B2:C50", 9)]));
        Assert.Throws<ArgumentException>(() => Nova(Enumerable.Range(1, LimiteDePlanilha.MaximoPorAutorizacao + 1)
            .Select(i => new LimiteDePlanilha("clientes", IdDeClientes, $"'Contatos'!A{i}", 1))));
        foreach (var intervalo in new[] { "Contatos!B2:C50", "'Contatos'!b2", "'Contatos'!C50:B2", "'Contatos'", "B2:C50", "'Contatos'!A0",
                     "'Contatos'!B02" })
            Assert.Throws<ArgumentException>(() => new LimiteDePlanilha("clientes", IdDeClientes, intervalo, 1));
        foreach (var alias in new[] { "Clientes", "@clientes", "1clientes", "" })
            Assert.Throws<ArgumentException>(() => new LimiteDePlanilha(alias, IdDeClientes, "'Contatos'!A1", 1));
        Assert.Throws<ArgumentException>(() => new LimiteDePlanilha("clientes", IdDeClientes, "'Contatos'!A1", 0));
        Assert.Throws<ArgumentException>(() => new LimiteDePlanilha("clientes", IdDeClientes, "'Contatos'!A1", LimiteDePlanilha.TetoDeCelulas + 1));
        Assert.Equal("'Aba d''ela'!AA10", new LimiteDePlanilha("clientes", IdDeClientes, "'Aba d''ela'!AA10", 1).Intervalo);
    }

    // Autorização prévia limita planilha, intervalo e quantidade: fora de qualquer limite, o pedido fica com o dono.
    [Fact]
    public void EscritaSoEAprovadaDentroDeUmLimite()
    {
        var autorizacao = Nova([Contatos]);
        Assert.Null(Falta(autorizacao, Pedido("clientes", "'Contatos'!B2:C3", "[[1,2],[3,null]]")));
        Assert.Null(Falta(autorizacao, Pedido("clientes", "'Contatos'!C50", "[[true]]")));
        foreach (var (alias, intervalo, valores) in new[]
                 {
                     ("outra", "'Contatos'!B2", "[[1]]"),             // outra planilha
                     ("clientes", "'Outra aba'!B2", "[[1]]"),         // outra aba
                     ("clientes", "'Contatos'!A2", "[[1]]"),          // fora do retângulo
                     ("clientes", "'Contatos'!C50:D50", "[[1,2]]"),   // atravessa a borda
                     ("clientes", "'Contatos'!B2:C4", "[[1,2],[3,4],[5,6]]"), // mais células que o máximo
                     ("clientes", "Contatos!B2", "[[1]]"),            // fora da forma canônica
                     ("clientes", "'Contatos'!B2:C3", "[[1,2],[3]]"),  // valores que não formam o retângulo
                     ("clientes", "'Contatos'!B2:C3", "[[1,2,3],[4]]"), // o mesmo total de células, sem formar o retângulo
                     ("clientes", "'Contatos'!B2:C3", "[[1,2,3,4]]"),   // uma linha só
                     ("clientes", "'Contatos'!B2:C3", "[[1],[2],[3],[4]]"), // linhas demais
                     ("clientes", "'Contatos'!B2:C3", "[[1,2],[3,4],[]]"), // uma linha a mais, vazia
                     ("clientes", "'Contatos'!B2", "[1]")              // valores sem linhas
                 })
            Assert.Equal("a planilha, o intervalo ou a quantidade de células não está nos limites da autorização",
                Falta(autorizacao, Pedido(alias, intervalo, valores)));
        // Sem limites, a autorização segue como antes (#419): a escrita do projeto é aprovada sem restrição de planilha. Mas ela não cobre
        // explicitamente nenhuma escrita: a execução automática não a deixa decidir nem executa o que ela aprovou (PlanilhasDaExecucaoTests).
        Assert.Null(Falta(Nova(), Pedido("outra", "'Outra aba'!Z1", "[[1]]")));
        Assert.False(Nova().CobreEscritaEmPlanilha(Pedido("outra", "'Outra aba'!Z1", "[[1]]").Payload, IdDeClientes));
        Assert.True(autorizacao.CobreEscritaEmPlanilha(Pedido("clientes", "'Contatos'!B2:C3", "[[1,2],[3,null]]").Payload, IdDeClientes));
        Assert.False(autorizacao.CobreEscritaEmPlanilha(Pedido("clientes", "'Contatos'!B2:C3", "[[1,2,3],[4]]").Payload, IdDeClientes));
        Assert.False(autorizacao.CobreEscritaEmPlanilha(Pedido("outra", "'Contatos'!B2", "[[1]]").Payload, IdDeClientes));
        // A aprovação pelo projeto aplica a mesma regra.
        var fora = Pedido("outra", "'Contatos'!B2", "[[1]]");
        Assert.Throws<InvalidOperationException>(() => fora.AprovarPorAutorizacaoDoProjeto(autorizacao, new FatosDoPedido(Projeto, Agente, null),
            0, 0, Quando.AddHours(1)));
        Assert.Equal(EstadoDaAprovacaoDeAcao.Pendente, fora.Estado);
    }

    // O limite é da planilha pelo ID estável que o alias tinha na proposta: o mesmo alias com outro ID (cadastro removido e o alias
    // reutilizado) não está coberto, e o ID entra no conteúdo e no hash.
    [Fact]
    public void LimiteFicaPresoAoIdDaPlanilha()
    {
        var autorizacao = Nova([Contatos]);
        var pedido = Pedido("clientes", "'Contatos'!B2:C3", "[[1,2],[3,4]]").Payload;
        Assert.True(autorizacao.CobreEscritaEmPlanilha(pedido, IdDeClientes));
        Assert.False(autorizacao.CobreEscritaEmPlanilha(pedido, "id-clientes-b"));
        Assert.Throws<ArgumentException>(() => autorizacao.CobreEscritaEmPlanilha(pedido, ""));
        Assert.True(Contatos.Cobre("clientes", IdDeClientes, "'Contatos'!B2"));
        Assert.False(Contatos.Cobre("clientes", "id-clientes-b", "'Contatos'!B2"));
        Assert.False(Contatos.Cobre("clientes", null, "'Contatos'!B2"));
        Assert.NotEqual(autorizacao.Hash, Nova([new LimiteDePlanilha("clientes", "id-clientes-b", "'Contatos'!B2:C50", 4)]).Hash);
        // Um alias nos limites é sempre a mesma planilha.
        Assert.Throws<ArgumentException>(() => Nova([Contatos, new LimiteDePlanilha("clientes", "id-clientes-b", "'Outra'!A1", 1)]));
        foreach (var id in new[] { "", " ", " id", "id\n", new string('x', 513) })
            Assert.Throws<ArgumentException>(() => new LimiteDePlanilha("clientes", id, "'Contatos'!A1", 1));
    }

    [Fact]
    public void EscritaEmPlanilhaTemConsumidorEAsOutrasDaPlataformaNao()
    {
        Assert.DoesNotContain(CatalogoDeAcoes.EscreverPlanilha, CatalogoDeAcoes.SemConsumidor);
        Assert.Equal([CatalogoDeAcoes.EnviarMensagem, CatalogoDeAcoes.ExecutarConector], CatalogoDeAcoes.SemConsumidor);
        Assert.Contains(CatalogoDeAcoes.EscreverPlanilha, CatalogoDeAcoes.DaPlataforma);
        Assert.Contains(CatalogoDeAcoes.EscreverPlanilha.Nome, AutorizacaoPrevia.AcoesAutorizaveisPorProjeto);
        // Os limites não ganharam coluna: só leitura, derivados do conteúdo.
        Assert.Null(typeof(AutorizacaoPrevia).GetProperty(nameof(AutorizacaoPrevia.Planilhas))!.SetMethod);
    }
}
