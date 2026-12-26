using System.Text.Json;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;
using EstadoDaExecucao = Dante.Domain.Execucoes.EstadoDaExecucao;

namespace Dante.Tests;

// #240 (AD-165): a pessoa que revisa decide que a PR não está pronta ("Request changes") e ela volta à fila de correção, na mesma branch
// e na mesma PR, como outra vez da Issue. O CI nunca dispara nada nem é esperado. Sem banco: o ledger e os provedores são dublês.
public sealed class DevolucaoPelaRevisaoTests
{
    private const string Canal = "telegram";
    private const long Dono = 1;
    private const string Alias = "@app";
    private const string Branch = "dante/claude-dante/e1";
    private const long Pessoa = 501;
    private const long Outra = 777;
    private static readonly string Base = new('b', 40);
    private static readonly string H1 = new('c', 40);
    private static readonly string H2 = new('d', 40);
    private static readonly string Alheio = new('f', 40);
    private static readonly string HashDoGrupo = new('9', 64);
    private static readonly string Hash = new('a', 64);
    private static readonly DateTimeOffset Inicio = DateTimeOffset.UtcNow.AddHours(-5);

    // ---- o sinal ----

    [Fact]
    public void RequestChangesDeQuemPodeAutorizarNoHeadAtualDevolve()
    {
        var sinal = SinalDeDevolucao.Ler(Lista(Revisao(1, EstadoDaRevisaoDePullRequest.PedeAlteracoes)), [Pessoa], H1, Inicio);
        Assert.NotNull(sinal);
        Assert.Equal((1L, Pessoa, H1), (sinal.IdDaRevisao, sinal.Revisor.Id, sinal.Head));
    }

    public static TheoryData<RevisaoDePullRequestDto> RevisoesQueNaoDevolvem => new()
    {
        // Outra pessoa, mesmo com conta humana.
        Revisao(1, EstadoDaRevisaoDePullRequest.PedeAlteracoes, autor: new UsuarioDeCodigoDto(Outra, "outra", true)),
        // App ou bot (conta que não é de pessoa), mesmo com o ID de quem pode autorizar.
        Revisao(1, EstadoDaRevisaoDePullRequest.PedeAlteracoes, autor: new UsuarioDeCodigoDto(Pessoa, "dante-app[bot]", false)),
        // Uma App agindo em nome de quem pode autorizar.
        Revisao(1, EstadoDaRevisaoDePullRequest.PedeAlteracoes) with { ViaApp = true },
        // Conta apagada.
        Revisao(1, EstadoDaRevisaoDePullRequest.PedeAlteracoes) with { Autor = null },
        // Comentário e revisão descartada não decidem.
        Revisao(1, EstadoDaRevisaoDePullRequest.Comentario),
        Revisao(1, EstadoDaRevisaoDePullRequest.Descartada),
        // Pedido sobre um commit que já não é o head da PR.
        Revisao(1, EstadoDaRevisaoDePullRequest.PedeAlteracoes, commit: Alheio),
        // Pedido anterior ao início da vez atual: já atendido (replay).
        Revisao(1, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddMinutes(-1))
    };

    [Theory]
    [MemberData(nameof(RevisoesQueNaoDevolvem))]
    public void RevisaoDeOutraPessoaAppBotOuForaDaVezNaoDevolve(RevisaoDePullRequestDto revisao) =>
        Assert.Null(SinalDeDevolucao.Ler(Lista(revisao), [Pessoa], H1, Inicio));

    [Fact]
    public void AUltimaDecisaoDeQuemPodeAutorizarVale()
    {
        var pedido = Revisao(1, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddMinutes(10));
        var aprovacao = Revisao(2, EstadoDaRevisaoDePullRequest.Aprovada, enviada: Inicio.AddMinutes(20));
        // Aprovada depois do pedido: nada a corrigir. O pedido de outra pessoa depois não desfaz a aprovação.
        Assert.Null(SinalDeDevolucao.Ler(Lista(pedido, aprovacao,
            Revisao(3, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddMinutes(30), autor: new UsuarioDeCodigoDto(Outra, "outra", true))),
            [Pessoa], H1, Inicio));
        // Pedido depois da aprovação: devolve; a aprovação de um bot não desfaz.
        Assert.Equal(4, SinalDeDevolucao.Ler(Lista(aprovacao, Revisao(4, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddMinutes(40)),
            Revisao(5, EstadoDaRevisaoDePullRequest.Aprovada, enviada: Inicio.AddMinutes(50), autor: new UsuarioDeCodigoDto(Pessoa, "bot", false))),
            [Pessoa], H1, Inicio)!.IdDaRevisao);
        // Lista incompleta não decide.
        Assert.Null(SinalDeDevolucao.Ler(Lista(pedido) with { Completa = false }, [Pessoa], H1, Inicio));
    }

    // A revisão já atendida por uma correção não devolve de novo, qualquer que seja o horário que o GitHub deu a ela: o relógio do GitHub
    // e o local não se comparam. Uma decisão nova (outro id) devolve; uma aprovação depois da atendida também não devolve nada.
    [Fact]
    public void ARevisaoJaAtendidaNaoDevolveDeNovoPeloId()
    {
        var atendida = Revisao(1, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddHours(3));
        Assert.Null(SinalDeDevolucao.Ler(Lista(atendida), [Pessoa], H1, DateTimeOffset.MinValue, new HashSet<long> { 1 }));
        Assert.Equal(1, SinalDeDevolucao.Ler(Lista(atendida), [Pessoa], H1, DateTimeOffset.MinValue, new HashSet<long>())!.IdDaRevisao);
        var nova = Revisao(2, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddHours(4));
        Assert.Equal(2, SinalDeDevolucao.Ler(Lista(atendida, nova), [Pessoa], H1, DateTimeOffset.MinValue, new HashSet<long> { 1 })!.IdDaRevisao);
        Assert.Null(SinalDeDevolucao.Ler(Lista(atendida, nova), [Pessoa], H1, DateTimeOffset.MinValue, new HashSet<long> { 1, 2 }));
        Assert.Null(SinalDeDevolucao.Ler(Lista(atendida, Revisao(3, EstadoDaRevisaoDePullRequest.Aprovada, enviada: Inicio.AddHours(5))),
            [Pessoa], H1, DateTimeOffset.MinValue, new HashSet<long> { 1 }));
    }

    // ---- a fila ----

