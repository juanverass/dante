using System.Reflection;
using System.Text.Json;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Cli.Painel;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using EstadoDaExecucao = Dante.Domain.Execucoes.EstadoDaExecucao;

namespace Dante.Tests;

// #497 (AD-163): publicada a PR, a Issue vai à revisão humana na hora. O CI nunca segura a execução, a vaga nem a demanda; o estado
// dele é lido por um mecanismo determinístico só para mostrar. Sem banco: o ledger e os provedores são dublês.
public sealed class EntregaSemEsperarOCiTests
{
    private const string Canal = "telegram";
    private const long Dono = 1;
    private const string Alias = "@app";
    private const string Branch = "dante/e1";
    private static readonly string Head = new('c', 40);
    private static readonly string Outro = new('d', 40);

    [Fact]
    public void AEsteiraNaoDependeDoAcompanhamentoDoCi()
    {
        // Nenhuma leitura do CI é possível no caminho da entrega: o serviço da esteira nem a recebe.
        var dependencias = typeof(EsteiraAppService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToArray();
        Assert.DoesNotContain(typeof(IAcompanhamentoDeCiAppService), dependencias);
        Assert.DoesNotContain(typeof(IDiagnosticoDeCiAppService), dependencias);
        Assert.DoesNotContain("ConferirCi", Enum.GetNames<TipoDePassoDaEsteira>());
    }

    [Fact]
    public async Task ComOArtefatoAprovadoAbreAPrEncaminhaETerminaSemConsultarOCi()
    {
        var c = new Cenario();
        var pedido = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal((TipoDePassoDaEsteira.Agir, $"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida"), (pedido.Passo, pedido.Motivo));
        Assert.Equal(12, c.Issue.PullRequest);
        // Antes de encaminhar, o head da PR é lido no provedor de código, não no CI.
        Assert.Equal([nameof(IMutacoesDeCodigoAppService.LerEntregaAsync), nameof(IMutacoesDeCodigoAppService.SolicitarEncaminhamentoParaRevisaoAsync)],
            c.Mutacoes.Chamadas.Select(m => m.Metodo));

        c.Ledger.Add(Executada(c.Execucao, CatalogoDeAcoes.EncaminharParaRevisao, new() { ["head"] = Head, ["issue"] = "7", ["pull_request"] = "12" }));
        var entregue = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal((TipoDePassoDaEsteira.Entregar, "PR pronta para o seu merge"), (entregue.Passo, entregue.Motivo));
        // A vaga e a demanda ficam livres: a Issue não está mais em andamento nem parada à espera de alguém.
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, c.Issue.Estado);
        var depois = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal((TipoDePassoDaEsteira.Aguardar, "nada em andamento", false), (depois.Passo, depois.Motivo, depois.Mudou));
    }

