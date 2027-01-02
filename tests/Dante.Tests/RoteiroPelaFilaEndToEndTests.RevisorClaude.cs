using System.Text.RegularExpressions;
using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Worker.Coordenacao;
using Dante.Worker.Sessions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #518 (AD-173): um agente Claude no papel de revisor, pela fila, com a revisão autorizada pelo host.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    private static readonly ConfinamentoDeEscrita RevisaoDoClaude = new([], [AgentKind.Claude]);
    private const string CriarClaudeRev = "/agente criar claude-rev driver=claude model=opus capacidades=revisar repos=@first\nRevise.";
    private const string GrupoComRevisorClaude = "/grupo criar eng roteiro=implementar:dev,revisar:rev,aprovar rodadas=0 repos=@first\n" +
        "dev=codex-dev escrita: implementa\nrev=claude-rev: revisa";

    // A cópia do login do host vai ao sandbox da revisão: curta, a revisão espera sem sessão, sem falhar e sem gastar tentativa.
    // Com o login válido, o Claude revisa em leitura confinada, só com o dante_coordenacao, e o veredito leva ao gate.
    [PostgreSqlFact]
    public async Task ClaudeAutorizadoRevisaDepoisDeEsperarACredencial()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco, confinamento: RevisaoDoClaude);
        var credencial = new CredencialQueEncurta();
        a.Contas = new ControleDeContas(new Dictionary<AgentKind, OpcoesDaConta>
        {
            [AgentKind.Claude] = new(), [AgentKind.Codex] = new()
        }, new CotasFalsas(), credencial);
        await a.IniciarAsync();
        await AtivarGrupoComRevisorClaudeAsync(a);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var numero = long.Parse(codigo[1..]);
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.WriteAllText(Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt"), "pronto\n");
        credencial.Curta = true;
        Concluir(implementador, "Pronto.");

        await EsperarAsync(banco, "SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE " +
            $"estado = {(int)EstadoDoTrabalho.Pendente} AND ultimo_erro LIKE '%{ControleDeContas.AguardandoRenovacao}%'", 1);
        Assert.Single(a.Drivers.Created);
        Assert.Equal(EstadoDaExecucao.EmExecucao, (await ExecucaoAsync(a.Provider, numero)).Estado);

        credencial.Curta = false;
        await ReconsultarAsync(a, banco);
        var revisor = await a.DriverAsync(c => c.StartsWith("turn:Revisão da rodada 0"), implementador);
        Assert.Same(AgentDriverCapabilities.Claude, revisor.Capabilities);
        Assert.Equal((true, false, AgentPermissionProfile.Plan, implementador.StartOptions.WorkingDirectory),
            (revisor.StartOptions!.LeituraConfinada, revisor.StartOptions.EscritaConfinada, revisor.StartOptions.Profile,
                revisor.StartOptions.WorkingDirectory));
        var servidor = Assert.Single(revisor.StartOptions.ToolServers!);
        Assert.Equal([ServidorMcpDeCoordenacao.EntregarResultado], servidor.PreAuthorizedTools!);
        Assert.NotNull(servidor.Confinado);
        await EntregarAsync(revisor, "aprovado", "pronto", []);
        Concluir(revisor, "Aprovado.");
        await a.MensagemAsync(m => m.Contains("aguarda sua decisão"));
        Assert.Equal([(0, VereditoDeRevisao.Aprovado)], (await a.VereditosAsync(codigo)).Select(v => (v.Rodada, v.Veredito)));
    }

    // Sem a autorização, o grupo nem é aceito; revogada depois do cadastro, a revisão falha sem abrir sessão.
    [PostgreSqlFact]
    public async Task RevisaoDoClaudeSemAutorizacaoNaoEAceitaNemAbreSessao()
    {
        await using (var banco = await FilaAsync())
        await using (var semAutorizacao = await Ambiente.CriarAsync(banco, confinamento: new ConfinamentoDeEscrita([AgentKind.Claude])))
        {
            await semAutorizacao.IniciarAsync();
            await semAutorizacao.Send(CriarDev, 1);
            await semAutorizacao.Send(CriarClaudeRev, 2);
            Assert.Contains(ConfinamentoDeEscrita.RecusaDaRevisao, await semAutorizacao.Send(GrupoComRevisorClaude, 3));
        }

        await using var outro = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(outro, confinamento: RevisaoDoClaude,
            confinamentoDaExecucao: ConfinamentoDeEscrita.Padrao);
        await a.IniciarAsync();
        await AtivarGrupoComRevisorClaudeAsync(a);
        var codigo = Regex.Match(await a.Send("/grupo eng @first crie o arquivo", 10), @"E\d+").Value;
        var implementador = await a.DriverAsync(c => c.StartsWith("turn:Tarefa do grupo eng"));
        File.WriteAllText(Path.Combine(implementador.StartOptions!.WorkingDirectory, "a.txt"), "pronto\n");
        Concluir(implementador, "Pronto.");
        await a.MensagemAsync(m => m.Contains(codigo) && m.Contains("falhou"));
        Assert.Single(a.Drivers.Created);
    }

    private static async Task AtivarGrupoComRevisorClaudeAsync(Ambiente a)
    {
        Assert.Contains("criado (v1)", await a.Send(CriarDev, 1));
        Assert.Contains("criado (v1)", await a.Send(CriarClaudeRev, 2));
        var criado = await a.Send(GrupoComRevisorClaude, 3);
        Assert.Contains("Grupo eng criado (v1)", criado);
        var comando = criado.Split('\n').Single(l => l.StartsWith("Para usá-la", StringComparison.Ordinal));
        Assert.Contains("v1 ativada", await a.Send(comando[comando.IndexOf("/grupo ativar", StringComparison.Ordinal)..], 4));
    }
}
