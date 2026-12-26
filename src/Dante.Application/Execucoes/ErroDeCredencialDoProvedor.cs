using System.Text.RegularExpressions;

namespace Dante.Application.Execucoes;

// Recusa da credencial da conta pelo provider (#511, AD-168): HTTP 401, authentication_failed ou "OAuth token revoked", na mensagem
// de erro do assistant, no result ou num erro da sessão. Não é falha do trabalho nem limite: a conta espera a credencial e o passo
// volta à fila. A classificação é por texto e independe do limite: o mesmo texto pode trazer as duas coisas, e nenhuma apaga a outra.
// Só textos de erro do provider passam por aqui (nunca a saída do agente), e nada do texto vai para o motivo da espera.
public static class ErroDeCredencialDoProvedor
{
    // O 401 só conta como status de uma resposta HTTP/API: depois de HTTP (com ou sem versão e "status"), "API Error", status, code,
    // error ou response (com até quatro sinais entre eles, como ": " ou "\":"), ou seguido de Unauthorized. Inteiro (nem 4010, nem
    // 1401, nem 401.5) e com qualquer pontuação final ("HTTP 401."). Um 401 solto ("erro na linha 401", "versão 2.1.401") não é recusa.
    // Também authentication_failed (com _, espaço ou -) e o token OAuth revogado pelo provider.
    private static readonly Regex Padrao = new(
        @"(?<![\p{L}\p{N}])(?:https?(?:/[\d.]+)?(?:\s+(?:status|error))?|api(?:[ _-]error)?|(?:status|response|error)(?:[ _-]?code)?|code)" +
        @"[\s""':=,(\[#]{1,4}401(?![\p{L}\p{N}]|[.,]\d)|" +
        @"(?<![\p{L}\p{N}.,])401(?![\p{L}\p{N}]|[.,]\d)[\s:-]*unauthorized|" +
        @"(?<![\p{L}\p{N}])authentication[ _-]failed(?![\p{L}\p{N}])|" +
        @"oauth token (?:has been )?revoked",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // Indicador que o driver junta ao texto quando a recusa veio por um campo estruturado (error=authentication_failed) com texto
    // que não a nomeia, para que o registro e a fila a reconheçam pelo mesmo critério.
    public const string Indicador = "recusa de credencial do provider";

    public static bool Parece(string? erro) => erro is { Length: > 0 } && (Padrao.IsMatch(erro) ||
        erro.Contains(Indicador, StringComparison.Ordinal));
}
