using System.Text;
using System.Text.RegularExpressions;

namespace Dante.Application.IntegracaoDeCodigo;

// Toda string do plano que sai para um adaptador passa por aqui (#361; na Application desde a #362, para que a CLI e o
// endpoint remoto produzam o mesmo contrato v1): no texto, no JSON servido e de novo no JSON recebido pela CLI remota.
// Idempotente. Duas defesas, além da sanitização do título pela AD-80 e de os motivos dos gates serem texto do próprio
// D.A.N.T.E.:
// * terminal: remove caracteres de controle (C0, C1, ESC das sequências ANSI), controles bidirecionais e de largura
//   zero; quebras de linha e tabulações viram espaço, então nenhum dado forja linhas, cores ou cursor no terminal;
// * credenciais: redige formas reconhecíveis de segredo (tokens do GitHub e de providers, Bearer, chave privada PEM,
//   senha em connection string, token de cliente da CLI remota) caso alguma apareça por engano num texto lido.
public static class SanitizacaoDoPlano
{
    public const string Redigido = "[redigido]";

    private static readonly TimeSpan Limite = TimeSpan.FromMilliseconds(200);

    private static readonly (Regex Padrao, string Troca)[] Segredos =
    [
        (new(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|$)",
            RegexOptions.CultureInvariant, Limite), Redigido),
        (new(@"\b(?:gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,})", RegexOptions.CultureInvariant, Limite), Redigido),
        (new(@"\bsk-(?:ant-)?[A-Za-z0-9_-]{16,}", RegexOptions.CultureInvariant, Limite), Redigido),
        (new(@"\bdcli_[A-Za-z0-9_-]{16,}", RegexOptions.CultureInvariant, Limite), Redigido),
        (new(@"(?i)\bbearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.CultureInvariant, Limite), "Bearer " + Redigido),
        (new(@"(?i)\b(password|pwd|senha)(\s*=\s*)[^;\s""']+", RegexOptions.CultureInvariant, Limite), "$1$2" + Redigido)
    ];

    public static string Texto(string? valor)
    {
        if (string.IsNullOrEmpty(valor)) return valor ?? "";
        var redigido = valor;
        foreach (var (padrao, troca) in Segredos)
        {
            try
            {
                redigido = padrao.Replace(redigido, troca);
            }
            catch (RegexMatchTimeoutException)
            {
                return Redigido;
            }
        }

        var limpo = new StringBuilder(redigido.Length);
        foreach (var caractere in redigido)
        {
            if (caractere is '\n' or '\r' or '\t') limpo.Append(' ');
            else if (!char.IsControl(caractere) && !Invisivel(caractere)) limpo.Append(caractere);
        }
        return limpo.ToString();
    }

    public static string? TextoOuNulo(string? valor) => valor is null ? null : Texto(valor);

    // Controles bidirecionais (U+202A–U+202E, U+2066–U+2069), marcas e espaços de largura zero e BOM.
    private static bool Invisivel(char caractere) =>
        (int)caractere is >= 0x200B and <= 0x200F or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069
            or 0x2028 or 0x2029 or 0xFEFF;
}
