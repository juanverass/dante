using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Coordenacao;
using Dante.Worker.Execucoes;
using Dante.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dante.Tests;

// #423 (AD-134): os agentes da atualização da PR pelo roteiro da execução, no Worker. Sem dependência de pé, nenhuma sessão
// abre e o motivo volta; o veredito da revisão vai a um destino fixado pelo orquestrador, nunca ao ledger das etapas.
public sealed class AgentesDaAtualizacaoDaPrNoRoteiroTests
{
    private const string Canal = "cli-local";
    private const long Dono = 990;
    private static readonly string Hash = new('e', 64);
    private static readonly DateTimeOffset Inicio = AutorizacaoPreviaDominioTests.Quando.AddHours(1);

    private static readonly WorktreePlanejada Worktree = new("@dante", "/repos/dante", "/wt/dante/E7", "dante/e7", new string('a', 40));

    [Fact]
    public async Task SemIssueEntregueSemAutorizacaoOuSemRoteiroNenhumaSessaoAbreEOMotivoVolta()
    {
        var execucao = new Execucao(7, TipoDeExecucao.Tarefa, Canal, Dono, "{}", "x", Inicio, Guid.NewGuid());
        var completa = Autorizacao(AutorizacaoPrevia.AcoesAutorizaveis);
        var semAtualizacao = Autorizacao(AutorizacaoPrevia.AcoesAutorizaveis.Where(a => a != CatalogoDeAcoes.AtualizarBranch.Nome));
        var casos = new (IssueDaEsteira? Issue, AutorizacaoPrevia Autorizacao, string Motivo)[]
        {
            (null, completa, "não é de uma Issue entregue"),
            (Entregue(semAtualizacao, execucao), semAtualizacao, "não cobre a atualização da PR"),
            (Entregue(completa, execucao), completa, "não tem roteiro registrado")
        };
        foreach (var (issue, autorizacao, motivo) in casos)
        {
            await using var provider = Servicos(issue, autorizacao);
            var agentes = new AgentesDaAtualizacaoDaPrNoRoteiro(provider.GetRequiredService<IServiceScopeFactory>(),
                () => throw new InvalidOperationException("nenhuma sessão deveria abrir"),
                NullLogger<AgentesDaAtualizacaoDaPrNoRoteiro>.Instance);
            foreach (var papel in new[] { PapelNaAtualizacao.Implementador, PapelNaAtualizacao.Revisor })
                Assert.Contains(motivo, await agentes.ImpedimentoAsync(execucao.Id, papel));
            var rodada = await agentes.ResolverConflitoAsync(new PedidoDeResolucaoDeConflitoDto(execucao.Id, Worktree, 500,
                new string('b', 40), new string('c', 40), ["a.txt"]));
            Assert.False(rodada.Iniciada);
            Assert.Contains(motivo, rodada.Falha);
            var pedido = new PedidoDeRevisaoDaAtualizacaoDto(execucao.Id, Worktree, 500, new string('b', 40), new string('c', 40), Hash,
                ["a.txt"]) { Diferencas = Diferencas() };
            var revisao = await agentes.RevisarAsync(pedido);
            Assert.False(revisao.Aprovada);
            Assert.Equal(Hash, revisao.HashRevisado);
            Assert.Contains(motivo, revisao.Falha);
            // Sem as diferenças, o revisor confinado não teria como comparar: nenhuma sessão abre.
            var semDiferencas = await agentes.RevisarAsync(pedido with { Diferencas = null });
            Assert.False(semDiferencas.Aprovada);
            Assert.Contains("não trouxe as diferenças", semDiferencas.Falha);
        }
    }

