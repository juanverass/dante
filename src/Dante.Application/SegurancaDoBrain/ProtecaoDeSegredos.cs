using System.Text.RegularExpressions;
namespace Dante.Application.SegurancaDoBrain;

// Defesa complementar à classificação; referências não resolvem valores no Brain.
public static class ProtecaoDeSegredos
{
    // Tempo linear no tamanho do texto (sem retrocesso): o limite é só a última defesa, e vencido ainda conta como credencial. Ele é de
    // relógio: com 100 ms, a máquina ocupada transformava texto comum em credencial, recusado ou gravado como protegido.
    private const RegexOptions Linear = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly TimeSpan Limite = TimeSpan.FromSeconds(5);
    private static readonly Regex Referencia = new("secret://[A-Za-z0-9_./-]+", Linear, Limite);
    private static readonly Regex Padrao = new(
        @"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,})\b|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|(?:password|senha|token|api[_-]?key|secret)\s*[\""']?\s*[:=]\s*[\""']?[^\s\""',;}]{4,}|://[^/\s:]+:[^/\s@]+@",
        Linear | RegexOptions.IgnoreCase, Limite);
    public static bool ContemSegredo(string? texto)
    {
        if (string.IsNullOrEmpty(texto)) return false;
        // Uma referência explícita não contém a credencial; demais texto continua inspecionado.
        try { return Padrao.IsMatch(Referencia.Replace(texto, "")); }
        catch (RegexMatchTimeoutException) { return true; }
    }
    public static void GarantirSeguro(params string?[] textos)
    {
        if (textos.Any(ContemSegredo)) throw new ArgumentException("Possível credencial detectada. Use uma referência secret://host/NOME; o valor não deve ser capturado.");
    }
    public static string? Redigir(string? texto) => ContemSegredo(texto) ? "[conteúdo protegido]" : texto;
}
