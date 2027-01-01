using System.Text;

namespace Dante.Application.Comum;

// Valor de fora (outro agente, sistema externo) dentro de um bloco de dado não confiável de um prompt: vira um literal de
// string JSON numa linha só. Aspas e barra invertida são escapadas (o valor não fecha o literal), quebras de linha
// (inclusive U+0085, U+2028 e U+2029) e demais controles viram \n, \r, \t ou \uXXXX (o valor não começa linha nova, onde
// ficam os marcadores) e < e > viram \u003C e \u003E (nenhum marcador de abertura ou fechamento sobrevive dentro do
// valor). O escape é explícito e reversível: um leitor JSON devolve o texto original. Nulo vira o literal null.
public static class LiteralNaoConfiavel
{
    public static string Codificar(string? valor)
    {
        if (valor is null) return "null";
        var literal = new StringBuilder(valor.Length + 2).Append('"');
        foreach (var c in valor)
            literal.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '<' or '>' or '\u0085' or '\u2028' or '\u2029' or < ' ' or '\u007F' => $"\\u{(int)c:X4}",
                _ => c.ToString()
            });
        return literal.Append('"').ToString();
    }
}