    // O controle que a conferência do CI fazia continua: commit de outro autor na PR não vai à revisão pela esteira.
    [Fact]
    public async Task PrComCommitDeOutroAutorNaoEhEncaminhada()
    {
        var c = new Cenario { HeadLido = Outro };
        var parada = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal(TipoDePassoDaEsteira.ChamarPessoa, parada.Passo);
        Assert.Contains("commits que não são desta execução", c.Issue.Motivo);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo.StartsWith("Solicitar", StringComparison.Ordinal));
    }

    // #417 continua, sem esperar: o CI manual é disparado uma vez por head e a esteira segue, seja qual for o desfecho do disparo.
    [Theory]
    [InlineData(EstadoDaAprovacaoDeAcao.Executada)]
    [InlineData(EstadoDaAprovacaoDeAcao.Incerto)]
    [InlineData(EstadoDaAprovacaoDeAcao.Falhou)]
    public async Task OCiManualEhDisparadoUmaVezSemEsperarResultado(EstadoDaAprovacaoDeAcao desfecho)
    {
        var c = new Cenario { ComDisparo = true };
        var disparo = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal($"{CatalogoDeAcoes.DispararCi.Nome} pedida", disparo.Motivo);
        Assert.Contains(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync));

        c.Ledger.Add(Encerrada(c.Execucao, CatalogoDeAcoes.DispararCi, new() { ["head"] = Head, ["pull_request"] = "12" }, desfecho));
        c.Mutacoes.Chamadas.Clear();
        var encaminhamento = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", encaminhamento.Motivo);
        Assert.Null(encaminhamento.RepetirApos);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync));
    }

    // A recusa ao pedir o disparo (ex.: abertura antiga, aceita para encaminhar mas não para disparar) não para nem atrasa a Issue: a
    // mesma volta segue para o encaminhamento, e o disparo não é tentado de novo depois disso.
    [Fact]
    public async Task DisparoRecusadoNoPedidoSegueParaOEncaminhamentoSemRepetir()
    {
        var c = new Cenario { ComDisparo = true, RecusaDoDisparo = true, RegistrarPedidos = true };
        var primeira = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal(($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", (TimeSpan?)null), (primeira.Motivo, primeira.RepetirApos));
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, c.Issue.Estado);
        Assert.Equal([nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync), nameof(IMutacoesDeCodigoAppService.LerEntregaAsync),
            nameof(IMutacoesDeCodigoAppService.SolicitarEncaminhamentoParaRevisaoAsync)], c.Mutacoes.Chamadas.Select(m => m.Metodo));

        var segunda = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal(($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} executada", (TimeSpan?)null), (segunda.Motivo, segunda.RepetirApos));
        Assert.Single(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync));
    }

    // O avanço da branch de c1 para c2 ficou incerto e o provedor mostra c2: a cadeia se resolve antes de filtrar os disparos, e o disparo
    // que conta é o de c2. O pedido pendente de c2 é aprovado e executado uma vez, com ou sem disparo anterior em c1; sem pedido de c2, ele
    // é pedido uma vez. Depois, só o encaminhamento.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task DisparoNoHeadDeUmAvancoIncertoConfirmadoEhExecutadoUmaVez(bool disparoEmC1, bool pedidoEmC2)
    {
        var c = new Cenario { ComDisparo = true, RegistrarPedidos = true, HeadLido = Outro, EfeitoConfirmado = true };
        c.Ledger.Add(Encerrada(c.Execucao, CatalogoDeAcoes.AtualizarBranch,
            new() { ["branch"] = Branch, ["head"] = Head, ["commit"] = Outro, ["issue"] = "7", ["pull_request"] = "12" },
            EstadoDaAprovacaoDeAcao.Incerto));
        if (disparoEmC1)
            c.Ledger.Add(Executada(c.Execucao, CatalogoDeAcoes.DispararCi, new() { ["branch"] = Branch, ["head"] = Head, ["pull_request"] = "12" }));
        if (pedidoEmC2)
            c.Ledger.Add(Pendente(c.Execucao, CatalogoDeAcoes.DispararCi, new() { ["branch"] = Branch, ["head"] = Outro, ["pull_request"] = "12" }));

        var primeira = await c.Servico.AvancarAsync(c.Issue.Id);
        if (pedidoEmC2)
        {
            Assert.Equal($"{CatalogoDeAcoes.DispararCi.Nome} executada", primeira.Motivo);
            var pedido = c.Ledger.Single(a => a.Acao == CatalogoDeAcoes.DispararCi.Nome && PayloadDaAcao.Parametro(a.Payload, "head") == Outro);
            Assert.Equal(pedido.Id, (Guid)Assert.Single(c.Consumidor.Chamadas).Argumentos[1]!);
            Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync));
            // O consumidor cumpriu o pedido: o ledger o registra executado.
            c.Ledger.Remove(pedido);
            c.Ledger.Add(Executada(c.Execucao, CatalogoDeAcoes.DispararCi, new() { ["branch"] = Branch, ["head"] = Outro, ["pull_request"] = "12" }));
        }
        else
        {
            Assert.Equal($"{CatalogoDeAcoes.DispararCi.Nome} pedida", primeira.Motivo);
            Assert.Single(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync));
            Assert.Empty(c.Consumidor.Chamadas);
            var pedido = c.Ledger.Single(a => a.Acao == CatalogoDeAcoes.DispararCi.Nome && PayloadDaAcao.Parametro(a.Payload, "head") == Outro);
            c.Ledger.Remove(pedido);
            c.Ledger.Add(Executada(c.Execucao, CatalogoDeAcoes.DispararCi, new() { ["branch"] = Branch, ["head"] = Outro, ["pull_request"] = "12" }));
        }

        c.Mutacoes.Chamadas.Clear();
        c.Consumidor.Chamadas.Clear();
        var encaminhamento = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal(($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", EstadoDaIssueDaEsteira.EmAndamento),
            (encaminhamento.Motivo, c.Issue.Estado));
        Assert.Empty(c.Consumidor.Chamadas);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync));
        Assert.Equal(Outro, PayloadDaAcao.Parametro(
            c.Ledger.Single(a => a.Acao == CatalogoDeAcoes.EncaminharParaRevisao.Nome).Payload, "head"));
    }

    // O pedido de disparo já gravado que o consumidor não executa (falhou, incerto, revogado, payload mudou, outra tentativa venceu) ou que
    // a autorização não aprova: a mesma volta segue para o encaminhamento, sem esperar um minuto, e o disparo não volta.
    [Theory]
    [InlineData(ResultadoDaExecucaoDeAcao.Falhou, DesfechoDaDecisaoDeAcao.Aprovada)]
    [InlineData(ResultadoDaExecucaoDeAcao.Incerta, DesfechoDaDecisaoDeAcao.Aprovada)]
    [InlineData(ResultadoDaExecucaoDeAcao.Revogada, DesfechoDaDecisaoDeAcao.Aprovada)]
    [InlineData(ResultadoDaExecucaoDeAcao.PayloadAlterado, DesfechoDaDecisaoDeAcao.Aprovada)]
    [InlineData(ResultadoDaExecucaoDeAcao.JaIniciada, DesfechoDaDecisaoDeAcao.Aprovada)]
    [InlineData(ResultadoDaExecucaoDeAcao.Executada, DesfechoDaDecisaoDeAcao.Recusada)]
    [InlineData(ResultadoDaExecucaoDeAcao.Executada, DesfechoDaDecisaoDeAcao.Cancelada)]
    public async Task DisparoSemEfeitoNoConsumidorSegueNaMesmaVolta(ResultadoDaExecucaoDeAcao desfecho, DesfechoDaDecisaoDeAcao aprovacao)
    {
        var c = new Cenario { ComDisparo = true, RegistrarPedidos = true, DesfechoDoDisparo = desfecho, Aprovacao = aprovacao };
        c.Ledger.Add(Pendente(c.Execucao, CatalogoDeAcoes.DispararCi, new() { ["head"] = Head, ["pull_request"] = "12" }));
        var avanco = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal(($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", (TimeSpan?)null, EstadoDaIssueDaEsteira.EmAndamento),
            (avanco.Motivo, avanco.RepetirApos, c.Issue.Estado));
        Assert.Single(c.Gateway.Chamadas);
        Assert.Equal(aprovacao == DesfechoDaDecisaoDeAcao.Aprovada ? 1 : 0, c.Consumidor.Chamadas.Count);

        // Na volta seguinte, só o encaminhamento: o pedido de disparo que sobrou não é aprovado nem executado de novo.
        c.Gateway.Chamadas.Clear();
        c.Consumidor.Chamadas.Clear();
        c.Aprovacao = DesfechoDaDecisaoDeAcao.Aprovada;
        Assert.Equal($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} executada", (await c.Servico.AvancarAsync(c.Issue.Id)).Motivo);
        var encaminhamento = c.Ledger.Single(a => a.Acao == CatalogoDeAcoes.EncaminharParaRevisao.Nome).Id;
        Assert.Equal(encaminhamento, (Guid)Assert.Single(c.Consumidor.Chamadas).Argumentos[1]!);
        Assert.Equal(encaminhamento, (Guid)Assert.Single(c.Gateway.Chamadas).Argumentos[0]!);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo == nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync));
    }

    // O encaminhamento já pedido (pendente ou aprovado) também confere o head: um commit de outro autor que chegou depois do pedido, ou um
    // pedido preso a outro head, não vai à revisão em nome da execução.
    [Theory]
    [InlineData(EstadoDaAprovacaoDeAcao.Pendente, false)]
    [InlineData(EstadoDaAprovacaoDeAcao.Aprovada, false)]
    [InlineData(EstadoDaAprovacaoDeAcao.Pendente, true)]
    [InlineData(EstadoDaAprovacaoDeAcao.Aprovada, true)]
    public async Task EncaminhamentoPedidoSoSegueNoHeadPublicado(EstadoDaAprovacaoDeAcao estado, bool pedidoDeOutroHead)
    {
        // Pedido de outro head com a PR no head publicado; ou pedido no head publicado com a PR trocada depois dele.
        var c = new Cenario { HeadLido = pedidoDeOutroHead ? Head : Outro };
        var parametros = new Dictionary<string, string> { ["head"] = pedidoDeOutroHead ? Outro : Head, ["issue"] = "7", ["pull_request"] = "12" };
        c.Ledger.Add(estado == EstadoDaAprovacaoDeAcao.Pendente ? Pendente(c.Execucao, CatalogoDeAcoes.EncaminharParaRevisao, parametros)
            : Encerrada(c.Execucao, CatalogoDeAcoes.EncaminharParaRevisao, parametros, EstadoDaAprovacaoDeAcao.Aprovada));
        var parada = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal((TipoDePassoDaEsteira.ChamarPessoa, EstadoDaIssueDaEsteira.AguardandoPessoa), (parada.Passo, c.Issue.Estado));
        Assert.Contains(pedidoDeOutroHead ? "não é do commit que esta execução publicou" : "commits que não são desta execução", c.Issue.Motivo);
        Assert.Empty(c.Gateway.Chamadas);
        Assert.Empty(c.Consumidor.Chamadas);
    }

    // Sem a leitura prévia da PR, a decisão não é tomada por ela: o pedido relê a PR no provedor e só sai no head publicado (a recusa
    // de outro head no pedido é coberta pelo teste do serviço de mutações). Nada para nem chama o dono.
    [Fact]
    public async Task SemLeituraPreviaDaPrOPedidoConfereOHead()
    {
        var c = new Cenario { FalhaNaLeituraDaPr = true };
        var avanco = await c.Servico.AvancarAsync(c.Issue.Id);
        Assert.Equal(($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", EstadoDaIssueDaEsteira.EmAndamento), (avanco.Motivo, c.Issue.Estado));
        Assert.Equal(nameof(IMutacoesDeCodigoAppService.SolicitarEncaminhamentoParaRevisaoAsync), c.Mutacoes.Chamadas[^1].Metodo);
    }

    // O head publicado vem só da cadeia desta execução: o head gravado num encaminhamento não o torna publicado, nem para mostrar o CI.
    [Fact]
    public async Task OHeadDeUmEncaminhamentoNaoContaComoPublicado()
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        c.Ledger.Add(Executada(c.Execucao, CatalogoDeAcoes.EncaminharParaRevisao, new() { ["head"] = Outro, ["issue"] = "7", ["pull_request"] = "12" }));
        Assert.Equal(Head, CadeiaDePublicacao.HeadDaPr(c.Ledger));
        var sinais = new SinaisDoCiDasPrs();
        await c.Leitura(new CiLido { Estado = EstadoDoCheckDeCi.Falha, Head = Outro }, sinais).LerAsync();
        Assert.Equal(SinalDoCi.Indisponivel, sinais.Obter(Alias, 12)!.Sinal);
        // O avanço da branch pela própria execução é publicado.
        c.Ledger.Add(Executada(c.Execucao, CatalogoDeAcoes.AtualizarBranch,
            new() { ["branch"] = Branch, ["head"] = Head, ["commit"] = Outro, ["issue"] = "7", ["pull_request"] = "12" }));
        Assert.Equal(Outro, CadeiaDePublicacao.HeadDaPr(c.Ledger));
    }

    // #417 com a #497: nem o estado do CI no head nem o tempo desde a abertura condicionam o disparo autorizado ou o encaminhamento. Os
    // casos são os da regra antiga (só disparava sem execução no head, depois da vez de um CI automático e antes do fim da espera).
    [Theory]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, true, 5)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, true, 1)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, true, 240)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, false, 5)]
    [InlineData(EstadoDoCheckDeCi.NaFila, true, 5)]
    [InlineData(EstadoDoCheckDeCi.EmAndamento, true, 5)]
    [InlineData(EstadoDoCheckDeCi.Indisponivel, true, 5)]
    [InlineData(EstadoDoCheckDeCi.SemPermissao, true, 5)]
    [InlineData(EstadoDoCheckDeCi.SemWorkflowConfigurado, true, 5)]
    [InlineData(EstadoDoCheckDeCi.Falha, true, 5)]
    public async Task OEstadoEOTempoDoCiNaoCondicionamODisparoNemOEncaminhamento(EstadoDoCheckDeCi estado, bool declarado, int minutos)
    {
        var c = new Cenario { ComDisparo = declarado, RegistrarPedidos = true, Depois = TimeSpan.FromMinutes(minutos) };
        // O host lê o CI (só para mostrar) e a esteira avança na mesma hora, sem nada dessa leitura.
        var sinais = new SinaisDoCiDasPrs();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        await c.Leitura(new CiLido { Estado = estado }, sinais).LerAsync();
        Assert.Equal(ClassificacaoDoCi.De(estado, false), sinais.Obter(Alias, 12)!.Sinal);

        var passos = new List<string>();
        for (var i = 0; i < 6 && c.Issue.Estado == EstadoDaIssueDaEsteira.EmAndamento; i++)
        {
            var avanco = await c.Servico.AvancarAsync(c.Issue.Id);
            Assert.Null(avanco.RepetirApos);
            passos.Add(avanco.Motivo);
            // O consumidor executou o pedido: o ledger o registra como o gateway faria.
            if (avanco.Motivo.EndsWith(" executada", StringComparison.Ordinal))
            {
                var nome = avanco.Motivo[..^" executada".Length];
                var pedido = c.Ledger.Last(a => a.Acao == nome);
                c.Ledger.Remove(pedido);
                c.Ledger.Add(Executada(c.Execucao, nome == CatalogoDeAcoes.DispararCi.Nome ? CatalogoDeAcoes.DispararCi : CatalogoDeAcoes.EncaminharParaRevisao,
                    new() { ["head"] = Head, ["issue"] = "7", ["pull_request"] = "12" }));
            }
        }
        var disparo = CatalogoDeAcoes.DispararCi.Nome;
        var encaminhar = CatalogoDeAcoes.EncaminharParaRevisao.Nome;
        Assert.Equal(declarado ? [$"{disparo} pedida", $"{disparo} executada", $"{encaminhar} pedida", $"{encaminhar} executada", "PR pronta para o seu merge"]
            : [$"{encaminhar} pedida", $"{encaminhar} executada", "PR pronta para o seu merge"], passos);
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, c.Issue.Estado);
    }

    // As paradas de antes desta regra (E57, E60): cada motivo de CI vira entregue com a Issue em status:review, e repetida não age de novo.
    [Theory]
    [InlineData("nenhum CI começou na PR #12; dispare-o e retome")]
    [InlineData("CI da PR #12: Falha")]
    [InlineData("CI da PR #12: Cancelado")]
    [InlineData("o CI da PR #12 não terminou")]
    [InlineData("github.disparar_ci com efeito incerto; nada é repetido")]
    public async Task ParadaAntigaPorCausaDoCiViraEntregueUmaVez(string motivo)
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.AguardarPessoa(motivo, DateTimeOffset.UtcNow);

        await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        Assert.Equal(EstadoDaIssueDaEsteira.EmAndamento, c.Issue.Estado);
        Assert.Equal($"{CatalogoDeAcoes.EncaminharParaRevisao.Nome} pedida", (await c.Servico.AvancarAsync(c.Issue.Id)).Motivo);
        c.Ledger.Add(Executada(c.Execucao, CatalogoDeAcoes.EncaminharParaRevisao, new() { ["head"] = Head, ["issue"] = "7", ["pull_request"] = "12" }));
        Assert.Equal(TipoDePassoDaEsteira.Entregar, (await c.Servico.AvancarAsync(c.Issue.Id)).Passo);
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, c.Issue.Estado);

        c.Mutacoes.Chamadas.Clear();
        await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, c.Issue.Estado);
        Assert.Empty(c.Mutacoes.Chamadas);
        Assert.Equal(1, c.Ledger.Count(a => a.Acao == CatalogoDeAcoes.EncaminharParaRevisao.Nome));
    }

    // PR mesclada ou Issue fechada como concluída encerra a espera como entregue, qualquer que seja o motivo, sem ação do dono, e a Issue
    // sai das paradas à espera de uma pessoa.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, EstadoDoItemDeCodigo.Aberto, "CI da PR #12: Falha")]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, EstadoDoItemDeCodigo.Concluido, "a PR #12 tem commits que não são desta execução")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, EstadoDoItemDeCodigo.Concluido, "nenhum CI começou na PR #12; dispare-o e retome")]
    [InlineData(EstadoDoPullRequestDeCodigo.Fechado, EstadoDoItemDeCodigo.Concluido, "build ou testes reprovados")]
    public async Task PrMescladaOuIssueConcluidaEncerraAEsperaComoEntregue(EstadoDoPullRequestDeCodigo pr, EstadoDoItemDeCodigo issue,
        string motivo)
    {
        var c = new Cenario { EstadoDaPr = pr, EstadoDaIssue = issue };
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.AguardarPessoa(motivo, DateTimeOffset.UtcNow);
        await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, c.Issue.Estado);
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo.StartsWith("Solicitar", StringComparison.Ordinal));
        var lida = new SelecaoDeCandidatasDto { Alias = Alias, Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = DateTimeOffset.UtcNow, Excluidas = [] };
        Assert.DoesNotContain("paradas à espera de uma pessoa",
            ExplicacaoDaSelecao.SemCandidata(c.Operacao, [c.Issue], new HashSet<int>(), lida));
    }

    // A leitura não age sobre PR fechada, de fork, Issue fechada sem conclusão, nem sobre parada que não é do CI.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCodigo.Fechado, false, EstadoDoItemDeCodigo.Aberto, "CI da PR #12: Falha")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, true, EstadoDoItemDeCodigo.Aberto, "CI da PR #12: Falha")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, false, EstadoDoItemDeCodigo.FechadoSemConclusao, "CI da PR #12: Falha")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, false, EstadoDoItemDeCodigo.Aberto, "build ou testes reprovados")]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, false, EstadoDoItemDeCodigo.Aberto, "a PR #12 tem commits que não são desta execução")]
    public async Task OQueNaoEhDoCiOuNaoEstaAbertoContinuaComODono(EstadoDoPullRequestDeCodigo pr, bool deFork, EstadoDoItemDeCodigo issue,
        string motivo)
    {
        var c = new Cenario { EstadoDaPr = pr, DeFork = deFork, EstadoDaIssue = issue };
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.AguardarPessoa(motivo, DateTimeOffset.UtcNow);
        await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        Assert.Equal((EstadoDaIssueDaEsteira.AguardandoPessoa, motivo), (c.Issue.Estado, c.Issue.Motivo));
        Assert.DoesNotContain(c.Mutacoes.Chamadas, m => m.Metodo.StartsWith("Solicitar", StringComparison.Ordinal));
    }

    // Dois donos no mesmo projeto: a permanente de um nunca lê nem toca as paradas do outro, mesmo com a autorização dele revogada (a
    // retomada sob a revogada trocaria o motivo por falta de autorização) e mesmo com a PR dele mesclada. Vale também para as canceladas.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, "CI da PR #13: Falha", false)]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, "CI da PR #13: Falha", false)]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, "build ou testes reprovados", false)]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, "CI da PR #13: Falha", true)]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, "CI da PR #13: Falha", true)]
    public async Task AsParadasDeOutroDonoNoMesmoProjetoFicamComEle(EstadoDoPullRequestDeCodigo pr, string motivo, bool revogada)
    {
        var c = new Cenario { EstadoDaPr = pr, EstadoDaIssue = EstadoDoItemDeCodigo.Concluido };
        var (alheia, execucao, issue) = Outra(2, 8, revogada);
        issue.RegistrarPullRequest(13, DateTimeOffset.UtcNow);
        issue.AguardarPessoa(motivo, DateTimeOffset.UtcNow);
        var cancelada = Outra(2, 9, revogada, cancelada: true);
        cancelada.Issue.AguardarPessoa("CI da PR #14: Falha", DateTimeOffset.UtcNow);
        c.Outras.AddRange([(alheia, execucao, issue), cancelada]);

        for (var volta = 0; volta < 2; volta++)
        {
            await c.Servico.EncerrarCanceladasAsync(c.Operacao.Id);
            await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        }
        Assert.Equal((EstadoDaIssueDaEsteira.AguardandoPessoa, motivo, (int?)13), (issue.Estado, issue.Motivo, issue.PullRequest));
        Assert.Equal((EstadoDaIssueDaEsteira.AguardandoPessoa, "CI da PR #14: Falha"), (cancelada.Issue.Estado, cancelada.Issue.Motivo));
        // Filtradas antes da leitura: nenhuma consulta ao provedor sobre as Issues do outro dono.
        Assert.Empty(c.Mutacoes.Chamadas);
    }

    // A órfã do mesmo dono (autorização revogada) é dele: PR mesclada a encerra como entregue. Parada pelo CI com a PR aberta não volta
    // sob a autorização revogada (ficaria sem autorização); espera a autorização que a receber.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, EstadoDaIssueDaEsteira.Entregue)]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, EstadoDaIssueDaEsteira.AguardandoPessoa)]
    public async Task AOrfaDoMesmoDonoSoEncerraPeloMerge(EstadoDoPullRequestDeCodigo pr, EstadoDaIssueDaEsteira esperado)
    {
        var c = new Cenario { EstadoDaPr = pr };
        var orfa = Outra(Dono, 8, revogada: true);
        orfa.Issue.RegistrarPullRequest(13, DateTimeOffset.UtcNow);
        orfa.Issue.AguardarPessoa("CI da PR #13: Falha", DateTimeOffset.UtcNow);
        c.Outras.Add(orfa);
        await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        Assert.Equal(esperado, orfa.Issue.Estado);
        Assert.Equal(8, Assert.Single(c.Mutacoes.Chamadas).Argumentos[1]);
    }

    private static (AutorizacaoPrevia Autorizacao, Execucao Execucao, IssueDaEsteira Issue) Outra(long dono, int numero, bool revogada,
        bool cancelada = false)
    {
        var agora = DateTimeOffset.UtcNow;
        var autorizacao = AutorizacaoPrevia.Permanente(Alias, Canal, dono, new string('a', 64), [new GrupoAutorizado("eng", new string('b', 64))],
            AutorizacaoPrevia.AcoesAutorizaveis, 4, 3, agora);
        autorizacao.Confirmar(Canal, dono, autorizacao.Hash, agora);
        var execucao = new Execucao(numero, TipoDeExecucao.Avulsa, Canal, dono, "{}", null, agora);
        execucao.Iniciar(agora);
        if (cancelada) execucao.Cancelar(null, agora);
        else execucao.Concluir(agora);
        var issue = new IssueDaEsteira(autorizacao, execucao, numero, agora);
        if (revogada) autorizacao.Revogar(Canal, dono, null, agora);
        return (autorizacao, execucao, issue);
    }

    // A Issue fechada como concluída encerra a espera mesmo que a execução tenha parado antes de abrir a PR.
    [Fact]
    public async Task IssueConcluidaSemPrEncerraAEspera()
    {
        var c = new Cenario { EstadoDaIssue = EstadoDoItemDeCodigo.Concluido };
        c.Ledger.RemoveAll(a => a.Acao == CatalogoDeAcoes.AbrirPullRequest.Nome);
        c.Issue.AguardarPessoa("build ou testes reprovados", DateTimeOffset.UtcNow);
        await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        Assert.Equal((EstadoDaIssueDaEsteira.Entregue, (int?)null), (c.Issue.Estado, c.Issue.PullRequest));
        Assert.Null(Assert.Single(c.Mutacoes.Chamadas).Argumentos[2]);
    }

    // Cada condição basta sozinha: a PR mesclada sem a leitura da Issue, e a Issue concluída sem a leitura da PR.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCodigo.Mesclado, EstadoDoItemDeCodigo.Aberto, false, true)]
    [InlineData(EstadoDoPullRequestDeCodigo.Aberto, EstadoDoItemDeCodigo.Concluido, true, false)]
    public async Task UmaLeituraConclusivaBastaParaEncerrarAEspera(EstadoDoPullRequestDeCodigo pr, EstadoDoItemDeCodigo issue,
        bool semPr, bool semIssue)
    {
        var c = new Cenario { EstadoDaPr = pr, EstadoDaIssue = issue, FalhaNaLeituraDaPr = semPr, FalhaNaLeituraDaIssue = semIssue };
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.AguardarPessoa("CI da PR #12: Falha", DateTimeOffset.UtcNow);
        await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, c.Issue.Estado);
    }

    // A parada pelo CI só volta à revisão com as duas leituras: sem uma delas, nada muda.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ParadaPeloCiSemAsDuasLeiturasNaoMuda(bool semPr, bool semIssue)
    {
        var c = new Cenario { FalhaNaLeituraDaPr = semPr, FalhaNaLeituraDaIssue = semIssue };
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.AguardarPessoa("CI da PR #12: Falha", DateTimeOffset.UtcNow);
        await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        Assert.Equal(EstadoDaIssueDaEsteira.AguardandoPessoa, c.Issue.Estado);
    }

    [Fact]
    public async Task SemLeituraDoProvedorNadaMuda()
    {
        var c = new Cenario { FalhaNaLeitura = true };
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.AguardarPessoa("CI da PR #12: Falha", DateTimeOffset.UtcNow);
        await c.Servico.EncerrarEsperasAsync(c.Operacao.Id);
        Assert.Equal(EstadoDaIssueDaEsteira.AguardandoPessoa, c.Issue.Estado);
    }

    // CI vermelho, cancelado, na fila sem job (fantasma) ou que nem começou: só um sinal; nenhum deles é fato da decisão.
    [Theory]
    [InlineData(EstadoDoCheckDeCi.Sucesso, true, SinalDoCi.Verde)]
    [InlineData(EstadoDoCheckDeCi.Sucesso, false, SinalDoCi.Pendente)]
    [InlineData(EstadoDoCheckDeCi.Falha, true, SinalDoCi.Vermelho)]
    [InlineData(EstadoDoCheckDeCi.Cancelado, true, SinalDoCi.Vermelho)]
    [InlineData(EstadoDoCheckDeCi.Expirado, true, SinalDoCi.Vermelho)]
    [InlineData(EstadoDoCheckDeCi.NaFila, false, SinalDoCi.Pendente)]
    [InlineData(EstadoDoCheckDeCi.AguardandoRunner, false, SinalDoCi.Pendente)]
    [InlineData(EstadoDoCheckDeCi.EmAndamento, false, SinalDoCi.Pendente)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, false, SinalDoCi.NaoComecou)]
    [InlineData(EstadoDoCheckDeCi.SemWorkflowConfigurado, false, SinalDoCi.NaoComecou)]
    [InlineData(null, false, SinalDoCi.NaoComecou)]
    [InlineData(EstadoDoCheckDeCi.Indisponivel, false, SinalDoCi.Indisponivel)]
    [InlineData(EstadoDoCheckDeCi.SemPermissao, false, SinalDoCi.Indisponivel)]
    public void OEstadoDoCiViraUmSinal(EstadoDoCheckDeCi? estado, bool completo, SinalDoCi esperado)
    {
        Assert.Equal(esperado, ClassificacaoDoCi.De(estado, completo));
        Assert.DoesNotContain(typeof(FatosDaEsteira).GetProperties(), p => p.Name.StartsWith("CiAprovado", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(EstadoDoCheckDeCi.Falha, SinalDoCi.Vermelho)]
    [InlineData(EstadoDoCheckDeCi.Cancelado, SinalDoCi.Vermelho)]
    [InlineData(EstadoDoCheckDeCi.NaFila, SinalDoCi.Pendente)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, SinalDoCi.NaoComecou)]
    [InlineData(EstadoDoCheckDeCi.Sucesso, SinalDoCi.Verde)]
    public async Task ALeituraPeriodicaMostraOSinalNaIssueSemMudarOEstado(EstadoDoCheckDeCi estado, SinalDoCi esperado)
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ci = new CiLido { Estado = estado };
        var sinais = new SinaisDoCiDasPrs();
        var leitura = c.Leitura(ci, sinais);

        var mudancas = await leitura.LerAsync();
        Assert.Equal(esperado, sinais.Obter(Alias, 12)!.Sinal);
        Assert.Equal((Alias, 7, 12, (SinalDoCiDaPr?)null), mudancas.Select(m => (m.Alias, m.Issue, m.PullRequest, m.Anterior)).Single());
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, c.Issue.Estado);
        // A mesma leitura de novo não muda nada nem avisa.
        Assert.Empty(await leitura.LerAsync());
        // A Issue mostra o sinal; o painel também.
        var dto = new IssueDaEsteiraDto(7, "E1", EstadoDaExecucao.Concluida, c.Issue.Estado, null, 12, DateTimeOffset.UtcNow)
        {
            Ci = sinais.Obter(Alias, 12)
        };
        var json = JsonSerializer.SerializeToElement(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });
        Assert.Equal($"em revisão humana · {ClassificacaoDoCi.Texto(esperado)}", DadosDoPainel.Andamento(json, false));
    }

    // #478 (AD-153): a PR conta com CI verde no instante em que o CI confirma, não quando vai à revisão; reler não duplica, e a falha ao
    // gravar não segura a leitura.
    [Fact]
    public async Task OVerdeConfirmadoVaiAoLedgerUmaVezPorHead()
    {
        var c = new Cenario { Depois = TimeSpan.FromHours(3) };
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ledger = new RegistroDaEsteiraTests.LedgerDeMarcos();
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.EmAndamento };
        var leitura = c.Leitura(ci, new SinaisDoCiDasPrs(), registro: new RegistroDaEsteira(ledger, ledger));

        await leitura.LerAsync();
        Assert.Empty(ledger.Gravados);
        ci.Estado = EstadoDoCheckDeCi.Sucesso;
        ledger.Falhas = 1;
        await leitura.LerAsync();
        Assert.Empty(ledger.Gravados);
        await leitura.LerAsync();
        await leitura.LerAsync();
        var verde = Assert.Single(ledger.Gravados);
        Assert.Equal((TipoDeMarcoDaEsteira.CiVerde, 12, Head, c.Issue.Id), (verde.Tipo, verde.PullRequest!.Value, verde.Head!, verde.IdIssueDaEsteira!.Value));
        Assert.True(verde.Quando > DateTimeOffset.UtcNow.AddHours(2));
        // O verde de um head que a esteira não publicou não conta.
        ci.Head = Outro;
        await leitura.LerAsync();
        Assert.Equal([Head], ledger.Gravados.Select(m => m.Head));
    }

    // #478, revisão 4: o verde confirmado às 23h59 cuja gravação falha conta às 23h59, não na reconsulta da 0h01, e fica pendente até ser
    // gravado, mesmo que a PR seja mesclada antes (a leitura a encerra sem reler o verde) ou que a gravação falhe de novo. Nunca duplica.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCi.Aberto, 1)]
    [InlineData(EstadoDoPullRequestDeCi.Aberto, 2)]
    [InlineData(EstadoDoPullRequestDeCi.Mesclado, 1)]
    [InlineData(EstadoDoPullRequestDeCi.Mesclado, 2)]
    public async Task OVerdeQueFalhouAoGravarContaNoInstanteDaConfirmacao(EstadoDoPullRequestDeCi depois, int falhas)
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ledger = new RegistroDaEsteiraTests.LedgerDeMarcos();
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.Sucesso };
        var sinais = new SinaisDoCiDasPrs();
        // Cada leitura num escopo próprio, como no Worker; o que vive entre elas é o do host.
        LeituraDoCiDasPrs Leitura() => c.Leitura(ci, sinais, registro: new RegistroDaEsteira(ledger, ledger));
        var meiaNoite = DateTimeOffset.UtcNow.Date.AddDays(1);
        c.Depois = meiaNoite.AddMinutes(-1) - DateTimeOffset.UtcNow;
        var confirmado = c.Agora;
        ledger.Falhas = 1;
        await Leitura().LerAsync();
        Assert.Empty(ledger.Gravados);

        c.Depois = meiaNoite.AddMinutes(1) - DateTimeOffset.UtcNow;
        ci.EstadoDaPr = depois;
        // Com duas falhas, o banco recusa todas as gravações desta leitura.
        ledger.Falhas = falhas == 2 ? 10 : 0;
        ledger.NovaVolta();
        await Leitura().LerAsync();
        if (falhas == 2)
        {
            ledger.Falhas = 0;
            // Falhou de novo: segue pendente, com o instante da confirmação, mesmo com a PR fora da leitura.
            Assert.Empty(ledger.Gravados);
            ledger.NovaVolta();
            await Leitura().LerAsync();
        }
        var verde = Assert.Single(ledger.Gravados);
        Assert.Equal((TipoDeMarcoDaEsteira.CiVerde, 12, Head), (verde.Tipo, verde.PullRequest!.Value, verde.Head!));
        Assert.Equal(confirmado.UtcDateTime, verde.Quando.UtcDateTime, TimeSpan.FromSeconds(1));
        Assert.True(verde.Quando < meiaNoite);
        ledger.NovaVolta();
        await Leitura().LerAsync();
        await Leitura().LerAsync();
        Assert.Single(ledger.Gravados);
    }

    // #478, revisão 5: o verde lido às 23h59 conta às 23h59 mesmo que o aviso da mudança termine depois da meia-noite e a gravação dê certo
    // de primeira; e a releitura do mesmo verde no dia seguinte não troca o instante nem duplica.
    [Fact]
    public async Task OVerdeContaNoInstanteDaLeituraMesmoComOAvisoTerminandoNoOutroDia()
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ledger = new RegistroDaEsteiraTests.LedgerDeMarcos();
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.Sucesso };
        var sinais = new SinaisDoCiDasPrs();
        var meiaNoite = DateTimeOffset.UtcNow.Date.AddDays(1);
        c.Depois = meiaNoite.AddMinutes(-1) - DateTimeOffset.UtcNow;
        var lido = c.Agora;
        var avisos = 0;
        // O aviso demora: o relógio passa da meia-noite durante ele.
        await c.Leitura(ci, sinais, registro: new RegistroDaEsteira(ledger, ledger)).LerAsync(_ =>
        {
            avisos++;
            c.Depois = meiaNoite.AddMinutes(1) - DateTimeOffset.UtcNow;
        });
        Assert.Equal(1, avisos);
        var verde = Assert.Single(ledger.Gravados);
        Assert.Equal(lido.UtcDateTime, verde.Quando.UtcDateTime, TimeSpan.FromSeconds(1));
        // Conta no dia da leitura e não no seguinte.
        Assert.InRange(verde.Quando, meiaNoite.AddDays(-1), meiaNoite.AddTicks(-1));
        ledger.NovaVolta();
        await c.Leitura(ci, sinais, registro: new RegistroDaEsteira(ledger, ledger)).LerAsync();
        Assert.Single(ledger.Gravados);
    }

    // Os quatro estados chegam ao Telegram, inclusive na primeira leitura (a PR já vermelha, ou para sempre pendente ou sem execução).
    [Theory]
    [InlineData(EstadoDoCheckDeCi.Falha, "CI vermelho")]
    [InlineData(EstadoDoCheckDeCi.Sucesso, "CI verde")]
    [InlineData(EstadoDoCheckDeCi.EmAndamento, "CI pendente")]
    [InlineData(EstadoDoCheckDeCi.NaFila, "CI pendente")]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, "CI não começou")]
    public async Task OAvisoNoTelegramMostraOSinalJaNaPrimeiraLeitura(EstadoDoCheckDeCi estado, string texto)
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ci = new CiLido { Estado = estado };
        var leitura = c.Leitura(ci, new SinaisDoCiDasPrs());
        using var esteira = Esteira();
        var aviso = await AvisarAsync(esteira, (await leitura.LerAsync()).Single());
        Assert.NotNull(aviso);
        Assert.StartsWith($"{texto} na PR #12 (@app, Issue #7)", aviso);
        Assert.Contains("não age sobre o CI", aviso);
        // Leituras iguais não avisam de novo.
        for (var i = 0; i < 3; i++) Assert.Empty(await leitura.LerAsync());
    }

    // Cada mudança é avisada uma vez; uma leitura sem resposta no meio não é aviso e não repete o sinal que já foi dito.
    [Fact]
    public async Task OAvisoNaoSeRepeteParaOMesmoSinal()
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.SemExecucao };
        var leitura = c.Leitura(ci, new SinaisDoCiDasPrs());
        using var esteira = Esteira();
        async Task<string?> Ler() => await AvisarAsync(esteira, (await leitura.LerAsync()).SingleOrDefault());

        Assert.StartsWith("CI não começou", await Ler());
        ci.Estado = EstadoDoCheckDeCi.EmAndamento;
        Assert.StartsWith("CI pendente", await Ler());
        ci.Falhar = true;
        Assert.Null(await Ler());
        ci.Falhar = false;
        Assert.Null(await Ler());
        ci.Estado = EstadoDoCheckDeCi.Falha;
        Assert.StartsWith("CI vermelho", await Ler());
        ci.Estado = EstadoDoCheckDeCi.Sucesso;
        Assert.StartsWith("CI verde", await Ler());
        Assert.Null(await Ler());
    }

    // Uma PR que segue aberta em revisão continua lida por mais que o tempo passe, e o sinal acompanha a mudança. Mesclada, o sinal sai.
    [Fact]
    public async Task APrEmRevisaoContinuaLidaDepoisDeSemanasEPerdeOSinalAoSair()
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.EmAndamento };
        var sinais = new SinaisDoCiDasPrs();
        var leitura = c.Leitura(ci, sinais);
        await leitura.LerAsync();
        Assert.Equal(SinalDoCi.Pendente, sinais.Obter(Alias, 12)!.Sinal);

        c.Depois = TimeSpan.FromDays(20);
        ci.Estado = EstadoDoCheckDeCi.Falha;
        Assert.Single(await leitura.LerAsync());
        Assert.Equal(SinalDoCi.Vermelho, sinais.Obter(Alias, 12)!.Sinal);
        // Sem resposta, o sinal de antes não fica como se valesse.
        ci.Falhar = true;
        await leitura.LerAsync();
        Assert.Equal(SinalDoCi.Indisponivel, sinais.Obter(Alias, 12)!.Sinal);
        ci.Falhar = false;
        c.Depois = TimeSpan.FromDays(40);
        ci.EstadoDaPr = EstadoDoPullRequestDeCi.Mesclado;
        await leitura.LerAsync();
        Assert.Null(sinais.Obter(Alias, 12));
        Assert.Equal(4, ci.Consultas);
    }

    // A Issue que saiu de cena (encerrada sem entrega) não deixa sinal para trás.
    [Fact]
    public async Task OSinalDeUmaPrQueSaiuDaLeituraEhRemovido()
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.AguardarPessoa("build ou testes reprovados", DateTimeOffset.UtcNow);
        var sinais = new SinaisDoCiDasPrs();
        var leitura = c.Leitura(new CiLido { Estado = EstadoDoCheckDeCi.Falha }, sinais);
        await leitura.LerAsync();
        Assert.NotNull(sinais.Obter(Alias, 12));
        c.Issue.EncerrarSemEntrega("devolvida à fila no GitHub", DateTimeOffset.UtcNow);
        await leitura.LerAsync();
        Assert.Null(sinais.Obter(Alias, 12));
    }

    // Pausar a autorização para a esteira, não a leitura: a PR em revisão continua lida, o sinal não some e acompanha a mudança.
    [Fact]
    public async Task APausaDaAutorizacaoNaoApagaNemCongelaOSinal()
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.EmAndamento };
        var sinais = new SinaisDoCiDasPrs();
        var leitura = c.Leitura(ci, sinais);
        await leitura.LerAsync();
        var antes = sinais.Obter(Alias, 12);

        c.Operacao.Pausar(Canal, Dono, null);
        Assert.Equal(EstadoDaAutorizacaoPrevia.Pausada, c.Operacao.Estado);
        Assert.Empty(await leitura.LerAsync());
        Assert.Equal(antes, sinais.Obter(Alias, 12));
        ci.Estado = EstadoDoCheckDeCi.Falha;
        Assert.Single(await leitura.LerAsync());
        Assert.Equal(SinalDoCi.Vermelho, sinais.Obter(Alias, 12)!.Sinal);
        Assert.Equal(EstadoDaIssueDaEsteira.Entregue, c.Issue.Estado);
    }

    // A leitura do CI não segura a volta da fila: avançar e escolher seguem com uma leitura pendente, e não há duas leituras ao mesmo tempo.
    [Fact]
    public async Task ALeituraDoCiNaoSeguraAVoltaNemSeSobrepoe()
    {
        var operacao = new Cenario().Operacao;
        var liberar = new TaskCompletionSource<IReadOnlyList<MudancaDoSinalDoCi>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leituras = 0;
        var leitura = Falso<ILeituraDoCiDasPrs>.Criar((_, _) =>
        {
            Interlocked.Increment(ref leituras);
            return liberar.Task;
        });
        var escolhas = 0;
        var servico = Falso<IEsteiraAppService>.Criar((m, _) =>
        {
            if (m.Name != nameof(IEsteiraAppService.EscolherAsync)) return Task.CompletedTask;
            Interlocked.Increment(ref escolhas);
            return Task.FromResult(new EscolhaDaEsteiraDto("nenhuma Issue elegível"));
        });
        await using var provedor = new ServiceCollection()
            .AddSingleton(Falso<IAutorizacaoPreviaRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([operacao])).Servico)
            .AddSingleton(Falso<IIssueDaEsteiraRepository>.Criar((_, _) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>([])).Servico)
            .AddSingleton(servico.Servico).AddSingleton(leitura.Servico).BuildServiceProvider();
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(DateTimeOffset.UtcNow);
        using var esteira = Esteira(provedor, relogio);

        await esteira.VoltaAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await EsperarAsync(() => Volatile.Read(ref leituras) == 1);
        for (var i = 0; i < 3; i++)
        {
            relogio.Avancar(EsteiraContinua.IntervaloDoCi + TimeSpan.FromMinutes(1));
            await esteira.VoltaAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(4, Volatile.Read(ref escolhas));
        Assert.Equal(1, Volatile.Read(ref leituras));
        Assert.False(esteira.LeituraDoCi.IsCompleted);

        liberar.SetResult([]);
        await esteira.LeituraDoCi.WaitAsync(TimeSpan.FromSeconds(10));
        relogio.Avancar(EsteiraContinua.IntervaloDoCi);
        await esteira.VoltaAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await EsperarAsync(() => Volatile.Read(ref leituras) == 2);
    }

    // A leitura não age sobre PR fechada, mesclada ou de fork, e não mostra o CI de commit que a esteira não publicou.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCi.Fechado, false)]
    [InlineData(EstadoDoPullRequestDeCi.Mesclado, false)]
    [InlineData(EstadoDoPullRequestDeCi.Aberto, true)]
    public async Task ALeituraParaNaPrFechadaMescladaOuDeFork(EstadoDoPullRequestDeCi estado, bool deFork)
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.Falha, EstadoDaPr = estado, DeFork = deFork };
        var sinais = new SinaisDoCiDasPrs();
        var leitura = c.Leitura(ci, sinais);
        Assert.Empty(await leitura.LerAsync());
        Assert.Null(sinais.Obter(Alias, 12));
        Assert.True(sinais.Encerrada(Alias, 12));
        await leitura.LerAsync();
        Assert.Equal(1, ci.Consultas);
    }

    [Fact]
    public async Task OCiDeCommitDeOutroAutorNaoEhMostrado()
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var sinais = new SinaisDoCiDasPrs();
        await c.Leitura(new CiLido { Estado = EstadoDoCheckDeCi.Falha, Head = Outro }, sinais).LerAsync();
        Assert.Equal(SinalDoCi.Indisponivel, sinais.Obter(Alias, 12)!.Sinal);
    }

    // ---- rodada 2 ----

    // O avanço incerto que o provedor mostra na branch (a mesma prova do encaminhamento) torna o head novo publicado também para o sinal;
    // sem essa prova, ou com um SHA que nenhuma ação desta execução levou, o sinal não é mostrado.
    [Theory]
    [InlineData(true, true, SinalDoCi.Verde)]
    [InlineData(false, true, SinalDoCi.Indisponivel)]
    [InlineData(null, true, SinalDoCi.Indisponivel)]
    [InlineData(true, false, SinalDoCi.Indisponivel)]
    public async Task OAvancoIncertoProvadoNoProvedorMostraOSinalDoHeadNovo(bool? provado, bool doAvanco, SinalDoCi esperado)
    {
        var c = new Cenario { EfeitoConfirmado = provado };
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        c.Ledger.Add(Encerrada(c.Execucao, CatalogoDeAcoes.AtualizarBranch,
            new() { ["branch"] = Branch, ["head"] = Head, ["commit"] = Outro, ["issue"] = "7", ["pull_request"] = "12" },
            EstadoDaAprovacaoDeAcao.Incerto));
        var alheio = new string('f', 40);
        var sinais = new SinaisDoCiDasPrs();
        await c.Leitura(new CiLido { Estado = EstadoDoCheckDeCi.Sucesso, Head = doAvanco ? Outro : alheio }, sinais).LerAsync();
        Assert.Equal(esperado, sinais.Obter(Alias, 12)!.Sinal);
        // A prova só é pedida para a ação incerta cujo commit é o head lido: um SHA alheio nem chega ao provedor.
        Assert.Equal(doAvanco ? 1 : 0, c.Mutacoes.Chamadas.Count(m => m.Metodo == nameof(IMutacoesDeCodigoAppService.EfeitoConfirmadoAsync)));
    }

    // Resposta parcial (a PR lida, os checks limitados): o que ela diz de conclusivo vale antes de parar a leitura.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCi.Mesclado, false, null)]
    [InlineData(EstadoDoPullRequestDeCi.Fechado, false, null)]
    [InlineData(EstadoDoPullRequestDeCi.Aberto, true, SinalDoCi.Indisponivel)]
    [InlineData(EstadoDoPullRequestDeCi.Aberto, false, SinalDoCi.Verde)]
    public async Task ARespostaParcialComLimiteInvalidaOSinalObsoleto(EstadoDoPullRequestDeCi estado, bool outroHead, SinalDoCi? esperado)
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.Sucesso };
        var sinais = new SinaisDoCiDasPrs();
        var leitura = c.Leitura(ci, sinais);
        await leitura.LerAsync();
        Assert.Equal(SinalDoCi.Verde, sinais.Obter(Alias, 12)!.Sinal);

        (ci.RepetirApos, ci.EstadoDaPr) = (TimeSpan.FromMinutes(3), estado);
        if (outroHead) ci.Head = Outro;
        await leitura.LerAsync();
        Assert.Equal(esperado, sinais.Obter(Alias, 12)?.Sinal);
        Assert.Equal(esperado is null, sinais.Encerrada(Alias, 12));
    }

    // A entregue com a PR ainda aberta fica na Issue e no painel mesmo depois de 50 encerramentos mais novos, até o merge.
    [Fact]
    public async Task APrEmRevisaoFicaForaDoCorteDoHistoricoAteOMerge()
    {
        var c = new Cenario();
        var inicio = DateTimeOffset.UtcNow;
        c.Issue.RegistrarPullRequest(12, inicio);
        c.Issue.Entregar(inicio);
        var depois = Enumerable.Range(100, 51).Select(n =>
        {
            var issue = new IssueDaEsteira(c.Operacao, c.Execucao, n, inicio.AddMinutes(n));
            issue.EncerrarSemEntrega("devolvida", inicio.AddMinutes(n));
            return issue;
        }).ToArray();
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.Falha };
        var sinais = new SinaisDoCiDasPrs();
        var servico = new AutorizacoesPreviasAppService(
            Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name is nameof(IAutorizacaoPreviaRepository.ListarDoDonoAsync)
                or nameof(IAutorizacaoPreviaRepository.ListarEmVigorAsync) or nameof(IAutorizacaoPreviaRepository.ListarEmVigorDoDonoAsync)
                ? Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([c.Operacao]) : throw new NotSupportedException(m.Name)).Servico,
            Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name is nameof(IIssueDaEsteiraRepository.ListarDaAutorizacaoAsync)
                or nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync)
                ? Task.FromResult<IReadOnlyList<IssueDaEsteira>>([c.Issue, .. depois]) : throw new NotSupportedException(m.Name)).Servico,
            Falso<IExecucaoRepository>.Criar((m, _) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult<Execucao?>(c.Execucao) : throw new NotSupportedException(m.Name)).Servico,
            null!, null!, null!, null!, null!, null!, null!, sinais: sinais);
        async Task<IssueDaEsteiraDto?> Listada() =>
            (await servico.ListarAsync(new ProprietarioDaExecucao(Canal, Dono))).Single().IssuesAssumidas.SingleOrDefault(i => i.Issue == 7);

        // Sem leitura do CI, é história: o corte vale.
        Assert.Null(await Listada());
        var leitura = c.Leitura(ci, sinais);
        await leitura.LerAsync();
        var dto = await Listada();
        Assert.Equal((EstadoDaIssueDaEsteira.Entregue, SinalDoCi.Vermelho), (dto!.Estado, dto.Ci!.Sinal));
        Assert.Equal(50, (await servico.ListarAsync(new ProprietarioDaExecucao(Canal, Dono))).Single().IssuesAssumidas.Count(i => i.Issue >= 100));

        ci.EstadoDaPr = EstadoDoPullRequestDeCi.Mesclado;
        await leitura.LerAsync();
        Assert.Null(await Listada());
    }

    // A falha do Telegram numa mensagem não perde as outras nem a própria: ela fica pendente e vai na leitura seguinte, mesmo sem mudança,
    // e a que já foi enviada não se repete.
    [Fact]
    public async Task OAvisoQueFalhouFicaPendenteSemDuplicarOsOutros()
    {
        var dono = new ProprietarioDaExecucao(Canal, Dono);
        var agora = DateTimeOffset.UtcNow;
        var lote = new Queue<IReadOnlyList<MudancaDoSinalDoCi>>([
            [
                new MudancaDoSinalDoCi(dono, Alias, 7, 12, null, new(SinalDoCi.Vermelho, "CI vermelho", agora)),
                new MudancaDoSinalDoCi(dono, Alias, 8, 13, null, new(SinalDoCi.Verde, "CI verde", agora))
            ]
        ]);
        var leitura = Falso<ILeituraDoCiDasPrs>.Criar((_, _) => Task.FromResult(lote.TryDequeue(out var m) ? m : []));
        var enviados = new List<string>();
        var falhas = 1;
        var telegram = Falso<Dante.Worker.Telegram.ITelegramBotApi>.Criar((m, argumentos) =>
        {
            if (m.Name != nameof(Dante.Worker.Telegram.ITelegramBotApi.SendMessageAsync)) throw new NotSupportedException(m.Name);
            var texto = (string)argumentos[1]!;
            if (texto.Contains("PR #12", StringComparison.Ordinal) && falhas-- > 0) return Task.FromException(new HttpRequestException("fora do ar"));
            enviados.Add(texto);
            return Task.CompletedTask;
        });
        await using var provedor = new ServiceCollection().AddSingleton(leitura.Servico).BuildServiceProvider();
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(agora);
        using var esteira = Esteira(provedor, relogio, telegram.Servico);

        async Task Ler()
        {
            esteira.LerCi(CancellationToken.None);
            await esteira.LeituraDoCi.WaitAsync(TimeSpan.FromSeconds(10));
            relogio.Avancar(EsteiraContinua.IntervaloDoCi);
        }

        await Ler();
        Assert.StartsWith("CI verde na PR #13", Assert.Single(enviados));
        await Ler();
        Assert.Equal(2, enviados.Count);
        Assert.StartsWith("CI vermelho na PR #12", enviados[1]);
        await Ler();
        Assert.Equal(2, enviados.Count);
        Assert.Equal(1, enviados.Count(t => t.Contains("PR #13", StringComparison.Ordinal)));
    }

    // O aviso que falhou só é repetido enquanto o último sinal lido o sustenta. PR mesclada, fechada ou de fork, commit de outro autor no
    // head, ou o head novo ainda sem leitura (limite de taxa) o descartam: um verde antigo não chega dizendo que a PR segue em revisão.
    [Theory]
    [InlineData(EstadoDoPullRequestDeCi.Mesclado, false, false, false, false)]
    [InlineData(EstadoDoPullRequestDeCi.Fechado, false, false, false, false)]
    [InlineData(EstadoDoPullRequestDeCi.Mesclado, false, false, true, false)]
    [InlineData(EstadoDoPullRequestDeCi.Aberto, true, false, false, false)]
    [InlineData(EstadoDoPullRequestDeCi.Aberto, false, true, false, false)]
    [InlineData(EstadoDoPullRequestDeCi.Aberto, false, true, true, false)]
    [InlineData(EstadoDoPullRequestDeCi.Aberto, false, false, false, true)]
    public async Task OAvisoQueFalhouNaoSobreviveAPrQueMudou(EstadoDoPullRequestDeCi estado, bool deFork, bool outroHead, bool limite,
        bool repete)
    {
        var c = new Cenario();
        c.Issue.RegistrarPullRequest(12, DateTimeOffset.UtcNow);
        c.Issue.Entregar(DateTimeOffset.UtcNow);
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.Sucesso };
        var sinais = new SinaisDoCiDasPrs();
        var enviados = new List<string>();
        var falhas = 1;
        var telegram = Falso<Dante.Worker.Telegram.ITelegramBotApi>.Criar((m, argumentos) =>
        {
            if (falhas-- > 0) return Task.FromException(new HttpRequestException("fora do ar"));
            enviados.Add((string)argumentos[1]!);
            return Task.CompletedTask;
        });
        await using var provedor = new ServiceCollection().AddSingleton<ILeituraDoCiDasPrs>(c.Leitura(ci, sinais)).AddSingleton(sinais)
            .BuildServiceProvider();
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(DateTimeOffset.UtcNow);
        using var esteira = Esteira(provedor, relogio, telegram.Servico);
        async Task Ler()
        {
            esteira.LerCi(CancellationToken.None);
            await esteira.LeituraDoCi.WaitAsync(TimeSpan.FromSeconds(10));
            relogio.Avancar(EsteiraContinua.IntervaloDoCi);
        }

        await Ler();
        Assert.Empty(enviados);
        (ci.EstadoDaPr, ci.DeFork, ci.RepetirApos) = (estado, deFork, limite ? TimeSpan.FromMinutes(3) : null);
        if (outroHead) ci.Head = Outro;
        for (var i = 0; i < 3; i++) await Ler();
        if (repete) Assert.StartsWith("CI verde na PR #12", Assert.Single(enviados));
        else Assert.Empty(enviados);
    }

    // A troca de autorização não transfere a entregue (Transferir exclui entregues): a PR dela, ainda em revisão, segue lida e à vista sob
    // a autorização em vigor do mesmo dono e projeto, temporária ou permanente, até o merge. A de outro dono não é herdada.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task APrEmRevisaoSegueLidaEAVistaDepoisDaTrocaDeAutorizacaoAteOMerge(bool anteriorPermanente, bool novaPermanente)
    {
        var c = new Cenario();
        var agora = DateTimeOffset.UtcNow;
        AutorizacaoPrevia Nova(bool permanente, long dono, Guid? substitui)
        {
            var grupos = new[] { new GrupoAutorizado("eng", new string('b', 64)) };
            var a = permanente
                ? AutorizacaoPrevia.Permanente(Alias, Canal, dono, new string('a', 64), grupos, AutorizacaoPrevia.AcoesAutorizaveis, 4, 3, agora,
                    substitui)
                : new AutorizacaoPrevia(Alias, Canal, dono, new string('a', 64), grupos, AutorizacaoPrevia.AcoesAutorizaveis, [7, 8], 1, 2, agora,
                    agora.AddDays(7), substitui);
            a.Confirmar(Canal, dono, a.Hash, agora);
            return a;
        }
        var anterior = Nova(anteriorPermanente, Dono, null);
        var issue = new IssueDaEsteira(anterior, c.Execucao, 7, agora);
        issue.RegistrarPullRequest(12, agora);
        issue.Entregar(agora);
        // Outro dono, no mesmo projeto, com a autorização dele também encerrada: nada dele aparece aqui.
        var alheia = Nova(anteriorPermanente, 2, null);
        var execucaoAlheia = new Execucao(2, TipoDeExecucao.Avulsa, Canal, 2, "{}", null, agora);
        var deOutro = new IssueDaEsteira(alheia, execucaoAlheia, 8, agora);
        deOutro.RegistrarPullRequest(13, agora);
        deOutro.Entregar(agora);
        alheia.Revogar(Canal, 2, "trocada", agora);
        anterior.Revogar(Canal, Dono, "substituída", agora);
        var nova = Nova(novaPermanente, Dono, anterior.Id);
        IReadOnlyList<IssueDaEsteira> doProjeto = [issue, deOutro];
        var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((m, argumentos) => m.Name switch
        {
            nameof(IAutorizacaoPreviaRepository.ListarEmVigorAsync) or nameof(IAutorizacaoPreviaRepository.ListarEmVigorDoDonoAsync) =>
                Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([nova]),
            nameof(IAutorizacaoPreviaRepository.ListarDoDonoAsync) => Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([nova, anterior]),
            nameof(IAutorizacaoPreviaRepository.ObterPorIdAsync) => Task.FromResult(new[] { anterior, alheia, nova }
                .SingleOrDefault(a => a.Id == (Guid)argumentos[0]!)),
            _ => throw new NotSupportedException(m.Name)
        }).Servico;
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, argumentos) => m.Name switch
        {
            nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync) => Task.FromResult(doProjeto),
            nameof(IIssueDaEsteiraRepository.ListarDaAutorizacaoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>(
                doProjeto.Where(i => i.IdAutorizacao == (Guid)argumentos[0]!).ToArray()),
            _ => throw new NotSupportedException(m.Name)
        }).Servico;
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.Falha };
        var sinais = new SinaisDoCiDasPrs();
        var leitura = c.Leitura(ci, sinais, autorizacoes, issues);
        var servico = new AutorizacoesPreviasAppService(autorizacoes, issues,
            Falso<IExecucaoRepository>.Criar((m, _) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult<Execucao?>(c.Execucao) : throw new NotSupportedException(m.Name)).Servico,
            null!, null!, null!, null!, null!, null!, null!, sinais: sinais);
        // O que o painel e a Issue mostram: a autorização em vigor (as revogadas ficam fora do módulo da esteira).
        // Numa lista própria: a vigente não a assume nem a conta no limite dela.
        async Task<IssueDaEsteiraDto[]> NaVigente()
        {
            var vigente = (await servico.ListarAsync(new ProprietarioDaExecucao(Canal, Dono))).Single(a => a.Id == nova.Id);
            Assert.Empty(vigente.IssuesAssumidas);
            return vigente.EmRevisaoHerdadas.ToArray();
        }

        var mudanca = Assert.Single(await leitura.LerAsync());
        Assert.Equal((12, SinalDoCi.Vermelho, Dono), (mudanca.PullRequest, mudanca.Atual.Sinal, mudanca.Dono.IdDoUsuario));
        Assert.Null(sinais.Obter(Alias, 13));
        var dto = Assert.Single(await NaVigente());
        Assert.Equal((7, EstadoDaIssueDaEsteira.Entregue, SinalDoCi.Vermelho), (dto.Issue, dto.Estado, dto.Ci!.Sinal));
        // Ela não muda de autorização.
        Assert.Equal(anterior.Id, issue.IdAutorizacao);
        ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await leitura.LerAsync();
        Assert.Equal(SinalDoCi.Verde, Assert.Single(await NaVigente()).Ci!.Sinal);

        ci.EstadoDaPr = EstadoDoPullRequestDeCi.Mesclado;
        await leitura.LerAsync();
        Assert.Null(sinais.Obter(Alias, 12));
        Assert.Empty(await NaVigente());
    }

    // O corte do histórico (as 20 mais novas do dono) não esconde a autorização em vigor: com 20 propostas posteriores do mesmo dono, a
    // permanente ativa continua listada com a Issue em revisão e o sinal do CI, até o merge. A em vigor de outro dono não entra.
    [Fact]
    public async Task AAutorizacaoEmVigorFicaNaListaAlemDoCorteDoHistoricoAteOMerge()
    {
        var c = new Cenario();
        var inicio = DateTimeOffset.UtcNow;
        c.Issue.RegistrarPullRequest(12, inicio);
        c.Issue.Entregar(inicio);
        var grupos = new[] { new GrupoAutorizado("eng", new string('b', 64)) };
        var propostas = Enumerable.Range(1, 20).Select(n => new AutorizacaoPrevia(Alias, Canal, Dono, new string('a', 64), grupos,
            AutorizacaoPrevia.AcoesAutorizaveis, [7], 1, 2, inicio.AddMinutes(n), inicio.AddDays(7))).ToArray();
        var deOutro = AutorizacaoPrevia.Permanente("@outro", Canal, 2, new string('a', 64), grupos, AutorizacaoPrevia.AcoesAutorizaveis, 4, 3,
            inicio);
        deOutro.Confirmar(Canal, 2, deOutro.Hash, inicio);
        var doDono = propostas.Append(c.Operacao).ToArray();
        var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((m, argumentos) => m.Name switch
        {
            // Como o repositório: as mais novas primeiro, até o limite.
            nameof(IAutorizacaoPreviaRepository.ListarDoDonoAsync) => Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>(
                doDono.OrderByDescending(a => a.CriadaEm).Take((int)argumentos[1]!).ToArray()),
            // A de outro dono também volta, para conferir que a consulta não a mostra.
            nameof(IAutorizacaoPreviaRepository.ListarEmVigorAsync) or nameof(IAutorizacaoPreviaRepository.ListarEmVigorDoDonoAsync) =>
                Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([c.Operacao, deOutro]),
            nameof(IAutorizacaoPreviaRepository.ObterPorIdAsync) => Task.FromResult(doDono.Append(deOutro)
                .SingleOrDefault(a => a.Id == (Guid)argumentos[0]!)),
            _ => throw new NotSupportedException(m.Name)
        }).Servico;
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, argumentos) => m.Name switch
        {
            nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>(
                (string)argumentos[0]! == Alias ? [c.Issue] : []),
            nameof(IIssueDaEsteiraRepository.ListarDaAutorizacaoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>(
                (Guid)argumentos[0]! == c.Operacao.Id ? [c.Issue] : []),
            _ => throw new NotSupportedException(m.Name)
        }).Servico;
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.Falha };
        var sinais = new SinaisDoCiDasPrs();
        var leitura = c.Leitura(ci, sinais, autorizacoes, issues);
        var servico = new AutorizacoesPreviasAppService(autorizacoes, issues,
            Falso<IExecucaoRepository>.Criar((m, _) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult<Execucao?>(c.Execucao) : throw new NotSupportedException(m.Name)).Servico,
            null!, null!, null!, null!, null!, null!, null!, sinais: sinais);
        async Task<IReadOnlyList<AutorizacaoPreviaDto>> Listar() => await servico.ListarAsync(new ProprietarioDaExecucao(Canal, Dono));

        await leitura.LerAsync();
        var lista = await Listar();
        Assert.Equal(21, lista.Count);
        Assert.DoesNotContain(lista, a => a.Id == deOutro.Id);
        // As mais novas primeiro, a em vigor no lugar dela.
        Assert.Equal(c.Operacao.Id, lista[^1].Id);
        var dto = Assert.Single(lista.Single(a => a.Id == c.Operacao.Id).IssuesAssumidas);
        Assert.Equal((7, EstadoDaIssueDaEsteira.Entregue, SinalDoCi.Vermelho), (dto.Issue, dto.Estado, dto.Ci!.Sinal));

        ci.Estado = EstadoDoCheckDeCi.Sucesso;
        await leitura.LerAsync();
        Assert.Equal(SinalDoCi.Verde, (await Listar()).Single(a => a.Id == c.Operacao.Id).IssuesAssumidas.Single().Ci!.Sinal);

        ci.EstadoDaPr = EstadoDoPullRequestDeCi.Mesclado;
        await leitura.LerAsync();
        Assert.Null((await Listar()).Single(a => a.Id == c.Operacao.Id).IssuesAssumidas.Single().Ci);
    }

    // A mudança gravada no sinal chega ao Telegram mesmo que a leitura falhe depois, na PR seguinte: pelo ledger dela indisponível (a
    // leitura segue com as outras) ou por uma interrupção que aborta o lote. Na próxima leitura o vermelho igual não muda nada, mas o
    // aviso dele já estava guardado; cada sinal vai uma vez só.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFalhaNaSegundaPrNaoPerdeOAvisoDaPrimeira(bool abortaOLote)
    {
        var c = new Cenario();
        var agora = DateTimeOffset.UtcNow;
        c.Issue.RegistrarPullRequest(12, agora);
        c.Issue.Entregar(agora);
        var execucao = new Execucao(2, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, agora);
        var segunda = new IssueDaEsteira(c.Operacao, execucao, 8, agora);
        segunda.RegistrarPullRequest(13, agora);
        segunda.Entregar(agora);
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync)
            ? Task.FromResult<IReadOnlyList<IssueDaEsteira>>([c.Issue, segunda]) : throw new NotSupportedException(m.Name)).Servico;
        var ci = new CiLido { Estado = EstadoDoCheckDeCi.Falha };
        var falhas = 1;
        using var cancelamento = new CancellationTokenSource();
        if (abortaOLote)
            ci.Antes = pr =>
            {
                if (pr != 13 || falhas-- <= 0) return;
                cancelamento.Cancel();
                cancelamento.Token.ThrowIfCancellationRequested();
            };
        else c.FalhaNoLedger = id => id == execucao.Id && falhas-- > 0;
        var sinais = new SinaisDoCiDasPrs();
        var enviados = new List<string>();
        var telegram = Falso<Dante.Worker.Telegram.ITelegramBotApi>.Criar((m, argumentos) =>
        {
            enviados.Add((string)argumentos[1]!);
            return Task.CompletedTask;
        });
        await using var provedor = new ServiceCollection().AddSingleton<ILeituraDoCiDasPrs>(c.Leitura(ci, sinais, issues: issues))
            .AddSingleton(sinais).BuildServiceProvider();
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(agora);
        using var esteira = Esteira(provedor, relogio, telegram.Servico);
        async Task Ler(CancellationToken token)
        {
            esteira.LerCi(token);
            await esteira.LeituraDoCi.WaitAsync(TimeSpan.FromSeconds(10));
            relogio.Avancar(EsteiraContinua.IntervaloDoCi);
        }

        await Ler(cancelamento.Token);
        Assert.Equal(SinalDoCi.Vermelho, sinais.Obter(Alias, 12)!.Sinal);
        for (var i = 0; i < 3; i++) await Ler(CancellationToken.None);
        Assert.Equal(2, enviados.Count);
        Assert.Single(enviados, t => t.StartsWith("CI vermelho na PR #12", StringComparison.Ordinal));
        Assert.Single(enviados, t => t.StartsWith("CI vermelho na PR #13", StringComparison.Ordinal));
    }

    // ---- apoio ----

    private static EsteiraContinua Esteira(IServiceProvider? provedor = null, TimeProvider? relogio = null,
        Dante.Worker.Telegram.ITelegramBotApi? telegram = null) => new(
        (provedor ?? new ServiceCollection().BuildServiceProvider()).GetRequiredService<IServiceScopeFactory>(), null!, null!, null!,
        new OpcoesDaEsteira(true, 1, 1), NullLogger<EsteiraContinua>.Instance, relogio, telegram: telegram);

    // Enfileira a mudança (se houver) e envia os pendentes com sucesso: o texto enviado, ou nulo se nada foi.
    private static async Task<string?> AvisarAsync(EsteiraContinua esteira, MudancaDoSinalDoCi? mudanca)
    {
        if (mudanca is not null) esteira.Enfileirar(mudanca);
        string? enviado = null;
        await esteira.AvisarPendentesAsync((_, texto, _) =>
        {
            enviado = texto;
            return Task.CompletedTask;
        }, CancellationToken.None);
        return enviado;
    }

    private static async Task EsperarAsync(Func<bool> condicao)
    {
        for (var i = 0; i < 200 && !condicao(); i++) await Task.Delay(25);
        Assert.True(condicao());
    }

    private sealed class CiLido : IAcompanhamentoDeCiAppService
    {
        private static readonly ConexaoDeCi Conexao = new("ci-app", "secret://host/DANTE_CI_APP");

        public EstadoDoCheckDeCi Estado { get; set; }
        public bool Falhar { get; set; }
        public EstadoDoPullRequestDeCi EstadoDaPr { get; set; } = EstadoDoPullRequestDeCi.Aberto;
        public bool DeFork { get; set; }
        public string Head { get; set; } = EntregaSemEsperarOCiTests.Head;
        // A PR lida, e só a consulta dos checks limitada: a resposta parcial de AcompanhamentoDeCiAppService.
        public TimeSpan? RepetirApos { get; set; }
        public int Consultas { get; private set; }
        // Chamado a cada consulta, com o número da PR: o teste faz uma PR específica falhar.
        public Action<int>? Antes { get; set; }

        public Task<SituacaoDoCiDoPullRequestDto> ConsultarPullRequestAsync(PedidoDeCiDoPullRequestDto pedido,
            CancellationToken cancellationToken = default)
        {
            Consultas++;
            if (Falhar) throw new HttpRequestException("fora do ar");
            Antes?.Invoke(pedido.NumeroDoPr);
            var consulta = new ConsultaDeCi(new RepositorioDeCi(pedido.AliasExplicito!, "dono/app", 42, Conexao), Head, pedido.NumeroDoPr);
            return Task.FromResult(new SituacaoDoCiDoPullRequestDto
            {
                NumeroDoPr = pedido.NumeroDoPr,
                PullRequest = new PullRequestDeCiDto(consulta.Repositorio, pedido.NumeroDoPr, Head, EstadoDaPr, false, DeFork, "PR",
                    new Uri($"https://github.com/dono/app/pull/{pedido.NumeroDoPr}")),
                Check = RepetirApos is null ? new CheckAgregadoDeCiDto { Consulta = consulta, Estado = Estado, ObtidoEm = DateTimeOffset.UtcNow } : null,
                RepetirApos = RepetirApos
            });
        }
    }

    private sealed class Cenario
    {
        public Cenario()
        {
            var agora = DateTimeOffset.UtcNow;
            Operacao = AutorizacaoPrevia.Permanente(Alias, Canal, Dono, new string('a', 64), [new GrupoAutorizado("eng", new string('b', 64))],
                AutorizacaoPrevia.AcoesAutorizaveis, 4, 3, agora);
            Operacao.Confirmar(Canal, Dono, Operacao.Hash, agora);
            Execucao = new Execucao(1, TipoDeExecucao.Avulsa, Canal, Dono, "{}", null, agora);
            Execucao.Iniciar(agora);
            Execucao.Concluir(agora);
            Issue = new IssueDaEsteira(Operacao, Execucao, 7, agora);
            Ledger =
            [
                Executada(Execucao, CatalogoDeAcoes.ReivindicarIssue, new() { ["issue"] = "7" }),
                Executada(Execucao, CatalogoDeAcoes.EntregarArtefatoDoRoteiro, new() { ["commit"] = Head }),
                Executada(Execucao, CatalogoDeAcoes.PublicarBranch, new() { ["branch"] = Branch, ["commit"] = Head, ["issue"] = "7" }),
                Executada(Execucao, CatalogoDeAcoes.AbrirPullRequest, new() { ["branch"] = Branch, ["commit"] = Head, ["issue"] = "7" },
                    "PR #12 criada por esta aprovação (criação comprovada pelo GitHub), de dante/e1 para main, sem merge.")
            ];
            Mutacoes = Falso<IMutacoesDeCodigoAppService>.Criar((m, argumentos) => m.Name switch
            {
                // Como o serviço real: cada parte lida sozinha, nula sem leitura conclusiva; a PR só quando pedida.
                nameof(IMutacoesDeCodigoAppService.LerEntregaAsync) => Task.FromResult(new SituacaoDaEntregaDto(
                    FalhaNaLeitura || FalhaNaLeituraDaPr || argumentos[2] is null ? null : new PullRequestDaEntregaDto(EstadoDaPr, HeadLido, DeFork),
                    FalhaNaLeitura || FalhaNaLeituraDaIssue ? null : EstadoDaIssue)),
                nameof(IMutacoesDeCodigoAppService.SolicitarEncaminhamentoParaRevisaoAsync) => Pedir(CatalogoDeAcoes.EncaminharParaRevisao),
                // A prova do efeito no provedor: a branch remota exatamente no commit da ação incerta.
                nameof(IMutacoesDeCodigoAppService.EfeitoConfirmadoAsync) => Task.FromResult(EfeitoConfirmado),
                nameof(IMutacoesDeCodigoAppService.SolicitarDisparoDeCiAsync) => RecusaDoDisparo
                    ? Task.FromException<PedidoDeAcaoDto>(new InvalidOperationException(
                        "A PR #12 não foi criada pelo D.A.N.T.E. na execução E1 (autoria não comprovada); nada foi pedido."))
                    : Pedir(CatalogoDeAcoes.DispararCi),
                _ => throw new NotSupportedException(m.Name)
            });
            Gateway = Falso<IAprovacoesDeAcaoAppService>.Criar((m, _) => m.Name == nameof(IAprovacoesDeAcaoAppService.AprovarPorAutorizacaoPreviaAsync)
                ? Task.FromResult(new DecisaoDeAcaoDto(Aprovacao, null)) : throw new NotSupportedException(m.Name));
            Consumidor = Falso<IConsumidorDeAcoesAprovadas>.Criar((m, argumentos) =>
                Task.FromResult<ExecucaoDeAcaoDto?>(new ExecucaoDeAcaoDto(
                    Ledger.Single(a => a.Id == (Guid)argumentos[1]!).Acao == CatalogoDeAcoes.DispararCi.Nome ? DesfechoDoDisparo
                        : ResultadoDaExecucaoDeAcao.Executada, null)));
        }

        // O pedido entra no ledger como o gateway o gravaria, preso ao head lido agora; só quando o teste quer acompanhar o ledger.
        private Task<PedidoDeAcaoDto> Pedir(DefinicaoDeAcao acao)
        {
            if (RegistrarPedidos) Ledger.Add(Pendente(Execucao, acao, new() { ["head"] = HeadLido, ["issue"] = "7", ["pull_request"] = "12" }));
            return Task.FromResult<PedidoDeAcaoDto>(null!);
        }

        public AutorizacaoPrevia Operacao { get; }
        public Execucao Execucao { get; }
        public IssueDaEsteira Issue { get; }
        public List<AprovacaoDeAcao> Ledger { get; }
        public Falso<IMutacoesDeCodigoAppService> Mutacoes { get; }
        public Falso<IAprovacoesDeAcaoAppService> Gateway { get; }
        public Falso<IConsumidorDeAcoesAprovadas> Consumidor { get; }
        public string HeadLido { get; set; } = Head;
        public EstadoDoPullRequestDeCodigo EstadoDaPr { get; init; } = EstadoDoPullRequestDeCodigo.Aberto;
        public EstadoDoItemDeCodigo EstadoDaIssue { get; init; } = EstadoDoItemDeCodigo.Aberto;
        public bool DeFork { get; init; }
        public bool FalhaNaLeitura { get; init; }
        public bool FalhaNaLeituraDaPr { get; set; }
        public bool FalhaNaLeituraDaIssue { get; init; }
        public bool ComDisparo { get; init; }
        public bool RecusaDoDisparo { get; init; }
        public bool RegistrarPedidos { get; init; }
        public bool? EfeitoConfirmado { get; set; }
        public DesfechoDaDecisaoDeAcao Aprovacao { get; set; } = DesfechoDaDecisaoDeAcao.Aprovada;
        public ResultadoDaExecucaoDeAcao DesfechoDoDisparo { get; init; } = ResultadoDaExecucaoDeAcao.Executada;
        // Com a execução, diz se a leitura do ledger dela falha agora.
        public Func<Guid, bool>? FalhaNoLedger { get; set; }
        // Quanto tempo depois da abertura da PR a esteira e a leitura olham: o tempo do CI não conta para nada.
        public TimeSpan Depois { get; set; }
        public DateTimeOffset Agora => DateTimeOffset.UtcNow + Depois;

        // Issues do mesmo projeto sob outras autorizações (de outro dono, ou encerradas do mesmo dono), com a execução de cada uma.
        public List<(AutorizacaoPrevia Autorizacao, Execucao Execucao, IssueDaEsteira Issue)> Outras { get; } = [];

        public EsteiraAppService Servico => new(
            Falso<IAutorizacaoPreviaRepository>.Criar((m, argumentos) => m.Name switch
            {
                nameof(IAutorizacaoPreviaRepository.ObterPorIdAsync) => Task.FromResult(Outras.Select(o => o.Autorizacao)
                    .FirstOrDefault(a => a.Id == (Guid)argumentos[0]!) ?? Operacao),
                _ => throw new NotSupportedException(m.Name)
            }).Servico,
            Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name switch
            {
                nameof(IIssueDaEsteiraRepository.ObterPorIdAsync) => Task.FromResult<IssueDaEsteira?>(Issue),
                nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync) => Task.FromResult<IReadOnlyList<IssueDaEsteira>>(
                    [Issue, .. Outras.Select(o => o.Issue)]),
                _ => throw new NotSupportedException(m.Name)
            }).Servico,
            Falso<IExecucaoRepository>.Criar((m, argumentos) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult<Execucao?>(Outras.Select(o => o.Execucao).FirstOrDefault(e => e.Id == (Guid)argumentos[0]!) ?? Execucao)
                : throw new NotSupportedException(m.Name)).Servico,
            AprovacoesFalsas().Servico,
            Falso<IFilaDeTrabalho>.Criar((m, _) => m.Name switch
            {
                "get_Agora" => Agora,
                nameof(IFilaDeTrabalho.ListarAtivosAsync) => Task.FromResult<IReadOnlyList<TrabalhoDaFila>>([]),
                _ => throw new NotSupportedException(m.Name)
            }).Servico,
            Nenhum<IReservaDeWorktreeRepository>(),
            Falso<IRoteirosAppService>.Criar((m, _) => m.Name switch
            {
                nameof(IRoteirosAppService.ObterAsync) => Task.FromResult<RoteiroDaExecucaoDto?>(new RoteiroDaExecucaoDto
                {
                    IdExecucao = Execucao.Id, Codigo = Execucao.Codigo, Estado = Execucao.Estado
                }),
                nameof(IRoteirosAppService.ObterRecuperacaoAsync) => Task.FromResult<RecuperacaoPossivelDto?>(null),
                _ => throw new NotSupportedException(m.Name)
            }).Servico,
            Nenhum<Dante.Application.Grupos.ICadastroDeGruposAppService>(),
            Nenhum<ISelecaoDeCandidatasAppService>(),
            Nenhum<IPlanoDaEsteiraAppService>(),
            Nenhum<IPoliticasDaEsteira>(),
            Nenhum<IProvedorDeCodigo>(),
            Mutacoes.Servico,
            Nenhum<IEntregaDoArtefatoAppService>(),
            Gateway.Servico,
            Consumidor.Servico,
            Nenhum<ILiberacaoDoRoteiroAppService>(),
            Falso<IUnitOfWorkDaOrquestracao>.Criar((_, _) => Task.CompletedTask).Servico,
            disparos: ComDisparo ? Falso<IDisparosDeCi>.Criar((_, _) => new DisparoDeCi(Alias, "dante-ci.yml", "dante/")).Servico : null);

        public LeituraDoCiDasPrs Leitura(IAcompanhamentoDeCiAppService ci, SinaisDoCiDasPrs sinais,
            IAutorizacaoPreviaRepository? autorizacoes = null, IIssueDaEsteiraRepository? issues = null, IRegistroDaEsteira? registro = null) => new(
            autorizacoes ?? Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name == nameof(IAutorizacaoPreviaRepository.ListarEmVigorAsync)
                ? Task.FromResult<IReadOnlyList<AutorizacaoPrevia>>([Operacao]) : throw new NotSupportedException(m.Name)).Servico,
            issues ?? Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ListarDoProjetoAsync)
                ? Task.FromResult<IReadOnlyList<IssueDaEsteira>>([Issue]) : throw new NotSupportedException(m.Name)).Servico,
            AprovacoesFalsas().Servico, ci, sinais,
            Falso<IFilaDeTrabalho>.Criar((m, _) => m.Name == "get_Agora" ? Agora : throw new NotSupportedException(m.Name)).Servico,
            Mutacoes.Servico, registro);

        private Falso<IAprovacaoDeAcaoRepository> AprovacoesFalsas() => Falso<IAprovacaoDeAcaoRepository>.Criar((m, argumentos) => m.Name switch
        {
            nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync) => FalhaNoLedger?.Invoke((Guid)argumentos[0]!) == true
                ? Task.FromException<IReadOnlyList<AprovacaoDeAcao>>(new InvalidOperationException("banco fora do ar"))
                : Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>(Ledger.ToArray()),
            nameof(IAprovacaoDeAcaoRepository.ObterPorIdAsync) => Task.FromResult(Ledger.SingleOrDefault(a => a.Id == (Guid)argumentos[0]!)),
            _ => throw new NotSupportedException(m.Name)
        });

        private static T Nenhum<T>() where T : class => Falso<T>.Criar((m, _) => throw new NotSupportedException(m.Name)).Servico;
    }

    private static AprovacaoDeAcao Executada(Execucao execucao, DefinicaoDeAcao acao, Dictionary<string, string> parametros,
        string resultado = "ok") => Encerrada(execucao, acao, parametros, EstadoDaAprovacaoDeAcao.Executada, resultado);

    private static AprovacaoDeAcao Encerrada(Execucao execucao, DefinicaoDeAcao acao, Dictionary<string, string> parametros,
        EstadoDaAprovacaoDeAcao desfecho, string resultado = "ok")
    {
        var (aprovacao, payload) = Pedido(execucao, acao, parametros);
        var agora = DateTimeOffset.UtcNow;
        aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, agora);
        if (desfecho == EstadoDaAprovacaoDeAcao.Aprovada) return aprovacao;
        aprovacao.IniciarExecucao(payload, agora);
        switch (desfecho)
        {
            case EstadoDaAprovacaoDeAcao.Incerto:
                aprovacao.MarcarIncerta("Disparo sem resposta.", null, agora);
                break;
            case EstadoDaAprovacaoDeAcao.Falhou:
                aprovacao.Falhar("sem permissão", agora);
                break;
            default:
                aprovacao.Concluir(resultado, agora);
                break;
        }
        return aprovacao;
    }

    // Pedido gravado, ainda sem decisão.
    private static AprovacaoDeAcao Pendente(Execucao execucao, DefinicaoDeAcao acao, Dictionary<string, string> parametros) =>
        Pedido(execucao, acao, parametros).Aprovacao;

    private static (AprovacaoDeAcao Aprovacao, PayloadDaAcao Payload) Pedido(Execucao execucao, DefinicaoDeAcao acao,
        Dictionary<string, string> parametros)
    {
        var agora = DateTimeOffset.UtcNow;
        var capacidades = acao == CatalogoDeAcoes.EntregarArtefatoDoRoteiro
            ? EntregaDoArtefatoAppService.Capacidades
            : MutacoesDeCodigoAppService.Capacidades(acao);
        // Todo parâmetro do catálogo é obrigatório: os que o teste não fixa recebem um valor válido do tipo.
        var completos = acao.Parametros.ToDictionary(p => p.Nome, p => parametros.GetValueOrDefault(p.Nome) ?? p.Tipo switch
        {
            TipoDeParametroDaAcao.HashSha256 => new string('e', 64),
            TipoDeParametroDaAcao.ShaDeCommit => Head,
            TipoDeParametroDaAcao.NomeDeBranch => p.Nome.Contains("base", StringComparison.Ordinal) ? "main" : Branch,
            TipoDeParametroDaAcao.Email => "dante@example.com",
            TipoDeParametroDaAcao.Inteiro => "1",
            TipoDeParametroDaAcao.ArquivoDeWorkflow => "dante-ci.yml",
            TipoDeParametroDaAcao.Json => "{}",
            _ => "x"
        });
        var payload = PayloadDaAcao.Montar(acao, execucao.Id, null, Alias, capacidades, SolicitanteDaAcao.Dono(Canal, Dono),
            JsonSerializer.Serialize(completos));
        return (AprovacaoDeAcao.Solicitar(payload, execucao, execucao, null, agora), payload);
    }
}