    // O Worker conduz o passo: entrega ao caso de uso a entrada/saída das suas sessões, só para aquela chamada, e devolve o avanço
    // dele. Nenhum tipo do Worker implementa porta da Application, e o caso de uso composto não recebe agentes de nenhum registro.
    [Fact]
    public async Task WorkerConduzOPassoEntregandoAsSessoesSoParaAChamada()
    {
        var execucao = new Execucao(7, TipoDeExecucao.Tarefa, Canal, Dono, "{}", "x", Inicio, Guid.NewGuid());
        var idIssue = Guid.NewGuid();
        AgentesDaAtualizacaoDaPr? recebidos = null;
        var atualizacao = Falso<Dante.Application.Esteira.IAtualizacaoDaPrAppService>.Criar((m, argumentos) =>
        {
            if (m.Name != nameof(Dante.Application.Esteira.IAtualizacaoDaPrAppService.AvancarAsync) || argumentos.Length != 3)
                throw new NotSupportedException(m.Name);
            Assert.Equal(idIssue, (Guid)argumentos[0]!);
            recebidos = (AgentesDaAtualizacaoDaPr?)argumentos[1];
            return Task.FromResult(new Dante.Application.Esteira.AvancoDaAtualizacaoDto(
                Dante.Application.Esteira.TipoDePassoDaAtualizacao.Nada, "conduzido", false));
        });
        var autorizacao = Autorizacao(AutorizacaoPrevia.AcoesAutorizaveis);
        await using var provider = Servicos(null, autorizacao, atualizacao.Servico);
        var agentes = new AgentesDaAtualizacaoDaPrNoRoteiro(provider.GetRequiredService<IServiceScopeFactory>(),
            () => throw new InvalidOperationException("nenhuma sessão deveria abrir"),
            NullLogger<AgentesDaAtualizacaoDaPrNoRoteiro>.Instance);

        Assert.Equal("conduzido", (await agentes.AvancarAsync(idIssue)).Motivo);
        // A condução entregue é a deste Worker: sem Issue entregue, o impedimento vem dele, e nenhuma sessão abre.
        Assert.NotNull(recebidos);
        Assert.Contains("não é de uma Issue entregue", await recebidos.ImpedimentoAsync(execucao.Id, PapelNaAtualizacao.Implementador));
        Assert.False((await recebidos.ResolverConflitoAsync(new PedidoDeResolucaoDeConflitoDto(execucao.Id, Worktree, 500,
            new string('b', 40), new string('c', 40), ["a.txt"]))).Iniciada);
        Assert.DoesNotContain(typeof(AgentesDaAtualizacaoDaPrNoRoteiro).GetInterfaces(),
            i => i.Assembly == typeof(AgentesDaAtualizacaoDaPr).Assembly);
    }

    [Fact]
    public void VereditoDaAtualizacaoValeSoNaPrimeiraEntregaERecusaOInvalido()
    {
        var destino = Destino();
        Assert.Equal((0, 1, Hash), (destino.Estado.Rodada, destino.Estado.RodadasDeRevisaoMaximas, destino.Estado.HashDoArtefato));
        Assert.Contains("#500", destino.Estado.InstrucaoHumana);
        Assert.Throws<ArgumentException>(() => destino.Entregar(new(VereditoDeRevisao.RequerCorrecoes, "corrija", [])));
        Assert.Throws<ArgumentException>(() => destino.Entregar(new(VereditoDeRevisao.Aprovado, " ", [])));
        Assert.Throws<ArgumentException>(() => destino.Entregar(new(VereditoDeRevisao.Aprovado,
            "token ghp_" + new string('A', 36), [])));
        Assert.Null(destino.Registrado);

        var primeiro = destino.Entregar(new(VereditoDeRevisao.RequerCorrecoes, "perdeu um lado", ["README"]));
        Assert.False(primeiro.JaRegistrado);
        Assert.True(destino.Entregar(new(VereditoDeRevisao.RequerCorrecoes, "perdeu um lado", ["README"])).JaRegistrado);
        Assert.Throws<InvalidOperationException>(() => destino.Entregar(new(VereditoDeRevisao.Aprovado, "ok", [])));
        Assert.Equal(VereditoDeRevisao.RequerCorrecoes, destino.Registrado!.Veredito);
    }

