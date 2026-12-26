using System.Text.RegularExpressions;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #511 (AD-168) na tarefa avulsa de escrita, de ponta a ponta: o driver vê o 401 e o fim do turno é genérico. A tarefa não falha: a
// etapa volta a pronta na mesma tentativa, o trabalho volta à fila sem contar tentativa, mesmo com o aviso ao Telegram expirando, e a
// tarefa retoma sozinha na mesma worktree. Nenhum trecho da credencial chega ao motivo, às mensagens, à fila ou aos logs.
public sealed partial class TarefaPelaFilaEndToEndTests
{
    private const string Segredo = "sk-ant-oat01-SEGREDO-DA-TAREFA-511";

    [PostgreSqlFact]
    public async Task RecusaDeCredencialNaTarefaDeEscritaEsperaSemFalharMesmoComOAvisoExpirandoERetoma()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarCodexDev, 1));
        var codigo = Regex.Match(await a.Send("/tarefa dev @first escrever crie o arquivo", 2), @"E\d+").Value;
        var numero = long.Parse(codigo[1..]);
        var principal = Path.Combine(a.RaizDasWorktrees, "first", codigo);
        var driver = await a.DriverComAsync("turn:crie o arquivo");
        File.WriteAllText(Path.Combine(principal, "metade.txt"), "metade\n");

        // O aviso da espera expira como um timeout do HTTP; a devolução sem tentativa acontece do mesmo jeito.
        a.Api.ExpirarEnvio = texto => texto.Contains("em espera", StringComparison.Ordinal);
        driver.StartOptions!.ProviderError!($"HTTP 401 OAuth token revoked ({Segredo})");
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "Execution error"));

        await PollAsync(async () => await TrabalhoAsync(a.Provider, "telegram:123:2") is
            { Estado: EstadoDoTrabalho.Pendente, UltimoErro: { } erro } && erro.StartsWith(ControleDeContas.AguardandoRenovacao));
        var trabalho = await TrabalhoAsync(a.Provider, "telegram:123:2");
        Assert.Equal(0, trabalho.Tentativas);
        Assert.True(trabalho.DisponivelEm > DateTimeOffset.UtcNow.AddMinutes(4));
        Assert.DoesNotContain(Segredo, trabalho.UltimoErro);
        var emEspera = await ExecucaoAsync(a.Provider, numero);
        Assert.Equal((EstadoDaExecucao.Pendente, EstadoDaEtapa.Pronta, 1),
            (emEspera.Estado, emEspera.Etapas[0].Estado, emEspera.Etapas[0].Tentativa));
        Assert.Null(emEspera.Erro);
        Assert.Null(emEspera.Etapas[0].Erro);
        Assert.DoesNotContain(Segredo, emEspera.Etapas[0].Motivo ?? "");
        // O aviso foi tentado (e expirou) depois da gravação, com o motivo e sem nada do provider.
        var aviso = Assert.Single(a.Api.Expiradas);
        Assert.Contains($"Tarefa {codigo} em espera", aviso);
        Assert.Contains(ControleDeContas.AguardandoRenovacao, aviso);
        Assert.DoesNotContain(Segredo, aviso);
        Assert.DoesNotContain("401", aviso);
        await Eventually(() => driver.Disposed);
        Assert.Contains(a.Logs.Registros, r => r.Contains($"Tarefa {codigo}: credencial recusada pelo provider"));
        Assert.Contains(a.Logs.Registros, r => r.Contains($"Falha ao avisar a espera da tarefa {codigo} (TaskCanceledException)"));

        // A credencial volta a valer: a tarefa retoma sozinha na conferência, na mesma worktree, com o que já estava lá.
        a.Api.ExpirarEnvio = null;
        await Executar(banco, "UPDATE orquestracao.trabalhos_da_fila SET disponivel_em = now() - interval '1 second' " +
            $"WHERE estado = {(int)EstadoDoTrabalho.Pendente}");
        a.Sinal.Sinalizar();
        var retomado = await a.DriverComAsync("turn:crie o arquivo", driver);
        Assert.Equal(principal, retomado.StartOptions!.WorkingDirectory);
        Assert.Equal("metade\n", File.ReadAllText(Path.Combine(principal, "metade.txt")));
        retomado.Emit(new MessageCompletedEvent("m1", "Arquivo criado."));
        retomado.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        var resposta = await a.ProximaAsync();
        Assert.StartsWith($"Tarefa {codigo} ", resposta);
        Assert.Contains("concluída", resposta);
        var final = await ExecucaoAsync(a.Provider, numero);
        Assert.Equal((EstadoDaExecucao.Concluida, EstadoDaEtapa.Concluida, 1),
            (final.Estado, final.Etapas[0].Estado, final.Etapas[0].Tentativa));
        Assert.DoesNotContain(a.Logs.Registros, r => r.Contains(Segredo));
    }
    // A recusa chega já na abertura da sessão de escrita: o driver lança o 401 e o registro devolve a sessão criada. O motivo, na fila e
    // no Telegram, nomeia essa sessão em vez de "em abertura", e a tarefa espera sem falhar nem contar tentativa.
    [PostgreSqlFact]
    public async Task RecusaDeCredencialNaAberturaDaTarefaDeEscritaNomeiaASessao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarCodexDev, 1));
        a.Drivers.Configure = d => d.StartFailure = new InvalidOperationException($"HTTP 401 Unauthorized ({Segredo})");
        var codigo = Regex.Match(await a.Send("/tarefa dev @first escrever crie o arquivo", 2), @"E\d+").Value;
        var numero = long.Parse(codigo[1..]);

        await PollAsync(async () => await TrabalhoAsync(a.Provider, "telegram:123:2") is
            { Estado: EstadoDoTrabalho.Pendente, UltimoErro: { } erro } && erro.StartsWith(ControleDeContas.AguardandoRenovacao));
        var trabalho = await TrabalhoAsync(a.Provider, "telegram:123:2");
        Assert.Equal(0, trabalho.Tentativas);
        RecusaDeCredencialNaRetomadaTests.AssertSessaoDaAbertura(trabalho.UltimoErro!);
        var emEspera = await ExecucaoAsync(a.Provider, numero);
        Assert.Equal((EstadoDaExecucao.Pendente, EstadoDaEtapa.Pronta, 1),
            (emEspera.Estado, emEspera.Etapas[0].Estado, emEspera.Etapas[0].Tentativa));
        var aviso = await a.ProximaAsync();
        Assert.Contains($"Tarefa {codigo} em espera", aviso);
        RecusaDeCredencialNaRetomadaTests.AssertSessaoDaAbertura(aviso);
        Assert.DoesNotContain(a.Logs.Registros, r => r.Contains(Segredo));
    }
}
