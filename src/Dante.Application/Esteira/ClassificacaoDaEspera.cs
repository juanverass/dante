using System.Text.RegularExpressions;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

// Por que uma Issue em andamento espera vaga, e de qual provedor (#478, AD-153). Nenhum: ela não espera vaga (agentes trabalhando,
// decisão do dono, ação em execução).
public sealed record EsperaDaIssue(MotivoDaOciosidade Motivo, AgentKind? Provedor = null)
{
    public static readonly EsperaDaIssue Nenhuma = new(MotivoDaOciosidade.Nenhum);
}

// Classifica o motivo que os produtores gravam de fato: o andamento que a decisão da esteira anota na Issue (a espera por credencial
// chega sem o prefixo "na fila:", as outras com ele) e o último erro do trabalho na fila, vindo da guarda das contas, da distribuição
// justa, das worktrees ou do host. Recusa de capacidade, de confinamento ou de vaga não é cota.
public static class ClassificacaoDaEspera
{
    private const string NaFila = "na fila: ";

    // O andamento anotado na Issue, com o último erro do trabalho que espera a credencial (de onde vem o provedor).
    public static EsperaDaIssue DoAndamento(string? andamento, string? erroDaCredencial = null)
    {
        if (string.IsNullOrWhiteSpace(andamento)) return EsperaDaIssue.Nenhuma;
        if (andamento.StartsWith(ControleDeContas.AguardandoRenovacao, StringComparison.Ordinal))
            return new(MotivoDaOciosidade.Credencial, Provedor(erroDaCredencial) ?? Provedor(andamento));
        return andamento.StartsWith(NaFila, StringComparison.Ordinal) ? DaFila(andamento[NaFila.Length..]) : EsperaDaIssue.Nenhuma;
    }

    // O último erro de um trabalho pendente na fila.
    public static EsperaDaIssue DaFila(string? erro)
    {
        if (string.IsNullOrWhiteSpace(erro)) return EsperaDaIssue.Nenhuma;
        var provedor = Provedor(erro);
        if (erro.Contains(ControleDeContas.AguardandoRenovacao, StringComparison.Ordinal)) return new(MotivoDaOciosidade.Credencial, provedor);
        // O limite real do provider fecha a conta até o reset, também no retrato da distribuição justa ("Aguardando vaga: a conta …
        // atingiu o limite"); a admissão por cota diz "conta X: <leitura>".
        if (erro.Contains("atingiu o limite do provider", StringComparison.Ordinal) || CotaDaConta().IsMatch(erro))
            return new(MotivoDaOciosidade.Cota, provedor);
        if (erro.Contains("vaga(s) da conta", StringComparison.Ordinal)) return new(MotivoDaOciosidade.Vaga, provedor);
        // Limite de sessões do projeto e de worktrees de escrita: vagas que não são de um provedor.
        if (erro.Contains("sessão(ões) de agente", StringComparison.Ordinal) || erro.Contains("capacidade de worktrees", StringComparison.Ordinal) ||
            erro.Contains("execuções de escrita", StringComparison.Ordinal))
            return new(MotivoDaOciosidade.Vaga);
        if (erro.Contains("espaço em disco", StringComparison.OrdinalIgnoreCase)) return new(MotivoDaOciosidade.Disco);
        // A autorização pausada ou vencida é decisão do dono, não vaga.
        if (erro.StartsWith("autorização pausada", StringComparison.Ordinal) ||
            erro.StartsWith(IssueDaEsteira.SemAutorizacao, StringComparison.Ordinal)) return EsperaDaIssue.Nenhuma;
        return new(MotivoDaOciosidade.Outro, provedor);
    }

    private static AgentKind? Provedor(string? texto) =>
        texto is not null && Conta().Match(texto) is { Success: true } m && Enum.TryParse<AgentKind>(m.Groups[1].Value, out var p) ? p : null;

    private static readonly Regex ExpressaoDaConta =
        new(@"\bconta (Claude|Codex)\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex ExpressaoDaCotaDaConta =
        new(@"^conta (Claude|Codex): ", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static Regex Conta() => ExpressaoDaConta;

    private static Regex CotaDaConta() => ExpressaoDaCotaDaConta;
}