    [Fact]
    public async Task CanalDaRevisaoDaAtualizacaoEntregaNoDestinoENuncaNoLedgerDasEtapas()
    {
        var roteiros = new RoteirosFalso();
        await using var provider = new ServiceCollection().AddSingleton<IRoteirosAppService>(roteiros)
            .AddSingleton<IGatewayDeFerramentas, GatewayDeFerramentas>().BuildServiceProvider();
        using var ferramentas = new FerramentasDeCoordenacao(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<FerramentasDeCoordenacao>.Instance);
        var destino = Destino();
        var escopo = new EscopoDaRevisaoDto(Guid.NewGuid(), "E7", Guid.Empty, 0, Hash) { Destino = destino };
        var servidor = Assert.Single(await ferramentas.ForSessionAsync("S1", new SessionStartRequest(1, AgentKind.Codex,
            JobExecutionContext.Repository("@dante", "/wt/dante/E7"), RegisteredAgent: Revisor(escopo),
            Observer: new ObservadorNulo())));
        await using (var cliente = await ConectarAsync(servidor.Arguments[^1]))
        {
            await Escrever(cliente, new { token = servidor.Environment[ServidorMcpDeCoordenacao.VariavelDoToken] });
            await Escrever(cliente, new { nome = "estado_da_execucao", argumentos = new { } });
            var estado = JsonNode.Parse(Texto(await LerAsync(cliente)))!;
            Assert.Equal(0, (int)estado["rodada"]!);
            await Escrever(cliente, new { nome = "entregar_resultado", argumentos = new { veredito = "aprovado", resumo = "dois lados" } });
            Assert.True((bool)JsonNode.Parse(Texto(await LerAsync(cliente)))!["registrado"]!);
            await Escrever(cliente, new
            {
                nome = "entregar_resultado",
                argumentos = new { veredito = "requer_correcoes", resumo = "mudei de ideia", itens = new[] { "x" } }
            });
            Assert.Contains("já foi registrado", Texto(await LerAsync(cliente)));
        }
        Assert.Empty(roteiros.Chamadas);
        Assert.Equal((VereditoDeRevisao.Aprovado, "dois lados"), (destino.Registrado!.Veredito, destino.Registrado.Resumo));
        ferramentas.EndSession("S1");
    }

    [Fact]
    public void PromptDaResolucaoLevaTodosOsArquivosComoDado()
    {
        var arquivos = Enumerable.Range(0, 300).Select(i => $"pasta/ação-{i:000}.txt").ToArray();
        var prompt = AgentesDaAtualizacaoDaPrNoRoteiro.PromptDaResolucao(Roteiro(), Participante(),
            new PedidoDeResolucaoDeConflitoDto(Guid.NewGuid(), Worktree, 500, new string('b', 40), new string('c', 40), arquivos));
        Assert.Contains("em 300 arquivo(s)", prompt);
        Assert.All(arquivos, arquivo => Assert.Contains($"\"{arquivo}\"", prompt));
    }

    private static DiferencasDaResolucaoDto Diferencas() => new(new string('d', 40),
        new DiferencaDto(["M a.txt"], "diff --git a/a.txt b/a.txt\n-base\n+da PR\n", false),
        new DiferencaDto(["M a.txt"], "diff --git a/a.txt b/a.txt\n-base\n+da principal\n", false),
        new DiferencaDto(["M a.txt"], "diff --git a/a.txt b/a.txt\n-<<<<<<<\n+da PR e da principal\n", false));

    private static DestinoDoVereditoDaAtualizacao Destino() =>
        new(Roteiro(), new PedidoDeRevisaoDaAtualizacaoDto(Guid.NewGuid(), Worktree, 500, new string('b', 40), new string('c', 40),
            Hash, ["a.txt"]));

    private static RoteiroDaExecucaoDto Roteiro() => new() { Codigo = "E7", NomeDoGrupo = "eng", NumeroDaVersaoDoGrupo = 1 };

