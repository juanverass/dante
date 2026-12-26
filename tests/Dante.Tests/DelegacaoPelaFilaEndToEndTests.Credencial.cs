using System.Text.Json.Nodes;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Worker.Sessions;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #511 (AD-168) na retomada da /tarefa depois das delegações: a sessão da própria tarefa recebe o 401 pelo driver e o fim do turno é
// genérico ("Execution error"). A tarefa não falha: a etapa da retomada volta a pronta na mesma tentativa, o trabalho volta à fila sem
// contar tentativa, o dono vê a espera sem nada do provider, e a retomada roda de novo sozinha, sem repetir as delegações.
public sealed partial class DelegacaoPelaFilaEndToEndTests
{
    private const string Segredo = "sk-ant-oat01-SEGREDO-DA-RETOMADA-511";

    [PostgreSqlFact]
    public async Task RecusaDeCredencialNaRetomadaDaOrigemEsperaSemFalharNemRepetirAsDelegacoes()
    {
        await using var a = await Ambiente.CriarAsync();
        var codigo = await a.OrigemAsync();
        a.Iniciar();
        await a.OrigemDelegaAsync();
        var filha = await a.DriverAsync(c => c.StartsWith("turn:Delegação", StringComparison.Ordinal));
        Assert.True((bool)JsonNode.Parse(await a.EntregarAsync(filha, Json))!["registrado"]!);
        Responder(filha, "Entregue.");

        var retomada = await a.DriverAsync(c => c.StartsWith("turn:Retomada da tarefa", StringComparison.Ordinal));
        retomada.StartOptions!.ProviderError!($"HTTP 401 Unauthorized ({Segredo})");
        retomada.Emit(new TurnCompletedEvent(AgentTurnOutcome.Failed, "Execution error"));

        var aviso = await a.Api.ProximaAsync();
        Assert.StartsWith($"Tarefa {codigo} em espera (a retomada depois das delegações). {ControleDeContas.AguardandoRenovacao}", aviso);
        // A sessão que recebeu a recusa é a da retomada, já aberta (não "em abertura").
        Assert.Contains("na sessão ", aviso);
        Assert.DoesNotContain("em abertura", aviso);
        Assert.DoesNotContain(Segredo, aviso);
        Assert.DoesNotContain("401", aviso);
        var emEspera = $"FROM orquestracao.trabalhos_da_fila WHERE id_execucao = '{a.IdOrigem}' AND estado = {(int)EstadoDoTrabalho.Pendente} " +
            $"AND tentativas = 0 AND ultimo_erro LIKE '{ControleDeContas.AguardandoRenovacao}%' AND ultimo_erro NOT LIKE '%{Segredo}%' " +
            "AND disponivel_em > now() + interval '4 minutes'";
        await Eventually(async () => await a.Escalar($"SELECT count(*) {emEspera}") == 1);
        Assert.Equal(EstadoDaExecucao.Pendente, await a.EstadoDaOrigemAsync());
        var numero = long.Parse(codigo[1..]);
        var etapa = (await ExecucaoAsync(a.Provider, numero)).Etapas.Single(e => e.Numero == 2);
        Assert.Equal((EstadoDaEtapa.Pronta, 1), (etapa.Estado, etapa.Tentativa));
        Assert.Null(etapa.Erro);
        Assert.DoesNotContain(Segredo, etapa.Motivo ?? "");

        // A credencial volta a valer na conferência: a retomada roda de novo, sem repetir a delegação, e conclui.
        await Executar(a.Banco, "UPDATE orquestracao.trabalhos_da_fila SET disponivel_em = now() - interval '1 second' " +
            $"WHERE id_execucao = '{a.IdOrigem}' AND estado = {(int)EstadoDoTrabalho.Pendente}");
        var outra = await a.DriverAsync(c => c.StartsWith("turn:Retomada da tarefa", StringComparison.Ordinal), depoisDe: retomada);
        Responder(outra, "Resposta final");
        Assert.StartsWith($"Tarefa {codigo}, retomada com 1 delegação(ões):\nResposta final", await a.Api.ProximaAsync());
        await Eventually(async () => await a.EstadoDaOrigemAsync() == EstadoDaExecucao.Concluida);
        var final = (await ExecucaoAsync(a.Provider, numero)).Etapas.Single(e => e.Numero == 2);
        Assert.Equal((EstadoDaEtapa.Concluida, 1), (final.Estado, final.Tentativa));
        Assert.Equal(1, a.Drivers.Created.Count(d => d.Calls.Any(c => c.StartsWith("turn:Delegação", StringComparison.Ordinal))));
        Assert.Equal(1L, await a.Escalar($"SELECT count(*) FROM orquestracao.execucoes WHERE tipo = {(int)TipoDeExecucao.Delegada}"));
        Assert.Equal(1L, await a.Escalar("SELECT count(*) FROM orquestracao.delegacoes"));
        Assert.Equal(0L, await a.Escalar($"SELECT count(*) FROM orquestracao.trabalhos_da_fila WHERE ultimo_erro LIKE '%{Segredo}%'"));
    }
}
