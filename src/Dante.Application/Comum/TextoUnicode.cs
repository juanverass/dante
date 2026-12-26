using System.Text;

namespace Dante.Application.Comum;

// Texto que vai ao banco precisa ser UTF-16 válido: o Npgsql recusa codificar em UTF-8 um substituto isolado. Cortar
// por posição pode partir um par (emoji, letras fora do plano básico) e deixar meio caractere; um texto de fora pode
// já chegar com um substituto solto. Todo corte de texto persistido passa por aqui.
internal static class TextoUnicode
{
    // Substituto solto vira o caractere de substituição; pares íntegros ficam como estão.
    public static string Valido(string texto)
    {
        ArgumentNullException.ThrowIfNull(texto);
        if (!TemSubstitutoSolto(texto)) return texto;
        var valido = new StringBuilder(texto.Length);
        foreach (var caractere in texto.EnumerateRunes()) valido.Append(caractere.ToString());
        return valido.ToString();
    }

    // O PostgreSQL não aceita U+0000 em text: o caractere nulo vira o de substituição (não some, para não juntar as partes
    // vizinhas), além dos substitutos soltos. Quem grava texto de fora inspeciona segredos de novo depois disto.
    public const char Nulo = '\0';

    public static string Persistivel(string texto)
    {
        var valido = Valido(texto);
        return valido.Contains(Nulo, StringComparison.Ordinal) ? valido.Replace(Nulo, '\uFFFD') : valido;
    }

    // Até maximo unidades UTF-16 sem partir um par: se o corte cai entre as duas metades, recua uma posição.
    public static string Cortar(string texto, int maximo)
    {
        ArgumentNullException.ThrowIfNull(texto);
        ArgumentOutOfRangeException.ThrowIfNegative(maximo);
        if (texto.Length <= maximo) return texto;
        var fim = maximo > 0 && char.IsHighSurrogate(texto[maximo - 1]) && char.IsLowSurrogate(texto[maximo]) ? maximo - 1 : maximo;
        return texto[..fim];
    }

    private static bool TemSubstitutoSolto(string texto)
    {
        for (var i = 0; i < texto.Length; i++)
        {
            if (char.IsHighSurrogate(texto[i]) && i + 1 < texto.Length && char.IsLowSurrogate(texto[i + 1])) i++;
            else if (char.IsSurrogate(texto[i])) return true;
        }
        return false;
    }
}