    [Fact]
    public async Task RequestChangesDeQuemPodeAutorizarDevolveAPrAFilaComAPrioridadeDaIssue()
    {
        var c = new Cenario();
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, texto: "Falta o teste da fila vazia."));
        var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);

        Assert.Equal(7, escolha.Issue);
        Assert.Equal(new DevolucaoDaPrDto(12, 31), escolha.Devolucao);
        Assert.Equal((2, 1, H1), (escolha.Tentativa, escolha.Prioridade, escolha.HeadDevolvido));
        Assert.Equal("eng", escolha.Grupo!.Nome);
        Assert.Contains("devolvida pela revisão", escolha.Motivo);
        Assert.Contains("Corrija a PR #12 da Issue #7", escolha.Objetivo);
        Assert.Contains("<<<REVISAO\nFalta o teste da fila vazia.\nREVISAO>>>", escolha.Objetivo);
        Assert.Contains("Resolva a Issue #7", escolha.Objetivo);
        // Só leitura: nada foi pedido no provedor nem mudou no ledger; a vez entregue continua como estava, e nada ocupa vaga.
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo.StartsWith("Solicitar", StringComparison.Ordinal));
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, c.Original.Estado);
        Assert.Single(c.Vinculos);
    }

    [Theory]
    [MemberData(nameof(RevisoesQueNaoDevolvem))]
    public async Task RevisaoDeOutraPessoaAppOuBotNaoDevolveNada(RevisaoDePullRequestDto revisao)
    {
        var c = new Cenario();
        c.Revisoes.Add(revisao with { Id = 31 });
        var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Null(escolha.Issue);
        Assert.Null(escolha.Devolucao);
    }

    // A autorização com prazo assume a Issue uma vez só: a devolução não é lida nela.
    [Fact]
    public async Task SoAOperacaoPermanenteDevolve()
    {
        var c = new Cenario { Temporaria = true };
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes));
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync));
    }

    // A PR que a leitura do CI já viu mesclada ou fechada não é lida de novo a cada escolha; a lida agora fechada fica marcada.
    [Fact]
    public async Task PrJaEncerradaNaoEhRelidaACadaEscolha()
    {
        var sinais = new SinaisDoCiDasPrs();
        var c = new Cenario { EstadoDaPr = EstadoDoPullRequestDeCodigo.Mesclado, Sinais = sinais };
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
        Assert.True(sinais.Encerrada(Alias, 12));
        var lidas = c.Mutacoes.Chamadas.Count(m => m.Metodo == nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync));
        await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Equal(1, lidas);
        Assert.Equal(lidas, c.Mutacoes.Chamadas.Count(m => m.Metodo == nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync)));
    }

    // Replay da mesma revisão: a vez que a atende já existe (em curso ou entregue), e nenhuma segunda correção nasce dela. Uma revisão
    // nova sobre o head que a correção publicou devolve de novo.
    [Fact]
    public async Task ReplayDaMesmaRevisaoNaoGeraSegundaCorrecao()
    {
        var c = new Cenario();
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddHours(1)));
        Assert.NotNull((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);

        var correcao = c.Correcao(Inicio.AddHours(2));
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
        correcao.Entregar(Inicio.AddHours(3));
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
        c.Publicar(H2);
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);

        c.Revisoes.Add(Revisao(32, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddHours(4), commit: H2));
        var nova = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Equal((new DevolucaoDaPrDto(12, 32), 3, H2), (nova.Devolucao, nova.Tentativa, nova.HeadDevolvido));
    }

    // Replay com o relógio do GitHub adiantado: a revisão tem horário posterior ao nascimento da vez que a atendeu. A correção termina sem
    // publicar (encerrada) e a mesma revisão continua sendo a decisão vigente na PR; o id gravado no ledger da vez impede a segunda
    // correção. Uma revisão nova (outro id, mais recente no relógio do GitHub) devolve de novo, e o replay dela também não gera outra.
    [Fact]
    public async Task ReplayDaRevisaoComHorarioDepoisDaVezNaoGeraSegundaCorrecao()
    {
        var c = new Cenario { ComLedgerDeEventos = true };
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddHours(3)));
        Assert.Equal(new DevolucaoDaPrDto(12, 31), (await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);

        var correcao = c.Correcao(Inicio.AddHours(2), revisao: 31);
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
        correcao.EncerrarSemEntrega("build ou testes reprovados", Inicio.AddHours(2).AddMinutes(30));
        c.ExecucaoDa(correcao).Cancelar("Cancelada pelo dono: correção interrompida", Inicio);
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);

        c.Revisoes.Add(Revisao(32, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddHours(3).AddMinutes(10)));
        Assert.Equal(new DevolucaoDaPrDto(12, 32), (await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
        var segunda = c.Correcao(Inicio.AddHours(2).AddMinutes(50), revisao: 32);
        segunda.EncerrarSemEntrega("build ou testes reprovados", Inicio.AddHours(2).AddMinutes(55));
        c.ExecucaoDa(segunda).Cancelar("Cancelada pelo dono: correção interrompida", Inicio);
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
    }

    // Esperando vaga, a devolvida não ocupa nada: a capacidade é das que estão em andamento, e nada é lido para ela.
    [Fact]
    public async Task ADevolvidaEsperandoVagaNaoOcupaNemSeguraAFila()
    {
        var c = new Cenario { Paralelismo = 1 };
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes));
        c.Ocupar(9);
        var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Null(escolha.Issue);
        Assert.Contains("capacidade", escolha.Motivo);
        Assert.Empty(c.Mutacoes.Chamadas);
    }

    // A devolvida disputa a vaga pela prioridade, como qualquer trabalho: a Issue nova mais urgente passa à frente.
    [Fact]
    public async Task ADevolvidaNaoImpedeUmaIssueElegivelMaisUrgente()
    {
        var c = new Cenario { LabelsDaDevolvida = ["status:review", "p2"] };
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes));
        c.NovaCandidata(20, "p0");
        var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Equal((20, (DevolucaoDaPrDto?)null), (escolha.Issue, escolha.Devolucao));
        Assert.Contains("Resolva a Issue #20", escolha.Objetivo);
    }

    // A devolvida que não pode entrar em correção (texto com credencial) dá a vez à seguinte, com o motivo.
    [Fact]
    public async Task ADevolvidaRecusadaDaAVezAProximaIssue()
    {
        var c = new Cenario();
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, texto: "token: ghp_" + new string('A', 36)));
        c.NovaCandidata(20, "p2");
        var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Equal(20, escolha.Issue);
        Assert.Null(escolha.Devolucao);

        var sem = new Cenario();
        sem.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, texto: "token: ghp_" + new string('A', 36)));
        Assert.Contains("#7: o texto da revisão parece ter uma credencial", (await sem.Servico.EscolherAsync(sem.Operacao.Id)).Motivo);
    }

    // PR mesclada, fechada ou com commit de uma pessoa, ou Issue fechada: não corrige, e o motivo aparece. As respostas são as do provedor
    // de verdade: a PR encerrada vem com a Issue e as revisões, e o pedido é sempre sobre o commit que o D.A.N.T.E. publicou (H1); a pessoa
    // que empurra outro commit o faz depois do pedido.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, false, EstadoDoItemDeCodigo.Aberto, "a PR já foi mesclada")]
    [InlineData(EstadoDoPullRequestDeCodigo.Fechado, false, EstadoDoItemDeCodigo.Aberto, "a PR foi fechada sem merge")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, true, EstadoDoItemDeCodigo.Aberto, "a PR tem commit que não é do D.A.N.T.E. (ffffffffffff)")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, false, EstadoDoItemDeCodigo.Concluido, "a Issue não está aberta")]
    public async Task PrMescladaFechadaOuComCommitDePessoaNaoEhCorrigida(EstadoDoPullRequestDeCodigo estado, bool alheio,
        EstadoDoItemDeCodigo issue, string motivo)
    {
        var sinais = new SinaisDoCiDasPrs();
        var c = new Cenario { EstadoDaPr = estado, EstadoDaIssue = issue, Sinais = sinais };
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, commit: H1));
        if (alheio) c.HeadDaPr = Alheio;
        var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Null(escolha.Devolucao);
        Assert.Contains($"#7: a revisão de dono pediu alterações na PR #12, mas {motivo}; nada é corrigido", escolha.Motivo);
        // A PR encerrada não é lida de novo, mas o motivo continua visível.
        var lidas = c.Mutacoes.Chamadas.Count(m => m.Metodo == nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync));
        Assert.Contains(motivo, (await c.Servico.EscolherAsync(c.Operacao.Id)).Motivo);
        if (estado != EstadoDoPullRequestDeCodigo.Aberto)
            Assert.Equal(lidas, c.Mutacoes.Chamadas.Count(m => m.Metodo == nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync)));
    }

    // O resumo da escolha tem limite de avisos, e PRs mescladas com pedido pendente repetem o delas a cada escolha. O motivo de um impedimento
    // novo (aqui, o commit de uma pessoa na PR #12, listada depois das outras) nunca fica oculto para sempre: o resumo diz que há mais, e o
    // rodízio o traz na escolha seguinte; nas outras, cada um dos quatro volta a aparecer.
    [Fact]
    public async Task QuatroPedidosImpedidosTemOMotivoVisivelEmEscolhasSucessivas()
    {
        var sinais = new SinaisDoCiDasPrs();
        var c = new Cenario { Sinais = sinais, HeadDaPr = Alheio };
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, commit: H1));
        var mescladas = new[] { 8, 9, 10 }.Select(issue =>
        {
            c.OutraEntregue(issue, 100 + issue);
            var aviso = $"#{issue}: a revisão de dono pediu alterações na PR #{100 + issue}, mas a PR já foi mesclada; nada é corrigido";
            sinais.EncerrarDevolucao(Alias, 100 + issue, aviso);
            return aviso;
        }).ToArray();
        var humano = "#7: a revisão de dono pediu alterações na PR #12, mas a PR tem commit que não é do D.A.N.T.E. (ffffffffffff); nada é corrigido";
        var todos = mescladas.Append(humano).ToArray();

        var motivos = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);
            Assert.Null(escolha.Devolucao);
            motivos.Add(escolha.Motivo!);
        }
        // Cada escolha mostra no máximo três, e diz quantos ficaram de fora.
        Assert.All(motivos, m => Assert.InRange(todos.Count(m.Contains), 3, 3));
        Assert.All(motivos, m => Assert.Contains("mais 1 aviso aparece nas próximas escolhas", m));
        // O impedimento novo aparece já na segunda escolha, e em quatro escolhas cada aviso apareceu ao menos duas vezes.
        Assert.Contains(humano, motivos[0] + motivos[1]);
        Assert.All(todos, aviso => Assert.True(motivos.Count(m => m.Contains(aviso)) >= 2, aviso));
    }

    [Fact]
    public void ORodizioDosAvisosMostraPrimeiroOsNuncaMostradosEEsqueceOsQueSumiram()
    {
        var sinais = new SinaisDoCiDasPrs();
        Assert.Equal(["a", "b", "c"], sinais.AvisosDaEscolha(Alias, ["a", "b", "c", "d"], 3));
        Assert.Equal(["d", "a", "b"], sinais.AvisosDaEscolha(Alias, ["a", "b", "c", "d"], 3));
        // Um aviso novo passa à frente dos já mostrados; o que sumiu sai do registro e, se voltar, é novo outra vez.
        Assert.Equal(["e", "c", "d"], sinais.AvisosDaEscolha(Alias, ["a", "b", "c", "d", "e"], 3));
        Assert.Equal(["b"], sinais.AvisosDaEscolha(Alias, ["b"], 3));
        Assert.Equal(["a", "c", "b"], sinais.AvisosDaEscolha(Alias, ["a", "b", "c"], 3));
        // Outro projeto tem o seu próprio rodízio.
        Assert.Equal(["a"], sinais.AvisosDaEscolha("@outro", ["a", "b"], 1));
    }

    // O pedido no commit que o D.A.N.T.E. publicou (H1) e uma pessoa que avança a PR para outro commit antes da seleção: o pedido não é
    // descartado em silêncio. O motivo é o commit alheio; e, com o head ainda do D.A.N.T.E., o pedido sobre um commit que já mudou também
    // aparece.
    [Fact]
    public async Task PedidoSobreUmCommitQueJaMudouApareceComOMotivo()
    {
        var c = new Cenario();
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, commit: H1));
        c.HeadDaPr = H2;
        Assert.Contains("mas a PR tem commit que não é do D.A.N.T.E. (dddddddddddd)", (await c.Servico.EscolherAsync(c.Operacao.Id)).Motivo);

        var outra = new Cenario();
        outra.Publicar(H2);
        outra.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, commit: H1, enviada: Inicio.AddHours(1)));
        var escolha = await outra.Servico.EscolherAsync(outra.Operacao.Id);
        Assert.Null(escolha.Devolucao);
        Assert.Contains("o pedido foi feito no commit cccccccccccc, que já não é o head da PR (dddddddddddd)", escolha.Motivo);
    }

    // A fila de correção é a da esteira: só a Issue em status:review entra nela. Recolocada em status:ready por uma pessoa, ela volta pela
    // fila de Issues novas, uma vez só, e a devolução mostra por que não corrige; em status:review, ela é só a devolvida.
    [Fact]
    public async Task AIssueRecolocadaEmReadyNaoConcorreComoNovaEDevolvida()
    {
        var c = new Cenario { LabelsDaDevolvida = [PoliticaDaEsteira.LabelPronta, "p1"] };
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes));
        c.NovaCandidata(7, "p1", Inicio.AddHours(1));
        var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Equal((7, (DevolucaoDaPrDto?)null), (escolha.Issue, escolha.Devolucao));
        Assert.Contains("Resolva a Issue #7", escolha.Objetivo);
        Assert.Contains("#7: a revisão de dono pediu alterações na PR #12, mas a Issue não está em status:review", escolha.Motivo);
        Assert.Empty(c.PedidosDeCorrecao);

        var emRevisao = new Cenario();
        emRevisao.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes));
        emRevisao.NovaCandidata(7, "p0", Inicio.AddHours(1));
        var devolvida = await emRevisao.Servico.EscolherAsync(emRevisao.Operacao.Id);
        Assert.Equal((7, new DevolucaoDaPrDto(12, 31)), (devolvida.Issue, devolvida.Devolucao));
        Assert.StartsWith("Corrija a PR #12 da Issue #7", devolvida.Objetivo);
    }

    // A escolha da devolvida passa pelo plano da correção do grupo (o da escrita, com Claude implementando e Codex revisando, até o
    // gate): o grupo que não serve não corrige, e o motivo aparece.
    [Fact]
    public async Task ADevolvidaSoEntraComOPlanoDaCorrecaoDoGrupo()
    {
        var c = new Cenario();
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes));
        Assert.NotNull((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
        Assert.Equal(new PedidoDoPlanoDaEsteiraDto(Alias, "eng", 7), Assert.Single(c.PedidosDeCorrecao));

        var bloqueada = new Cenario();
        bloqueada.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes));
        bloqueada.PlanoDaCorrecao = new PlanoDaEsteiraDto
        {
            Pedido = new(Alias), ObtidoEm = Inicio, Situacao = SituacaoDoPlanoDaEsteira.Bloqueado, HashDoGrupo = HashDoGrupo,
            Selecao = new SelecaoDeCandidatasDto { Alias = Alias, Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = Inicio },
            HashDaIdentidade = new string('1', 64),
            Gates = [new(GateDaEsteira.RevisorIndependente, SituacaoDoGateDaEsteira.Bloqueado,
                "A correção devolvida pela revisão é revisada pelo Codex; o revisor seria rev (claude-rev, Claude).")]
        };
        var escolha = await bloqueada.Servico.EscolherAsync(bloqueada.Operacao.Id);
        Assert.Null(escolha.Devolucao);
        Assert.Contains("#7 (eng): A correção devolvida pela revisão é revisada pelo Codex", escolha.Motivo);
    }

    // ---- a correção ----

    // A correção completa, na mesma PR e na mesma branch: a retomada tira a Issue de status:review (o claim) e só então a escrita é
    // liberada, com a PR relida; o resultado só segue com a revisão (o gate) e a validação local aprovadas no mesmo hash. Aprovado, o
    // commit vai sobre o head publicado, a branch avança e o encaminhamento devolve a Issue a status:review, sem nova publicação, PR ou
    // disparo do CI. Publicada, a vez é entregue, a vaga fica livre e nada lê o CI.
    [Fact]
    public async Task ACorrecaoUsaAMesmaPrEBranchEVoltaARevisaoSemConsultarOCi()
    {
        var c = new Cenario { ComDisparo = true };
        var correcao = c.Correcao(Inicio.AddHours(2), aguardandoClaim: true);
        var exec = c.ExecucaoDa(correcao);

        var retomada = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal($"{CatalogoDeAcoes.ReivindicarIssue.Nome} pedida", retomada.Motivo);
        Assert.Single(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarReivindicacaoAsync));
        c.Retomar(correcao);
        Assert.Equal(TipoDePassoDaEsteira.LiberarRoteiro, (await c.Servico.AvancarAsync(correcao.Id)).Passo);
        Assert.Equal([exec.Codigo], c.Liberadas);

        c.AbrirGate(correcao, 1, SituacaoDaValidacao.Aprovada);
        var aprovado = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(TipoDePassoDaEsteira.AprovarArtefato, aprovado.Passo);
        var (codigo, decisao) = Assert.Single(c.Decisoes);
        Assert.Equal((exec.Codigo, TipoDeDecisaoHumana.Aprovar, Hash, true), (codigo, decisao.Tipo, decisao.HashConfirmado, decisao.PorAutorizacaoPrevia));

        var commit = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal((TipoDePassoDaEsteira.Agir, $"{CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome} pedida"), (commit.Passo, commit.Motivo));
        Assert.Single(c.Entregas.Chamadas);

        c.LedgerDe(exec).Add(Executada(exec, CatalogoDeAcoes.EntregarArtefatoDoRoteiro,
            new() { ["base"] = H1, ["branch"] = Branch }, $"Commit {H2} na branch {Branch} sobre {H1[..12]}, sem push."));
        var avanco = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal($"{CatalogoDeAcoes.AtualizarBranch.Nome} pedida", avanco.Motivo);
        var pedido = Assert.Single(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarAtualizacaoAsync));
        Assert.Equal(new object?[] { exec.Id, Alias, 7, 12, Branch }, pedido.Argumentos[1..6]);

        c.LedgerDe(exec).Add(Executada(exec, CatalogoDeAcoes.AtualizarBranch,
            new() { ["branch"] = Branch, ["head"] = H1, ["commit"] = H2, ["issue"] = "7", ["pull_request"] = "12" }));
        c.HeadDaPr = H2;
        var retorno = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", retorno.Motivo);
        Assert.Equal(new object?[] { exec.Id, Alias, 7, 12 },
            Assert.Single(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarEncaminhamentoParaRevisaoAsync))
                .Argumentos[1..5]);

        c.Encaminhar(correcao);
        var leiturasAntes = c.Mutacoes.Chamadas.Count;
        var entregue = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal((TipoDePassoDaEsteira.Entregar, DecisaoDaEsteira.CorrecaoPublicada), (entregue.Passo, entregue.Motivo));
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, correcao.Estado);
        Assert.Equal(12, correcao.PullRequest);
        // A entrega não leu nada no provedor: nem a PR, nem o CI. Nenhuma chamada em todo o ciclo foi ao CI.
        Assert.Equal(leiturasAntes, c.Mutacoes.Chamadas.Count);
        Assert.All(c.Mutacoes.Chamadas.Select(m => m.Metodo), m => Assert.DoesNotContain("Ci", m, StringComparison.Ordinal));
        // Nada de branch nova, PR nova ou disparo do CI: a retomada, o commit, o avanço da branch da PR e o encaminhamento, uma vez cada.
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo is nameof(IMutacoesDeCodigoAppService.SolicitarPublicacaoAsync)
            or nameof(IMutacoesDeCodigoAppService.SolicitarPullRequestAsync) or nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync));
        Assert.Empty(c.Cancelamentos);
        // A vaga está livre, e a Issue voltou à revisão: nenhuma vez em curso, e a mesma revisão não devolve de novo.
        Assert.DoesNotContain(c.Vinculos, v => v.Estado is EstadoDaIssueDaEsteira.EmAndamento or EstadoDaIssueDaEsteira.AguardandoPessoa);
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
    }

    // Entre a escolha e a escrita, a PR mudou (mesclada, fechada ou com commit de uma pessoa): a escrita não é liberada, nenhum agente
    // começa, a tentativa termina e a Issue volta a status:review quando a PR ainda permite (o encaminhamento confere a PR de novo).
    [Theory]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, false, "a PR #12 já foi mesclada")]
    [InlineData(EstadoDoPullRequestDeCodigo.Fechado, false, "a PR #12 foi fechada sem merge")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, true, "a PR #12 tem commit que não é do D.A.N.T.E. (ffffffffffff)")]
    public async Task APrQueMudouDepoisDaEscolhaNaoLiberaAEscrita(EstadoDoPullRequestDeCodigo estado, bool alheio, string motivo)
    {
        var c = new Cenario
        {
            EstadoDaPr = estado,
            RecusaDoEncaminhamento = new InvalidOperationException("A PR #12 não está aberta neste repositório; nada foi pedido.")
        };
        if (alheio) c.HeadDaPr = Alheio;
        var correcao = c.Correcao(Inicio.AddHours(2), aguardandoClaim: true);
        c.Retomar(correcao);

        var interrompida = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Empty(c.Liberadas);
        Assert.Equal(EstadoDaExecucao.Cancelada, c.ExecucaoDa(correcao).Estado);
        Assert.Contains(motivo, Assert.Single(c.Cancelamentos).Motivo);
        // O aviso da interrupção não afirma o que ainda não aconteceu: a PR mesclada ou fechada não está mais em revisão.
        Assert.EndsWith("; a execução foi cancelada", interrompida.Motivo);
        Assert.DoesNotContain("sua revisão", interrompida.Motivo);

        var fim = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, fim.Passo);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, correcao.Estado);
        Assert.True(correcao.Motivo!.Contains(motivo, StringComparison.Ordinal), correcao.Motivo);
        Assert.Contains("a Issue não voltou a status:review", correcao.Motivo);
        Assert.DoesNotContain("segue na sua revisão", correcao.Motivo);
        Assert.Empty(c.Liberadas);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo is nameof(IMutacoesDeCodigoAppService.SolicitarAtualizacaoAsync));
        Assert.Empty(c.Entregas.Chamadas);
    }

    // A mesma conferência na worktree, imediatamente antes da escrita: a PR relida que mudou depois da escolha (ou que não pôde ser lida)
    // não prepara nada, e o motivo é o verdadeiro.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, "dddddddddddd", "a PR #12 já foi mesclada")]
    [InlineData(EstadoDoPullRequestDeCodigo.Fechado, "dddddddddddd", "a PR #12 foi fechada sem merge")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, "ffffffffffff", "a PR #12 tem commit que não é do D.A.N.T.E. (ffffffffffff)")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, null, "a PR #12 não pôde ser lida agora")]
    public async Task AWorktreeDaCorrecaoNaoNasceSeAPrMudouDepoisDaEscolha(EstadoDoPullRequestDeCodigo estado, string? head, string motivo)
    {
        var c = new Cenario();
        var correcao = c.Correcao(Inicio.AddHours(2));
        var lida = head is null ? null : new PullRequestDaEntregaDto(estado, head == "ffffffffffff" ? Alheio : H1, false);
        var continuacao = await ContinuacaoDaPr.BaseAsync(c.Issues, c.Aprovacoes, correcao.IdExecucao, c.ConfirmarAsync, default,
            (_, _) => Task.FromResult(lida));
        Assert.Null(continuacao!.Base);
        Assert.Equal($"{motivo}; nada é preparado e nenhum agente começa", continuacao.Recusa);

        var aberta = await ContinuacaoDaPr.BaseAsync(c.Issues, c.Aprovacoes, correcao.IdExecucao, c.ConfirmarAsync, default,
            (_, _) => Task.FromResult<PullRequestDaEntregaDto?>(new(EstadoDoPullRequestDeCodigo.Aberto, H1, false)));
        Assert.Equal(H1, aberta!.Base!.Head);
    }

    // Sem os controles da escrita no mesmo hash (a validação local de build e testes, depois da revisão do gate), o resultado da correção
    // não é aprovado nem publicado. A tentativa termina sem cancelamento a mais pelo dono: a esteira cancela a execução (o trabalho fica na
    // worktree), o encaminhamento devolve a Issue a status:review e a vez termina com o motivo visível. Reprovada com rodada, volta ao
    // corretor.
    [Theory]
    [InlineData(null, 1, "o resultado não tem validação de build e testes")]
    [InlineData(SituacaoDaValidacao.Reprovada, 2, "build ou testes reprovados e sem rodada de correção")]
    public async Task SemValidacaoOuComRodadasEsgotadasACorrecaoNaoEhPublicada(SituacaoDaValidacao? validacao, int rodada, string motivo)
    {
        var c = new Cenario();
        var correcao = c.Correcao(Inicio.AddHours(2));
        c.Retomar(correcao);
        c.AbrirGate(correcao, rodada, validacao);
        var parada = await c.Servico.AvancarAsync(correcao.Id);
        Assert.True(parada.Mudou);
        Assert.Equal(EstadoDaExecucao.Cancelada, c.ExecucaoDa(correcao).Estado);
        Assert.StartsWith($"correção interrompida: {motivo}", Assert.Single(c.Cancelamentos).Motivo);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, correcao.Estado);

        var retorno = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", retorno.Motivo);
        c.Encaminhar(correcao);
        var fim = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, fim.Passo);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, correcao.Estado);
        Assert.Contains(motivo, correcao.Motivo);
        Assert.EndsWith("a Issue voltou a status:review, e a PR #12 segue na sua revisão sem esta correção", correcao.Motivo);
        Assert.Empty(c.Decisoes);
        Assert.Empty(c.Entregas.Chamadas);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo.StartsWith("Solicitar", StringComparison.Ordinal) &&
            m.Metodo != nameof(IMutacoesDeCodigoAppService.SolicitarEncaminhamentoParaRevisaoAsync));

        var comRodada = new Cenario();
        var outra = comRodada.Correcao(Inicio.AddHours(2));
        comRodada.AbrirGate(outra, 1, SituacaoDaValidacao.Reprovada);
        Assert.Equal(TipoDePassoDaEsteira.CorrigirArtefato, (await comRodada.Servico.AvancarAsync(outra.Id)).Passo);
        Assert.Equal(TipoDeDecisaoHumana.Corrigir, Assert.Single(comRodada.Decisoes).Decisao.Tipo);
        Assert.Empty(comRodada.Cancelamentos);
    }

    // Esgotadas as rodadas, a tentativa termina com o motivo visível e a Issue volta à revisão humana, sem o dono cancelar nada. O replay da
    // revisão já atendida não devolve; uma revisão nova do dono devolve de novo, com outra vez e outro limite de rodadas, e o replay dela
    // não gera outra.
    [Fact]
    public async Task OLimiteEsgotadoEncerraATentativaEUmaRevisaoNovaDevolveDeNovo()
    {
        var c = new Cenario();
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddHours(1)));
        var correcao = c.Correcao(Inicio.AddHours(2));
        c.Retomar(correcao);
        c.AbrirGate(correcao, 2, SituacaoDaValidacao.Reprovada);
        await c.Servico.AvancarAsync(correcao.Id);
        await c.Servico.AvancarAsync(correcao.Id);
        c.Encaminhar(correcao);
        await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, correcao.Estado);
        Assert.Equal(EstadoDaExecucao.Cancelada, c.ExecucaoDa(correcao).Estado);

        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);

        c.Revisoes.Add(Revisao(32, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddHours(3), texto: "Ainda falta o teste."));
        var nova = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Equal((new DevolucaoDaPrDto(12, 32), 3, H1), (nova.Devolucao, nova.Tentativa, nova.HeadDevolvido));
        Assert.Contains("Ainda falta o teste.", nova.Objetivo);
        Assert.Single(c.Cancelamentos);

        c.Correcao(Inicio.AddHours(4));
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);
    }

    // Antes de publicar, a PR é relida: mesclada, fechada ou com commit de uma pessoa, a correção termina com o motivo verdadeiro e nada
    // é enviado por cima. O motivo diz o que aconteceu com a PR, sem afirmar que ela continua em revisão quando já foi mesclada ou fechada.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, false, "a PR #12 já foi mesclada")]
    [InlineData(EstadoDoPullRequestDeCodigo.Fechado, false, "a PR #12 foi fechada sem merge")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, true, "a PR #12 tem commit que não é do D.A.N.T.E.")]
    public async Task HeadDePessoaOuPrMescladaInterrompemSemSobrescrever(EstadoDoPullRequestDeCodigo estado, bool alheio, string motivo)
    {
        var c = new Cenario { EstadoDaPr = estado };
        if (alheio) c.HeadDaPr = Alheio;
        var correcao = c.Correcao(Inicio.AddHours(2));
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        exec.Concluir(Inicio);
        c.LedgerDe(exec).Add(Executada(exec, CatalogoDeAcoes.EntregarArtefatoDoRoteiro,
            new() { ["base"] = H1, ["branch"] = Branch }, $"Commit {H2} na branch {Branch} sobre {H1[..12]}, sem push."));

        var parada = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, parada.Passo);
        Assert.StartsWith(motivo, correcao.Motivo);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, correcao.Estado);
        Assert.Equal(alheio ? "nada foi publicado, e a PR #12 segue na sua revisão sem esta correção" : "nada foi publicado na PR #12",
            correcao.Motivo![(correcao.Motivo.LastIndexOf("; ", StringComparison.Ordinal) + 2)..]);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo.StartsWith("Solicitar", StringComparison.Ordinal));
    }

    // Com a retomada executada (a Issue em status:in-progress), a interrupção depois da aprovação tenta devolver a Issue a status:review
    // pelo encaminhamento, que confere a PR de novo: com a PR ainda aberta e no head publicado, ela volta; sem isso, a vez termina com o
    // motivo do encaminhamento, e nada é enviado à PR.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AInterrupcaoDepoisDaRetomadaDevolveAIssueARevisaoQuandoAPrPermite(bool recusa)
    {
        // Com o ledger de eventos, como no host: a decisão de parar e o motivo dela ficam gravados entre as voltas.
        var c = new Cenario
        {
            ComLedgerDeEventos = true,
            RecusaDoAvanco = new InvalidOperationException("A inspeção conferiu outra base ou outro head; nada foi pedido."),
            RecusaDoEncaminhamento = recusa ? new InvalidOperationException("A PR #12 não está aberta neste repositório; nada foi pedido.") : null
        };
        var correcao = c.Correcao(Inicio.AddHours(2));
        c.Retomar(correcao);
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        exec.Concluir(Inicio);
        c.LedgerDe(exec).Add(Executada(exec, CatalogoDeAcoes.EntregarArtefatoDoRoteiro,
            new() { ["base"] = H1, ["branch"] = Branch }, $"Commit {H2} na branch {Branch} sobre {H1[..12]}, sem push."));

        var primeira = await c.Servico.AvancarAsync(correcao.Id);
        if (recusa)
        {
            Assert.Equal(TipoDePassoDaEsteira.Encerrar, primeira.Passo);
            Assert.Equal("A inspeção conferiu outra base ou outro head; nada foi pedido.; a Issue não voltou a status:review " +
                "(A PR #12 não está aberta neste repositório; nada foi pedido.)", correcao.Motivo);
            return;
        }
        Assert.Equal($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", primeira.Motivo);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, correcao.Estado);
        c.Encaminhar(correcao);
        var fim = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, fim.Passo);
        Assert.Equal("A inspeção conferiu outra base ou outro head; nada foi pedido.; a Issue voltou a status:review, e a PR #12 segue na " +
            "sua revisão sem esta correção", correcao.Motivo);
        Assert.Empty(c.Cancelamentos);
    }

    // A recusa do próprio avanço (o head mudou entre a leitura e o pedido) também termina com o motivo dela, sem enviar nada.
    [Fact]
    public async Task ARecusaDoAvancoInterrompeComOMotivo()
    {
        var c = new Cenario
        {
            RecusaDoAvanco = new RemontagemRecusadaComAvisoException("A PR #12 tem commit que o D.A.N.T.E. não publicou; nada foi pedido.")
        };
        var correcao = c.Correcao(Inicio.AddHours(2));
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        exec.Concluir(Inicio);
        c.LedgerDe(exec).Add(Executada(exec, CatalogoDeAcoes.EntregarArtefatoDoRoteiro,
            new() { ["base"] = H1, ["branch"] = Branch }, $"Commit {H2} na branch {Branch} sobre {H1[..12]}, sem push."));
        var parada = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, parada.Passo);
        Assert.Contains("não publicou", correcao.Motivo);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, correcao.Estado);
    }

    // A recusa do avanço uma vez só, seguida de um avanço que agora passaria: a decisão de parar já foi gravada, e a volta seguinte só
    // devolve a Issue a status:review e termina com o motivo da recusa. O avanço nunca é pedido de novo. Sem o ledger de eventos no host, o
    // encaminhamento pedido antes do avanço prova a decisão do mesmo jeito.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecusaUnicaDoAvancoNaoEhRepetidaDepoisDeDecididaAParada(bool comLedgerDeEventos)
    {
        var c = new Cenario
        {
            ComLedgerDeEventos = comLedgerDeEventos, EncaminhamentoExecuta = true,
            RecusaDoAvanco = new InvalidOperationException("A inspeção conferiu outra base ou outro head; nada foi pedido.")
        };
        var correcao = c.Correcao(Inicio.AddHours(2), revisao: 31);
        c.Retomar(correcao);
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        exec.Concluir(Inicio);
        c.LedgerDe(exec).Add(Executada(exec, CatalogoDeAcoes.EntregarArtefatoDoRoteiro,
            new() { ["base"] = H1, ["branch"] = Branch }, $"Commit {H2} na branch {Branch} sobre {H1[..12]}, sem push."));

        var primeira = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", primeira.Motivo);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, correcao.Estado);
        if (comLedgerDeEventos)
            Assert.Contains("outra base ou outro head", Assert.Single(c.Eventos, e => e.Tipo == TipoDeEventoDeOrquestracao.CorrecaoInterrompida).Dados);
        // A recusa sumiu: o avanço passaria agora, mas a correção já foi parada.
        c.RecusaDoAvanco = null;
        var fim = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, fim.Passo);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, correcao.Estado);
        Assert.Equal((comLedgerDeEventos ? "A inspeção conferiu outra base ou outro head; nada foi pedido."
            : "a correção foi interrompida antes de ser publicada") +
            "; a Issue voltou a status:review, e a PR #12 segue na sua revisão sem esta correção", correcao.Motivo);
        Assert.Single(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarAtualizacaoAsync));
        Assert.Single(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarEncaminhamentoParaRevisaoAsync));
    }

    // A execução da correção falhou depois da retomada e a recuperação é recusada: a vez não termina direto com a Issue em
    // status:in-progress. Ela volta a status:review pelo encaminhamento, com o motivo da recusa, e a recuperação não é tentada de novo.
    [Fact]
    public async Task ARecuperacaoRecusadaDepoisDaRetomadaDevolveAIssueARevisaoComOMotivo()
    {
        var c = new Cenario
        {
            ComLedgerDeEventos = true, EncaminhamentoExecuta = true,
            Recuperacao = new RecuperacaoPossivelDto(TipoDeRecuperacao.RetomadaDaEscrita, 1, 2),
            ImpedimentoDaRecuperacao = "a worktree está em outro host"
        };
        var correcao = c.Correcao(Inicio.AddHours(2), revisao: 31);
        c.Retomar(correcao);
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        exec.Falhar("a sessão acabou antes do fim", Inicio);

        var primeira = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", primeira.Motivo);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, correcao.Estado);
        var fim = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, fim.Passo);
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, correcao.Estado);
        Assert.StartsWith("a sessão acabou antes do fim Não foi recuperada: a worktree está em outro host.", correcao.Motivo);
        Assert.EndsWith("a Issue voltou a status:review, e a PR #12 segue na sua revisão sem esta correção", correcao.Motivo);
        Assert.Equal(1, c.Recuperacoes);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarAtualizacaoAsync));
    }

    // A correção que esperava o dono e foi cancelada por ele também não termina com a Issue em status:in-progress: volta à esteira, que a
    // devolve a status:review antes de encerrar. Sem retomada (a Issue nunca saiu de status:review), termina direto, como antes.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACorrecaoCanceladaEnquantoEsperavaODonoVoltaARevisao(bool retomada)
    {
        var c = new Cenario { ComLedgerDeEventos = true, EncaminhamentoExecuta = true };
        var correcao = c.Correcao(Inicio.AddHours(2), revisao: 31);
        if (retomada) c.Retomar(correcao);
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        correcao.AguardarPessoa("avance_branch_da_pr com efeito incerto", Inicio.AddHours(3));
        exec.Cancelar("pedido do dono", Inicio);

        await c.Servico.EncerrarCanceladasAsync(c.Operacao.Id);
        if (!retomada)
        {
            Assert.Equal((EstadoDaIssueDaEsteira.Encerrada, "execução cancelada"), (correcao.Estado, correcao.Motivo));
            return;
        }
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, correcao.Estado);
        Assert.Equal($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", (await c.Servico.AvancarAsync(correcao.Id)).Motivo);
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, (await c.Servico.AvancarAsync(correcao.Id)).Passo);
        Assert.Equal("execução cancelada: pedido do dono; a Issue voltou a status:review, e a PR #12 segue na sua revisão sem esta correção",
            correcao.Motivo);
    }

    // Com uma ação da correção de efeito incerto, a decisão continua do dono: a vez espera por ele, como qualquer outra.
    [Fact]
    public async Task ComEfeitoIncertoACorrecaoEsperaODono()
    {
        var c = new Cenario();
        var correcao = c.Correcao(Inicio.AddHours(2));
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        exec.Concluir(Inicio);
        c.LedgerDe(exec).Add(Executada(exec, CatalogoDeAcoes.EntregarArtefatoDoRoteiro,
            new() { ["base"] = H1, ["branch"] = Branch }, $"Commit {H2} na branch {Branch} sobre {H1[..12]}, sem push."));
        c.LedgerDe(exec).Add(Incerta(exec, CatalogoDeAcoes.AtualizarBranch,
            new() { ["branch"] = Branch, ["head"] = H1, ["commit"] = H2, ["issue"] = "7", ["pull_request"] = "12" }, Inicio));
        var parada = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal(TipoDePassoDaEsteira.ChamarPessoa, parada.Passo);
        Assert.Equal(EstadoDaIssueDaEsteira.AguardandoPessoa, correcao.Estado);
    }

    // Erro ou cancelamento da execução da correção: termina com o motivo da execução, e nada vai à PR.
    [Theory]
    [InlineData(true, "execução cancelada: pedido do dono")]
    [InlineData(false, "execução falhou: o implementador saiu")]
    public async Task ErroOuCancelamentoInterrompemComOMotivo(bool cancelar, string motivo)
    {
        var c = new Cenario();
        var correcao = c.Correcao(Inicio.AddHours(2));
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        if (cancelar) exec.Cancelar("pedido do dono", Inicio);
        else exec.Falhar("o implementador saiu", Inicio);
        var fim = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal((TipoDePassoDaEsteira.Encerrar, $"{motivo}; nada foi publicado na PR #12"), (fim.Passo, fim.Motivo));
        Assert.Equal(EstadoDaIssueDaEsteira.Encerrada, correcao.Estado);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo.StartsWith("Solicitar", StringComparison.Ordinal));
    }

    // O limite de rodadas é o da escrita, por devolução: esgotado, a Issue para com o motivo visível, e nada vai à PR (a Issue continua
    // em status:review no GitHub, onde sempre esteve).
    [Fact]
    public void ORoteiroDaCorrecaoTemOLimiteDeRodadasDaEscrita()
    {
        var fatos = new FatosDaEsteira
        {
            Execucao = EstadoDaExecucao.AguardandoAprovacao, AguardandoClaim = false, Acoes = new Dictionary<string, SituacaoDaAcao>(),
            Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.ToHashSet(), ArtefatoPendente = true, Validacao = SituacaoDaValidacao.Reprovada,
            PodeCorrigir = false, Devolucao = true
        };
        var passo = DecisaoDaEsteira.Decidir(fatos);
        Assert.Equal((TipoDePassoDaEsteira.ChamarPessoa, "build ou testes reprovados e sem rodada de correção"), (passo.Tipo, passo.Motivo));
        Assert.Equal(TipoDePassoDaEsteira.CorrigirArtefato, DecisaoDaEsteira.Decidir(fatos with { PodeCorrigir = true }).Tipo);
    }

    [Fact]
    public void ADecisaoDaCorrecaoSoEntregaOCommitEAvancaABranch()
    {
        FatosDaEsteira Fatos(params string[] feitas) => new()
        {
            Execucao = EstadoDaExecucao.Concluida, AguardandoClaim = false, Devolucao = true, CiADisparar = true,
            Acoes = feitas.ToDictionary(a => a, _ => new SituacaoDaAcao(Guid.NewGuid(), EstadoDaAprovacaoDeAcao.Executada, null, 0)),
            Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.ToHashSet()
        };
        Assert.Same(CatalogoDeAcoes.EntregarArtefatoDoRoteiro, DecisaoDaEsteira.Decidir(Fatos()).Acao);
        Assert.Same(CatalogoDeAcoes.AtualizarBranch, DecisaoDaEsteira.Decidir(Fatos(CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome)).Acao);
        Assert.Same(CatalogoDeAcoes.EncaminharParaRevisao,
            DecisaoDaEsteira.Decidir(Fatos(CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome, CatalogoDeAcoes.AtualizarBranch.Nome)).Acao);
        Assert.Equal(TipoDePassoDaEsteira.Entregar, DecisaoDaEsteira.Decidir(Fatos(CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome,
            CatalogoDeAcoes.AtualizarBranch.Nome, CatalogoDeAcoes.EncaminharParaRevisao.Nome)).Tipo);
    }

    // A correção que termina sem entrega devolve a Issue a status:review se a retomada a tirou de lá; sem retomada, termina direto; com o
    // encaminhamento recusado pelo dono ou incerto, termina com o motivo dele, sem repetir.
    [Fact]
    public void ACorrecaoSemEntregaDevolveAIssueARevisaoSeARetomadaATirouDeLa()
    {
        FatosDaEsteira Fatos(EstadoDaExecucao execucao, params (string Acao, EstadoDaAprovacaoDeAcao Estado)[] acoes) => new()
        {
            Execucao = execucao, MotivoDaExecucao = "pedido do dono", AguardandoClaim = false, Devolucao = true,
            Acoes = acoes.ToDictionary(a => a.Acao, a => new SituacaoDaAcao(Guid.NewGuid(), a.Estado, null, 0)),
            Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.ToHashSet()
        };
        var retomada = (CatalogoDeAcoes.ReivindicarIssue.Nome, EstadoDaAprovacaoDeAcao.Executada);
        Assert.Equal((TipoDePassoDaEsteira.Encerrar, "execução cancelada: pedido do dono"),
            (DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Cancelada)).Tipo, DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Cancelada)).Motivo));
        Assert.Same(CatalogoDeAcoes.EncaminharParaRevisao, DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Cancelada, retomada)).Acao);
        Assert.Same(CatalogoDeAcoes.EncaminharParaRevisao, DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Falhou, retomada)).Acao);
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Cancelada, retomada,
            (CatalogoDeAcoes.EncaminharParaRevisao.Nome, EstadoDaAprovacaoDeAcao.Executada))).Tipo);
        var recusado = DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Cancelada, retomada,
            (CatalogoDeAcoes.EncaminharParaRevisao.Nome, EstadoDaAprovacaoDeAcao.Recusada)));
        Assert.Equal((TipoDePassoDaEsteira.Encerrar, "execução cancelada: pedido do dono; a Issue não voltou a status:review " +
            $"(você recusou {CatalogoDeAcoes.EncaminharParaRevisao.Nome})"), (recusado.Tipo, recusado.Motivo));
        // Fora da correção, a execução cancelada termina como sempre.
        Assert.Equal(TipoDePassoDaEsteira.Encerrar, DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Cancelada, retomada) with { Devolucao = false }).Tipo);
    }

    // A PR fechada sem merge pode ser reaberta: a conclusão da devolução sobre ela vale só por um tempo, e a revisão nova do dono na PR
    // reaberta devolve de novo no mesmo processo, uma vez só. A mesclada nunca volta, e não é relida.
    [Fact]
    public async Task APrFechadaEReabertaComPedidoNovoDevolveNoMesmoProcesso()
    {
        var sinais = new SinaisDoCiDasPrs();
        var c = new Cenario { EstadoDaPr = EstadoDoPullRequestDeCodigo.Fechado, Sinais = sinais, ComLedgerDeEventos = true };
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes));
        int Lidas() => c.Mutacoes.Chamadas.Count(m => m.Metodo == nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync));
        var fechada = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Null(fechada.Devolucao);
        Assert.Contains("a PR foi fechada sem merge; nada é corrigido", fechada.Motivo);
        // A leitura do CI decide sozinha sobre a PR fechada: a devolução não a tira da leitura dele.
        Assert.False(sinais.Encerrada(Alias, 12));
        Assert.Contains("fechada sem merge", (await c.Servico.EscolherAsync(c.Operacao.Id)).Motivo);
        Assert.Equal(1, Lidas());

        // Reaberta, com uma revisão nova sobre o mesmo head: passado o prazo da conclusão, a PR é lida de novo e devolvida.
        c.EstadoDaPr = EstadoDoPullRequestDeCodigo.Aberto;
        c.Revisoes.Add(Revisao(32, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddMinutes(40)));
        c.Agora += EsteiraAppService.ReleituraDaPrFechada;
        var reaberta = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Equal(new DevolucaoDaPrDto(12, 32), reaberta.Devolucao);
        Assert.Equal(2, Lidas());
        // A correção nasce dela; o replay da mesma revisão não gera outra.
        var correcao = c.Correcao(c.Agora, revisao: 32);
        c.Retomar(correcao);
        c.Encaminhar(correcao);
        correcao.EncerrarSemEntrega("teste", c.Agora);
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        exec.Concluir(Inicio);
        Assert.Null((await c.Servico.EscolherAsync(c.Operacao.Id)).Devolucao);

        // Mesclada: a conclusão é para sempre, mesmo depois do prazo.
        var mesclada = new Cenario { EstadoDaPr = EstadoDoPullRequestDeCodigo.Mesclado, Sinais = new SinaisDoCiDasPrs() };
        await mesclada.Servico.EscolherAsync(mesclada.Operacao.Id);
        mesclada.Agora += EsteiraAppService.ReleituraDaPrFechada * 3;
        await mesclada.Servico.EscolherAsync(mesclada.Operacao.Id);
        Assert.Equal(1, mesclada.Mutacoes.Chamadas.Count(m => m.Metodo == nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync)));
    }

    // A PR que a leitura do CI viu encerrada antes (AD-163) ainda é lida uma vez pela devolução: o pedido nela aparece com o motivo, e só
    // então a devolução guarda a conclusão e para de ler.
    [Fact]
    public async Task APrQueOCiViuEncerradaAntesAindaMostraOPedido()
    {
        var sinais = new SinaisDoCiDasPrs();
        sinais.Encerrar(Alias, 12);
        var c = new Cenario { EstadoDaPr = EstadoDoPullRequestDeCodigo.Mesclado, Sinais = sinais };
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes));
        var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);
        Assert.Contains("#7: a revisão de dono pediu alterações na PR #12, mas a PR já foi mesclada; nada é corrigido", escolha.Motivo);
        var lidas = c.Mutacoes.Chamadas.Count(m => m.Metodo == nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync));
        Assert.Equal(1, lidas);
        Assert.Contains("a PR já foi mesclada", (await c.Servico.EscolherAsync(c.Operacao.Id)).Motivo);
        Assert.Equal(lidas, c.Mutacoes.Chamadas.Count(m => m.Metodo == nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync)));
    }

    // ---- o que a correção herda ----

    [Fact]
    public async Task AWorktreeDaCorrecaoParteDaBranchEDoHeadPublicadoDaPr()
    {
        var c = new Cenario();
        Assert.Null(await ContinuacaoDaPr.BaseAsync(c.Issues, c.Aprovacoes, c.Original.IdExecucao, c.ConfirmarAsync));
        var correcao = c.Correcao(Inicio.AddHours(2));
        var primeira = (await ContinuacaoDaPr.BaseAsync(c.Issues, c.Aprovacoes, correcao.IdExecucao, c.ConfirmarAsync))!.Base!;
        Assert.Equal((12, Branch, H1), (primeira.PullRequest, primeira.Branch, primeira.Head));
        Assert.Equal([c.Original.IdExecucao], primeira.ExecucoesAnteriores);

        // A segunda devolução parte do que a primeira publicou, e a worktree das duas vezes anteriores pode estar com a branch.
        correcao.Entregar(Inicio.AddHours(3));
        c.Publicar(H2);
        var segunda = c.Correcao(Inicio.AddHours(5));
        var base2 = (await ContinuacaoDaPr.BaseAsync(c.Issues, c.Aprovacoes, segunda.IdExecucao, c.ConfirmarAsync))!.Base!;
        Assert.Equal((12, Branch, H2), (base2.PullRequest, base2.Branch, base2.Head));
        Assert.Equal([c.Original.IdExecucao, correcao.IdExecucao], base2.ExecucoesAnteriores);
    }

    // Um avanço incerto que o provedor comprova (H1→H2) vale igual na seleção, na worktree e antes da publicação: a seleção não escolhe H2
    // para a worktree preparar H1. Sem a prova, nada segue, e o motivo aparece, em vez de cair na base do claim e numa branch nova.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AvancoIncertoComprovadoValeNaSelecaoNaWorktreeENaPublicacao(bool comprovado)
    {
        var c = new Cenario();
        var anterior = c.Correcao(Inicio.AddHours(1));
        var execAnterior = c.ExecucaoDa(anterior);
        var avanco = Incerta(execAnterior, CatalogoDeAcoes.AtualizarBranch,
            new() { ["branch"] = Branch, ["head"] = H1, ["commit"] = H2, ["issue"] = "7", ["pull_request"] = "12" }, Inicio.AddHours(1));
        c.LedgerDe(execAnterior).Add(avanco);
        anterior.Entregar(Inicio.AddHours(2));
        c.HeadDaPr = H2;
        c.Confirmacao = a => a.Id == avanco.Id ? comprovado : false;
        c.Revisoes.Add(Revisao(31, EstadoDaRevisaoDePullRequest.PedeAlteracoes, enviada: Inicio.AddHours(3), commit: H2));

        var escolha = await c.Servico.EscolherAsync(c.Operacao.Id);
        var correcao = c.Correcao(Inicio.AddHours(4));
        var continuacao = await ContinuacaoDaPr.BaseAsync(c.Issues, c.Aprovacoes, correcao.IdExecucao, c.ConfirmarAsync);
        if (!comprovado)
        {
            Assert.Null(escolha.Devolucao);
            Assert.Contains("o avanço da branch da PR para dddddddddddd ficou incerto e o GitHub não o confirma", escolha.Motivo);
            Assert.Null(continuacao!.Base);
            Assert.Contains("ficou incerto e o GitHub não o confirma; nada é preparado", continuacao.Recusa);
            return;
        }
        Assert.Equal((new DevolucaoDaPrDto(12, 31), H2), (escolha.Devolucao, escolha.HeadDevolvido));
        Assert.Equal(H2, continuacao!.Base!.Head);

        // Antes do commit da correção, a PR é relida no mesmo head provado: nada interrompe, e o commit é pedido.
        var exec = c.ExecucaoDa(correcao);
        exec.Iniciar(Inicio);
        exec.Concluir(Inicio);
        var commit = await c.Servico.AvancarAsync(correcao.Id);
        Assert.Equal($"{CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome} pedida", commit.Motivo);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, correcao.Estado);
    }

    [Fact]
    public void ODiagnosticoDoCiEntraLimitadoESoDoHeadDaCorrecao()
    {
        var sinal = new DevolucaoPelaRevisao(31, new UsuarioDeCodigoDto(Pessoa, "dono", true), H1, Inicio, new string('x', 10_000));
        var (objetivo, _) = ObjetivoDaDevolucao.Montar(Alias, 7, 12, sinal, new string('t', 9_000));
        Assert.NotNull(objetivo);
        Assert.Contains("[… cortado no limite de tamanho]", objetivo);
        Assert.True(objetivo.Length <= RoteiroDaExecucao.TamanhoMaximoDoObjetivo - ObjetivoDaDevolucao.LimiteDoDiagnostico);
        // Sem diagnóstico, ou de outro commit, o objetivo fica como está.
        Assert.Equal(objetivo, ObjetivoDaDevolucao.ComDiagnostico(objetivo, null, H1));
        Assert.Equal(objetivo, ObjetivoDaDevolucao.ComDiagnostico(objetivo, new DiagnosticoDeCiDto
        {
            Situacao = new SituacaoDoCiDoPullRequestDto { NumeroDoPr = 12 }, Estado = EstadoDoDiagnosticoDeCi.SemFalha, ObtidoEm = Inicio,
            ShaDoHead = H1
        }, H1));
        Assert.Equal(objetivo, ObjetivoDaDevolucao.ComDiagnostico(objetivo, Diagnostico(H2, Job(1, 10)), H1));
    }

    // Diagnóstico concluído com vários jobs e logs longos: o que cabe entra (sempre dentro do envelope inteiro e do limite), o resto fica
    // de fora, e nada lança, qualquer que seja o tamanho do objetivo e de cada log.
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(200)]
    [InlineData(1_000)]
    [InlineData(20_000)]
    public void ODiagnosticoComVariosJobsELogLongoCabeSemLancar(int linhasDeLog)
    {
        var sinal = new DevolucaoPelaRevisao(31, new UsuarioDeCodigoDto(Pessoa, "dono", true), H1, Inicio, "Corrija o teste.");
        var curto = ObjetivoDaDevolucao.Montar(Alias, 7, 12, sinal, null).Objetivo!;
        var longo = ObjetivoDaDevolucao.Montar(Alias, 7, 12, sinal with { TextoNaoConfiavel = new string('x', 10_000) },
            new string('t', 9_000)).Objetivo!;
        var diagnostico = Diagnostico(H1, Job(1, linhasDeLog), Job(2, linhasDeLog), Job(3, linhasDeLog));
        foreach (var objetivo in new[] { curto, longo })
        {
            var completo = ObjetivoDaDevolucao.ComDiagnostico(objetivo, diagnostico, H1);
            Assert.StartsWith(objetivo, completo);
            Assert.True(completo.Length <= RoteiroDaExecucao.TamanhoMaximoDoObjetivo);
            Assert.True(completo.Length - objetivo.Length <= ObjetivoDaDevolucao.LimiteDoDiagnostico + 200);
            // Cada envelope aberto é fechado: nenhum é partido.
            Assert.Equal(Contar(completo, SanitizacaoDeTextoDeCi.AberturaDoEnvelope), Contar(completo, SanitizacaoDeTextoDeCi.FechamentoDoEnvelope));
            if (completo != objetivo) Assert.Contains("Job 1, commit cccccccccccc", completo);
        }
        // Com o objetivo curto, ao menos o primeiro job entra, com a última linha do log (onde a falha costuma estar).
        var comCurto = ObjetivoDaDevolucao.ComDiagnostico(curto, diagnostico, H1);
        Assert.Contains("Job 1, commit cccccccccccc", comCurto);
        if (linhasDeLog > 0) Assert.Contains($"linha {linhasDeLog - 1} do job 1", comCurto);

        static int Contar(string texto, string marca) => (texto.Length - texto.Replace(marca, "", StringComparison.Ordinal).Length) / marca.Length;
    }

    private static DiagnosticoDeCiDto Diagnostico(string head, params DiagnosticoDoJobDeCiDto[] jobs) => new()
    {
        Situacao = new SituacaoDoCiDoPullRequestDto { NumeroDoPr = 12 }, Estado = EstadoDoDiagnosticoDeCi.Concluido, ObtidoEm = Inicio,
        ShaDoHead = head, Jobs = jobs
    };

    private static DiagnosticoDoJobDeCiDto Job(long id, int linhasDeLog)
    {
        var repositorio = new RepositorioDeCi(Alias, "dono/app", 42, new ConexaoDeCi("pessoal", "secret://host/DANTE_CI_TOKEN"));
        var execucao = new ExecucaoDeCiDto
        {
            Identidade = new IdentidadeDaExecucaoDeCi(repositorio, 1, 100 + id, 1, H1), NomeDoWorkflow = "ci", Gatilho = "pr",
            Estado = Dante.Application.IntegracaoDeCi.EstadoDaExecucao.Falha, UrlOficial = new Uri($"https://ci.exemplo/runs/{id}"),
            CriadaEm = Inicio, AtualizadaEm = Inicio, NumerosDePr = [12],
            Jobs = [new JobDeCiDto { IdDoJob = id, Nome = $"testes {id}", Estado = Dante.Application.IntegracaoDeCi.EstadoDaExecucao.Falha,
                UrlOficial = new Uri($"https://ci.exemplo/jobs/{id}") }]
        };
        var falha = MatrizDeFalhasDeCi.Classificar(CategoriaDaFalhaDeCi.ErroNoCodigoOuTeste, execucao,
            [new EvidenciaDeCiDto(TipoDeEvidenciaDeCi.EtapaComFalha, "Etapa 3 falhou", idDoJob: id, numeroDaEtapa: 3)]);
        var log = string.Join('\n', Enumerable.Range(0, linhasDeLog).Select(i => $"linha {i} do job {id}: " + new string('l', 60)));
        return new DiagnosticoDoJobDeCiDto
        {
            Falha = falha, IdDoJob = id, NomeDoJob = $"testes {id}", UrlOficial = new Uri($"https://ci.exemplo/jobs/{id}"),
            Causa = "O teste falhou.", Confianca = ConfiancaDoDiagnosticoDeCi.Alta, Acao = AcaoSugeridaParaCi.Corrigir,
            Trecho = linhasDeLog == 0 ? null : SanitizacaoDeTextoDeCi.Sanitizar(log, 1024 * 1024)
        };
    }

    // ---- apoio ----

    private static ListaDeRevisoesDto Lista(params RevisaoDePullRequestDto[] revisoes) => new(revisoes, true);

    private static RevisaoDePullRequestDto Revisao(long id, EstadoDaRevisaoDePullRequest estado, DateTimeOffset? enviada = null,
        string? commit = null, UsuarioDeCodigoDto? autor = null, string texto = "Corrija isto.") =>
        new(id, estado, autor ?? new UsuarioDeCodigoDto(Pessoa, "dono", true), false, commit ?? H1, enviada ?? Inicio.AddMinutes(30), texto);

    private sealed class Cenario
    {
        private readonly Dictionary<Guid, List<AprovacaoDeAcao>> ledgers = [];
        private readonly List<Execucao> execucoes = [];
        private readonly List<(int Numero, string Prioridade, DateTimeOffset ProntaDesde)> novas = [];
        private AutorizacaoPrevia? operacao;
        private long numero = 1;

        public Cenario()
        {
            Mutacoes = Falso<IMutacoesDeCodigoAppService>.Criar((m, argumentos) => m.Name switch
            {
                nameof(IMutacoesDeCodigoAppService.LerDevolucaoAsync) => Task.FromResult(new LeituraDaDevolucaoDto(
                    new PullRequestDaEntregaDto(EstadoDaPr, HeadDaPr, false), EstadoDaIssue, LabelsDaDevolvida,
                    new ListaDeRevisoesDto(Revisoes.ToArray(), true))),
                nameof(IMutacoesDeCodigoAppService.LerEntregaAsync) => Task.FromResult(new SituacaoDaEntregaDto(
                    new PullRequestDaEntregaDto(EstadoDaPr, HeadDaPr, false), EstadoDaIssue)),
                nameof(IMutacoesDeCodigoAppService.EfeitoConfirmadoAsync) => Task.FromResult(Confirmacao((AprovacaoDeAcao)argumentos[0]!)),
                nameof(IMutacoesDeCodigoAppService.SolicitarAtualizacaoAsync) => RecusaDoAvanco is { } recusa
                    ? Task.FromException<PedidoDeAcaoDto>(recusa) : Task.FromResult<PedidoDeAcaoDto>(null!),
                // Com EncaminhamentoExecuta, o pedido vira o encaminhamento executado no ledger da própria execução, como pela autorização.
                nameof(IMutacoesDeCodigoAppService.SolicitarEncaminhamentoParaRevisaoAsync) when RecusaDoEncaminhamento is null && EncaminhamentoExecuta =>
                    EncaminharPeloPedido((Guid)argumentos[1]!),
                nameof(IMutacoesDeCodigoAppService.SolicitarReivindicacaoAsync) => Task.FromResult<PedidoDeAcaoDto>(null!),
                nameof(IMutacoesDeCodigoAppService.SolicitarEncaminhamentoParaRevisaoAsync) => RecusaDoEncaminhamento is { } semRetorno
                    ? Task.FromException<PedidoDeAcaoDto>(semRetorno) : Task.FromResult<PedidoDeAcaoDto>(null!),
                _ => throw new NotSupportedException(m.Name)
            });
            Entregas = Falso<IEntregaDoArtefatoAppService>.Criar((m, _) => m.Name == nameof(IEntregaDoArtefatoAppService.PedirSemExecutarAsync)
                ? Task.FromResult<SolicitacaoDeEntregaDto>(null!) : throw new NotSupportedException(m.Name));
            Issues = Falso<IIssueDaEsteiraRepository>.Criar((m, argumentos) => m.Name switch
            {
                nameof(IIssueDaEsteiraRepository.ObterPorIdAsync) => Task.FromResult(Vinculos.SingleOrDefault(i => i.Id == (Guid)argumentos[0]!)),
                nameof(IIssueDaEsteiraRepository.ObterDaExecucaoAsync) =>
                    Task.FromResult(Vinculos.SingleOrDefault(i => i.IdExecucao == (Guid)argumentos[0]!)),
                nameof(IIssueDaEsteiraRepository.ListarDaAutorizacaoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>(
                    Vinculos.Where(i => i.IdAutorizacao == (Guid)argumentos[0]!).ToArray()),
                nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>(
                    Vinculos.OrderBy(i => i.CriadaEm).ToArray()),
                _ => throw new NotSupportedException(m.Name)
            }).Servico;
            Aprovacoes = Falso<IAprovacaoDeAcaoRepository>.Criar((m, argumentos) => m.Name switch
            {
                nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync) => Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>(
                    ledgers.GetValueOrDefault((Guid)argumentos[0]!)?.ToArray() ?? []),
                nameof(IAprovacaoDeAcaoRepository.ObterPorIdAsync) => Task.FromResult(ledgers.Values.SelectMany(l => l)
                    .SingleOrDefault(a => a.Id == (Guid)argumentos[0]!)),
                _ => throw new NotSupportedException(m.Name)
            }).Servico;
        }

        public bool Temporaria { get; init; }
        // Com o ledger de eventos: cada correção grava a revisão que a originou (revisaoQueDevolveu), como RoteirosAppService.
        public bool ComLedgerDeEventos { get; init; }
        public Dictionary<Guid, long> RevisaoDaVez { get; } = [];
        public int Paralelismo { get; init; } = 3;
        public bool ComDisparo { get; init; }
        public EstadoDoPullRequestDeCodigo EstadoDaPr { get; set; } = EstadoDoPullRequestDeCodigo.Aberto;
        public EstadoDoItemDeCodigo EstadoDaIssue { get; init; } = EstadoDoItemDeCodigo.Aberto;
        public IReadOnlyList<string> LabelsDaDevolvida { get; init; } = ["status:review", "p1"];
        public Exception? RecusaDoAvanco { get; set; }
        public bool EncaminhamentoExecuta { get; init; }
        // A recuperação que o roteiro oferece para a execução parada, e por que ela não acontece (nulo: acontece).
        public RecuperacaoPossivelDto? Recuperacao { get; init; }
        public string? ImpedimentoDaRecuperacao { get; init; }
        public int Recuperacoes { get; private set; }
        // O relógio da esteira.
        public DateTimeOffset Agora { get; set; } = Inicio.AddHours(6);
        // Os eventos que a esteira gravou (com o ledger de eventos).
        public List<EventoDeOrquestracao> Eventos { get; } = [];
        public Exception? RecusaDoEncaminhamento { get; init; }
        // Execuções criadas esperando o claim (a retomada da PR devolvida), e as liberadas depois dele.
        public HashSet<Guid> AguardandoClaim { get; } = [];
        public List<string> Liberadas { get; } = [];
        // Os cancelamentos que a esteira pediu (código e motivo).
        public List<(string Codigo, string? Motivo)> Cancelamentos { get; } = [];
        public SinaisDoCiDasPrs? Sinais { get; init; }
        // O que o provedor confirma de um efeito incerto (a branch exatamente no commit dele).
        public Func<AprovacaoDeAcao, bool?> Confirmacao { get; set; } = _ => false;
        public Task<bool?> ConfirmarAsync(AprovacaoDeAcao aprovacao, CancellationToken _) => Task.FromResult(Confirmacao(aprovacao));
        // O plano da correção do grupo (Claude implementa, Codex revisa, roteiro até o gate) e quem o pediu.
        public PlanoDaEsteiraDto? PlanoDaCorrecao { get; set; }
        public List<PedidoDoPlanoDaEsteiraDto> PedidosDeCorrecao { get; } = [];
        // O gate de cada execução (pedido pendente com a rodada), a validação do hash e as decisões tomadas pela autorização prévia.
        public Dictionary<Guid, PedidoDeAprovacaoDto> Gates { get; } = [];
        public Dictionary<Guid, SituacaoDaValidacao> Validacoes { get; } = [];
        public List<(string Codigo, DecisaoHumanaDto Decisao)> Decisoes { get; } = [];
        public string HeadDaPr { get; set; } = H1;
        public List<RevisaoDePullRequestDto> Revisoes { get; } = [];
        public List<IssueDaEsteira> Vinculos { get; } = [];
        public Falso<IMutacoesDeCodigoAppService> Mutacoes { get; }
        public Falso<IEntregaDoArtefatoAppService> Entregas { get; }
        public IIssueDaEsteiraRepository Issues { get; }
        public IAprovacaoDeAcaoRepository Aprovacoes { get; }

        public PoliticaDaEsteira Politica { get; } = new(Alias, "dono/app", 1, [PoliticaDaEsteira.LabelPronta], [PoliticaDaEsteira.LabelEpic],
            [Pessoa], 10, new string('a', 64), ["p0", "p1", "p2"]);

        public AutorizacaoPrevia Operacao => operacao ??= CriarOperacao();

        // A primeira vez da Issue #7: implementada, publicada em H1 e entregue na PR #12.
        public IssueDaEsteira Original
        {
            get
            {
                _ = Operacao;
                return Vinculos[0];
            }
        }

        private AutorizacaoPrevia CriarOperacao()
        {
            var grupos = new[] { new GrupoAutorizado("eng", HashDoGrupo) };
            var autorizacao = Temporaria
                ? new AutorizacaoPrevia(Alias, Canal, Dono, Politica.Hash, grupos, AutorizacaoPrevia.AcoesAutorizaveis, [], Paralelismo, 10,
                    Inicio.AddHours(-1), Inicio.AddDays(2))
                : AutorizacaoPrevia.Permanente(Alias, Canal, Dono, Politica.Hash, grupos, AutorizacaoPrevia.AcoesAutorizaveis, Paralelismo, 3,
                    Inicio.AddHours(-1));
            autorizacao.Confirmar(Canal, Dono, autorizacao.Hash, Inicio.AddHours(-1));
            operacao = autorizacao;
            var execucao = NovaExecucao();
            var original = new IssueDaEsteira(autorizacao, execucao, 7, Inicio);
            Vinculos.Add(original);
            var ledger = LedgerDe(execucao);
            ledger.Add(Executada(execucao, CatalogoDeAcoes.ReivindicarIssue, new() { ["issue"] = "7", ["base_sha"] = Base }));
            ledger.Add(Executada(execucao, CatalogoDeAcoes.EntregarArtefatoDoRoteiro, new() { ["base"] = Base, ["branch"] = Branch }));
            ledger.Add(Executada(execucao, CatalogoDeAcoes.PublicarBranch,
                new() { ["branch"] = Branch, ["commit"] = H1, ["base"] = Base, ["issue"] = "7" }));
            ledger.Add(Executada(execucao, CatalogoDeAcoes.AbrirPullRequest,
                new() { ["branch"] = Branch, ["base_branch"] = "main", ["commit"] = H1, ["issue"] = "7" }, ProvaDaAbertura.Criada(12, Branch, "main")));
            original.RegistrarPullRequest(12, Inicio.AddMinutes(10));
            original.Entregar(Inicio.AddMinutes(15));
            return autorizacao;
        }

        public List<AprovacaoDeAcao> LedgerDe(Execucao execucao) =>
            ledgers.TryGetValue(execucao.Id, out var ledger) ? ledger : ledgers[execucao.Id] = [];

        public Execucao ExecucaoDa(IssueDaEsteira issue) => execucoes.Single(e => e.Id == issue.IdExecucao);

        private Execucao NovaExecucao()
        {
            var execucao = new Execucao(numero++, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, Inicio);
            execucoes.Add(execucao);
            if (execucoes.Count == 1)
            {
                execucao.Iniciar(Inicio);
                execucao.Concluir(Inicio);
            }
            return execucao;
        }

        // A vez da correção, como a esteira a cria: outra execução, com o vínculo nascido na PR. aguardandoClaim: o roteiro ainda espera a
        // retomada (o claim review → in-progress); sem ele, a vez já passou dessa fase (Retomar grava o claim executado).
        public IssueDaEsteira Correcao(DateTimeOffset quando, bool aguardandoClaim = false, long? revisao = null)
        {
            _ = Operacao;
            var execucao = NovaExecucao();
            if (revisao is { } id) RevisaoDaVez[execucao.Id] = id;
            var vez = new IssueDaEsteira(Operacao, execucao, 7, quando, 1 + Vinculos.Where(v => v.IdAutorizacao == Operacao.Id).Max(v => v.Tentativa));
            vez.RegistrarPullRequest(12, quando);
            Vinculos.Add(vez);
            if (aguardandoClaim) AguardandoClaim.Add(execucao.Id);
            return vez;
        }

        // A retomada da vez executada: a Issue saiu de status:review para status:in-progress.
        public AprovacaoDeAcao Retomar(IssueDaEsteira vez) => Gravar(vez, CatalogoDeAcoes.ReivindicarIssue,
            new() { ["issue"] = "7", ["remover"] = "status:review", ["adicionar"] = "status:in-progress", ["base_sha"] = HeadDaPr });

        // O encaminhamento da vez executado: a Issue voltou a status:review.
        public AprovacaoDeAcao Encaminhar(IssueDaEsteira vez) => Gravar(vez, CatalogoDeAcoes.EncaminharParaRevisao,
            new() { ["issue"] = "7", ["pull_request"] = "12", ["head"] = HeadDaPr, ["remover"] = "status:in-progress", ["adicionar"] = "status:review" });

        private AprovacaoDeAcao Gravar(IssueDaEsteira vez, DefinicaoDeAcao acao, Dictionary<string, string> parametros)
        {
            var execucao = ExecucaoDa(vez);
            var executada = Executada(execucao, acao, parametros);
            LedgerDe(execucao).Add(executada);
            return executada;
        }

        // A última correção publicou commit na PR (o avanço da branch executado no ledger dela).
        public void Publicar(string commit)
        {
            _ = Operacao;
            var vez = Vinculos.Last();
            var execucao = ExecucaoDa(vez);
            var anterior = HeadDaPr;
            LedgerDe(execucao).Add(Executada(execucao, CatalogoDeAcoes.AtualizarBranch,
                new() { ["branch"] = Branch, ["head"] = anterior, ["commit"] = commit, ["issue"] = "7", ["pull_request"] = "12" }));
            HeadDaPr = commit;
        }

        // Outra Issue do dono, entregue na PR pr antes da #7.
        public void OutraEntregue(int issue, int pr)
        {
            var execucao = NovaExecucao();
            var vez = new IssueDaEsteira(Operacao, execucao, issue, Inicio.AddMinutes(-issue));
            vez.RegistrarPullRequest(pr, Inicio.AddMinutes(-issue));
            vez.Entregar(Inicio.AddMinutes(-issue));
            Vinculos.Add(vez);
        }

        // Outra Issue em andamento, ocupando uma vaga.
        public void Ocupar(int issue)
        {
            var execucao = NovaExecucao();
            Vinculos.Add(new IssueDaEsteira(Operacao, execucao, issue, Inicio.AddMinutes(1)));
        }

        public void NovaCandidata(int issue, string prioridade, DateTimeOffset? prontaDesde = null) =>
            novas.Add((issue, prioridade, prontaDesde ?? Inicio));

        private static readonly RepositorioDeCodigo Repositorio =
            new RepositorioDeCodigo(Alias, "dono/app", null, new ConexaoDeCodigo("dante", "secret://host/DANTE_GITHUB_APP_DANTE")).Confirmado(99);

        private CandidataDaEsteiraDto Candidata((int Numero, string Prioridade, DateTimeOffset ProntaDesde) nova) => new()
        {
            Identidade = new IdentidadeDaCandidata(Repositorio, nova.Numero, 1000 + nova.Numero, Inicio, "main", Base, 1, Politica.Hash),
            Titulo = $"Issue {nova.Numero}", UrlOficial = new Uri($"https://github.com/dono/app/issues/{nova.Numero}"),
            Labels = [PoliticaDaEsteira.LabelPronta, nova.Prioridade], ProntaDesde = nova.ProntaDesde
        };

        public EsteiraAppService Servico => new(
            Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name == nameof(IAutorizacaoPreviaRepository.ObterPorIdAsync)
                ? Task.FromResult<AutorizacaoPrevia?>(Operacao) : throw new NotSupportedException(m.Name)).Servico,
            Issues,
            Falso<IExecucaoRepository>.Criar((m, argumentos) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult(execucoes.SingleOrDefault(e => e.Id == (Guid)argumentos[0]!)) : throw new NotSupportedException(m.Name)).Servico,
            Aprovacoes,
            Falso<IFilaDeTrabalho>.Criar((m, argumentos) => m.Name switch
            {
                "get_Agora" => Agora,
                nameof(IFilaDeTrabalho.ListarAtivosAsync) => Task.FromResult<IReadOnlyList<TrabalhoDaFila>>(
                    ((IEnumerable<Guid>)argumentos[0]!).Where(AguardandoClaim.Contains).Select(id => new TrabalhoDaFila(
                        TipoDeTrabalho.AvancarExecucao, $"claim:{id:N}", Inicio, id, disponivelEm: DateTimeOffset.MaxValue)).ToArray()),
                _ => throw new NotSupportedException(m.Name)
            }).Servico,
            Nenhum<IReservaDeWorktreeRepository>(),
            Falso<IRoteirosAppService>.Criar((m, argumentos) => m.Name switch
            {
                nameof(IRoteirosAppService.ObterAsync) => Task.FromResult<RoteiroDaExecucaoDto?>(new RoteiroDaExecucaoDto
                {
                    IdExecucao = (Guid)argumentos[0]!, Codigo = execucoes.Single(e => e.Id == (Guid)argumentos[0]!).Codigo, NomeDoGrupo = "eng",
                    Estado = execucoes.Single(e => e.Id == (Guid)argumentos[0]!).Estado,
                    ObjetivoRedigido = "Resolva a Issue #7 de dono/app: fila",
                    Passos = [new(TipoDePassoDoRoteiro.Implementar), new(TipoDePassoDoRoteiro.Revisar), new(TipoDePassoDoRoteiro.Corrigir),
                        new(TipoDePassoDoRoteiro.AprovacaoHumana)],
                    RodadasDeRevisaoMaximas = 2,
                    Pedidos = Gates.TryGetValue((Guid)argumentos[0]!, out var gate) ? [gate] : []
                }),
                nameof(IRoteirosAppService.ObterRecuperacaoAsync) => Task.FromResult(Recuperacao),
                nameof(IRoteirosAppService.RecuperarAsync) => Recuperar(),
                nameof(IRoteirosAppService.ObterValidacaoAsync) => Task.FromResult(Validacoes.TryGetValue((Guid)argumentos[0]!, out var situacao)
                    ? new ValidacaoRegistradaDto(situacao, (string)argumentos[1]!, "build", 1, null, Inicio) : null),
                nameof(IRoteirosAppService.DecidirAsync) => Decidir((string)argumentos[1]!, (DecisaoHumanaDto)argumentos[2]!),
                _ => throw new NotSupportedException(m.Name)
            }).Servico,
            Falso<ICadastroDeGruposAppService>.Criar((m, _) => m.Name == nameof(ICadastroDeGruposAppService.ResolverParaExecucaoAsync)
                ? Task.FromResult(new ResolucaoDeGrupoDto { Nome = "eng", Versao = new VersaoDoGrupoDto { HashDaConfiguracao = HashDoGrupo } })
                : throw new NotSupportedException(m.Name)).Servico,
            Falso<ISelecaoDeCandidatasAppService>.Criar((m, _) => Task.FromResult(new SelecaoDeCandidatasDto
            {
                Alias = Alias, Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = Inicio, Candidatas = novas.Select(Candidata).ToArray()
            })).Servico,
            Falso<IPlanoDaEsteiraAppService>.Criar((m, argumentos) => m.Name == nameof(IPlanoDaEsteiraAppService.PlanejarCorrecaoAsync)
                ? Task.FromResult(PlanejarCorrecao((PedidoDoPlanoDaEsteiraDto)argumentos[0]!)) : Task.FromResult(new PlanoDaEsteiraDto
            {
                Pedido = (PedidoDoPlanoDaEsteiraDto)argumentos[0]!, ObtidoEm = Inicio, Situacao = SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana,
                Selecao = new SelecaoDeCandidatasDto { Alias = Alias, Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = Inicio },
                HashDoGrupo = HashDoGrupo, HashDaIdentidade = new string('1', 64)
            })).Servico,
            Falso<IPoliticasDaEsteira>.Criar((_, _) => Politica).Servico,
            Falso<IProvedorDeCodigo>.Criar((m, argumentos) => m.Name == nameof(IProvedorDeCodigo.ObterIssueAsync)
                ? Task.FromResult(new IssueDeCodigoDto(Repositorio, (int)argumentos[1]!, 1000 + (int)argumentos[1]!, false, EstadoDoItemDeCodigo.Aberto,
                    $"Issue {argumentos[1]}", "Faça.", [PoliticaDaEsteira.LabelPronta], new UsuarioDeCodigoDto(Pessoa, "dono", true), Inicio,
                    new Uri($"https://github.com/dono/app/issues/{argumentos[1]}")))
                : throw new NotSupportedException(m.Name)).Servico,
            Mutacoes.Servico,
            Entregas.Servico,
            Nenhum<IAprovacoesDeAcaoAppService>(),
            Nenhum<IConsumidorDeAcoesAprovadas>(),
            Falso<ILiberacaoDoRoteiroAppService>.Criar((m, argumentos) =>
            {
                if (m.Name != nameof(ILiberacaoDoRoteiroAppService.LiberarAsync)) throw new NotSupportedException(m.Name);
                var execucao = execucoes.Single(e => e.Codigo == (string)argumentos[1]!);
                AguardandoClaim.Remove(execucao.Id);
                Liberadas.Add(execucao.Codigo);
                return Task.FromResult<string?>(null);
            }).Servico,
            Falso<IUnitOfWorkDaOrquestracao>.Criar((_, _) => Task.CompletedTask).Servico,
            Falso<IValidacaoDoArtefato>.Criar((m, _) => m.Name == nameof(IValidacaoDoArtefato.Configurada) ? true : throw new NotSupportedException(m.Name)).Servico,
            disparos: ComDisparo ? Falso<IDisparosDeCi>.Criar((_, _) => new DisparoDeCi(Alias, "dante-ci.yml", "dante/")).Servico : null,
            sinaisDoCi: Sinais,
            controle: Falso<IControleDeExecucoesAppService>.Criar((m, argumentos) =>
            {
                if (m.Name != nameof(IControleDeExecucoesAppService.SolicitarCancelamentoAsync)) throw new NotSupportedException(m.Name);
                var execucao = execucoes.Single(e => e.Codigo == (string)argumentos[1]!);
                Cancelamentos.Add((execucao.Codigo, (string?)argumentos[2]));
                if (execucao.Terminal)
                    return Task.FromResult(new CancelamentoDeExecucaoDto(ResultadoDoCancelamento.JaEncerrada, execucao.Codigo, execucao.Estado));
                execucao.Cancelar($"Cancelada pelo dono: {argumentos[2]}", Inicio);
                return Task.FromResult(new CancelamentoDeExecucaoDto(ResultadoDoCancelamento.Cancelada, execucao.Codigo, execucao.Estado));
            }).Servico,
            eventos: ComLedgerDeEventos ? Falso<IEventoDeOrquestracaoRepository>.Criar((m, argumentos) =>
                m.Name == nameof(IEventoDeOrquestracaoRepository.AdicionarAsync) ? Gravado((EventoDeOrquestracao)argumentos[0]!)
                : m.Name == nameof(IEventoDeOrquestracaoRepository.ConsultarDoTipoAsync) &&
                  (TipoDeEventoDeOrquestracao)argumentos[1]! != TipoDeEventoDeOrquestracao.ExecucaoCriada
                    ? Task.FromResult<IReadOnlyList<EventoDeOrquestracao>>(Eventos.Where(e => e.Tipo == (TipoDeEventoDeOrquestracao)argumentos[1]! &&
                        ((IEnumerable<Guid>)argumentos[0]!).Contains(e.IdExecucao!.Value)).ToArray())
                : m.Name == nameof(IEventoDeOrquestracaoRepository.ConsultarDoTipoAsync) &&
                (TipoDeEventoDeOrquestracao)argumentos[1]! == TipoDeEventoDeOrquestracao.ExecucaoCriada
                    ? Task.FromResult<IReadOnlyList<EventoDeOrquestracao>>(((IEnumerable<Guid>)argumentos[0]!)
                        .Select(id => execucoes.Single(e => e.Id == id))
                        .Select(e => EventoDeOrquestracao.DaExecucao(e, TipoDeEventoDeOrquestracao.ExecucaoCriada,
                            RevisaoDaVez.TryGetValue(e.Id, out var revisao)
                                ? JsonSerializer.Serialize(new Dictionary<string, string> { ["tipo"] = "Roteiro", ["revisaoQueDevolveu"] = revisao.ToString() })
                                : JsonSerializer.Serialize(new Dictionary<string, string> { ["tipo"] = "Roteiro" }), Inicio)).ToArray())
                    : throw new NotSupportedException(m.Name)).Servico : null);

        private Task Gravado(EventoDeOrquestracao evento)
        {
            Eventos.Add(evento);
            return Task.CompletedTask;
        }

        private Task<string?> Recuperar()
        {
            Recuperacoes++;
            return Task.FromResult(ImpedimentoDaRecuperacao);
        }

        private Task<PedidoDeAcaoDto> EncaminharPeloPedido(Guid idExecucao)
        {
            Encaminhar(Vinculos.Single(v => v.IdExecucao == idExecucao));
            return Task.FromResult<PedidoDeAcaoDto>(null!);
        }

        private PlanoDaEsteiraDto PlanejarCorrecao(PedidoDoPlanoDaEsteiraDto pedido)
        {
            PedidosDeCorrecao.Add(pedido);
            return (PlanoDaCorrecao ?? new PlanoDaEsteiraDto
            {
                Pedido = pedido, ObtidoEm = Inicio, Situacao = SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana,
                Selecao = new SelecaoDeCandidatasDto { Alias = Alias, Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = Inicio },
                HashDoGrupo = HashDoGrupo, HashDaIdentidade = new string('1', 64), Implementador = "dev", Revisor = "rev"
            }) with { Pedido = pedido };
        }

        // A decisão pela autorização prévia no gate: aprovada, o roteiro conclui; com correção, a execução volta a trabalhar.
        private Task<ResultadoDaDecisaoDto> Decidir(string codigo, DecisaoHumanaDto decisao)
        {
            Decisoes.Add((codigo, decisao));
            var execucao = execucoes.Single(e => e.Codigo == codigo);
            Gates.Remove(execucao.Id);
            execucao.Retomar();
            execucao.Iniciar(Inicio);
            if (decisao.Tipo != TipoDeDecisaoHumana.Aprovar) return Task.FromResult(new ResultadoDaDecisaoDto(ResultadoDaDecisao.CorrecaoAgendada, codigo));
            execucao.Concluir(Inicio);
            return Task.FromResult(new ResultadoDaDecisaoDto(ResultadoDaDecisao.Aprovada, codigo));
        }

        // A execução da vez parou no gate: o revisor aprovou o resultado da rodada, com o hash.
        public void AbrirGate(IssueDaEsteira vez, int rodada, SituacaoDaValidacao? validacao)
        {
            var execucao = ExecucaoDa(vez);
            execucao.Iniciar(Inicio);
            execucao.AguardarAprovacao();
            Gates[execucao.Id] = new PedidoDeAprovacaoDto(Guid.NewGuid(), rodada, Hash, EstadoDoPedidoDeAprovacao.Pendente, null, null, null, Inicio);
            if (validacao is { } situacao) Validacoes[execucao.Id] = situacao;
        }

        private static T Nenhum<T>() where T : class => Falso<T>.Criar((m, _) => throw new NotSupportedException(m.Name)).Servico;
    }

    private static AprovacaoDeAcao Executada(Execucao execucao, DefinicaoDeAcao acao, Dictionary<string, string> parametros,
        string resultado = "ok")
    {
        var agora = DateTimeOffset.UtcNow;
        var payload = Payload(execucao, acao, parametros);
        var aprovacao = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, agora);
        aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, agora);
        aprovacao.IniciarExecucao(payload, agora);
        aprovacao.Concluir(resultado, agora);
        return aprovacao;
    }

    // Executada sem resposta do provedor: o efeito só vale com a confirmação dele (AD-144).
    private static AprovacaoDeAcao Incerta(Execucao execucao, DefinicaoDeAcao acao, Dictionary<string, string> parametros,
        DateTimeOffset quando)
    {
        var payload = Payload(execucao, acao, parametros);
        var aprovacao = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, quando);
        aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, quando);
        aprovacao.IniciarExecucao(payload, quando);
        aprovacao.MarcarIncerta("Push sem resposta.", null, quando);
        return aprovacao;
    }

    private static PayloadDaAcao Payload(Execucao execucao, DefinicaoDeAcao acao, Dictionary<string, string> parametros)
    {
        var capacidades = acao == CatalogoDeAcoes.EntregarArtefatoDoRoteiro
            ? EntregaDoArtefatoAppService.Capacidades
            : MutacoesDeCodigoAppService.Capacidades(acao);
        var completos = acao.Parametros.ToDictionary(p => p.Nome, p => parametros.GetValueOrDefault(p.Nome) ?? p.Tipo switch
        {
            TipoDeParametroDaAcao.HashSha256 => new string('e', 64),
            TipoDeParametroDaAcao.ShaDeCommit => H1,
            TipoDeParametroDaAcao.NomeDeBranch => p.Nome.Contains("base", StringComparison.Ordinal) ? "main" : Branch,
            TipoDeParametroDaAcao.Email => "dante@example.com",
            TipoDeParametroDaAcao.Inteiro => "1",
            TipoDeParametroDaAcao.ArquivoDeWorkflow => "dante-ci.yml",
            TipoDeParametroDaAcao.Json => "{}",
            _ => "x"
        });
        return PayloadDaAcao.Montar(acao, execucao.Id, null, Alias, capacidades, SolicitanteDaAcao.Dono(Canal, Dono),
            JsonSerializer.Serialize(completos));
    }
}