    private static ParticipanteDaExecucaoDto Participante() => new("implementador", "claude-dev", Guid.NewGuid(), 1, Hash, true, null);

    private static ServiceProvider Servicos(IssueDaEsteira? issue, AutorizacaoPrevia autorizacao,
        Dante.Application.Esteira.IAtualizacaoDaPrAppService? atualizacao = null)
    {
        var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ObterDaExecucaoAsync)
            ? Task.FromResult(issue) : throw new NotSupportedException(m.Name));
        var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((m, _) => m.Name == nameof(IAutorizacaoPreviaRepository.LerAtualAsync)
            ? Task.FromResult<AutorizacaoPrevia?>(autorizacao) : throw new NotSupportedException(m.Name));
        var fila = Falso<IFilaDeTrabalho>.Criar((m, _) => m.Name == "get_Agora" ? Inicio.AddMinutes(5) : throw new NotSupportedException(m.Name));
        var roteiros = Falso<IRoteirosAppService>.Criar((m, _) => m.Name == nameof(IRoteirosAppService.ObterAsync)
            ? Task.FromResult<RoteiroDaExecucaoDto?>(null) : throw new NotSupportedException(m.Name));
        var servicos = new ServiceCollection().AddSingleton(issues.Servico).AddSingleton(autorizacoes.Servico)
            .AddSingleton(fila.Servico).AddSingleton(roteiros.Servico);
        if (atualizacao is not null) servicos.AddSingleton(atualizacao);
        return servicos.BuildServiceProvider();
    }

    private static IssueDaEsteira Entregue(AutorizacaoPrevia autorizacao, Execucao execucao)
    {
        var issue = new IssueDaEsteira(autorizacao, execucao, 7, Inicio);
        issue.RegistrarPullRequest(500, Inicio);
        issue.Entregar(Inicio);
        return issue;
    }

    private static AutorizacaoPrevia Autorizacao(IEnumerable<string> acoes)
    {
        var autorizacao = AutorizacaoPreviaDominioTests.Nova("@dante", Canal, Dono, acoes);
        autorizacao.Confirmar(Canal, Dono, autorizacao.Hash, AutorizacaoPreviaDominioTests.Quando);
        return autorizacao;
    }

    private static AgenteDaSessao Revisor(EscopoDaRevisaoDto escopo) =>
        new("codex-rev", new VersaoDoAgenteDto
        {
            Id = Guid.NewGuid(), Numero = 1,
            Configuracao = new ConfiguracaoDoAgente(AgentKind.Codex, AgentPermissionProfile.Plan, AgentPermissionProfile.Plan, false,
                capacidades: [CapacidadeDoAgente.Revisar], repositorios: ["*"]),
            HashDaConfiguracao = Hash
        })
        {
            TetoDaExecucao = AgentPermissionProfile.Plan, LeituraConfinada = true, EscopoDaRevisao = escopo
        };

    private static string Texto(string? resposta) => (string)JsonNode.Parse(resposta!)!["content"]![0]!["text"]!;

    private static async Task<NamedPipeClientStream> ConectarAsync(string nome)
    {
        var cliente = new NamedPipeClientStream(".", nome, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await cliente.ConnectAsync(10_000);
        return cliente;
    }

    private static async Task Escrever(Stream pipe, object mensagem)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(mensagem) + "\n");
        await pipe.WriteAsync(bytes);
        await pipe.FlushAsync();
    }

    private static async Task<string?> LerAsync(Stream pipe)
    {
        var linha = new StringBuilder();
        var buffer = new byte[1];
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await pipe.ReadAsync(buffer, prazo.Token) == 1)
        {
            if (buffer[0] == '\n') return Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(linha.ToString()));
            linha.Append((char)buffer[0]);
        }
        return linha.Length == 0 ? null : linha.ToString();
    }

    private sealed class ObservadorNulo : IAgentSessionEventSink
    {
        public Task PublishAsync(AgentSessionSnapshot session, AgentEvent agentEvent, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
