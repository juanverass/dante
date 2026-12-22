using System.Globalization;
using System.Text.Json;

namespace Dante.Application.Execucoes;

// Prioridade da Issue no ledger (#500, AD-166): a posição da label na política (menor vem antes), a mesma da OrdemDaEsteira. A
// esteira a grava no evento ExecucaoCriada da execução que cria; a retomada continua a mesma execução e leva a mesma. Pedido de
// pessoa e execução sem Issue não a têm. A fila a lê da raiz da execução, sem consultar o GitHub.
public static class PrioridadeDaIssue
{
    public const string Chave = "prioridadeDaIssue";
    // Maior que qualquer posição de label na política: limita o que a leitura aceita.
    public const int Maxima = 999_999;

    public static string Formatar(int prioridade)
    {
        if (prioridade is < 0 or > Maxima) throw new ArgumentOutOfRangeException(nameof(prioridade), "Prioridade da Issue inválida.");
        return prioridade.ToString(CultureInfo.InvariantCulture);
    }

    // Dados do evento de criação; nulo quando a execução não tem Issue ou o valor não é uma prioridade válida.
    public static int? Ler(string? dados)
    {
        if (string.IsNullOrWhiteSpace(dados)) return null;
        try
        {
            using var documento = JsonDocument.Parse(dados);
            return documento.RootElement.ValueKind == JsonValueKind.Object &&
                   documento.RootElement.TryGetProperty(Chave, out var valor) && valor.ValueKind == JsonValueKind.String &&
                   int.TryParse(valor.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var prioridade) &&
                   prioridade <= Maxima
                ? prioridade : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
