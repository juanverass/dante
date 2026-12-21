using System.Text.RegularExpressions;

namespace Dante.Application.Execucoes;

// Erro real de limite devolvido pelo provider no fim de um turno (#344): 429, limite de uso, cota excedida. A forma do
// texto muda entre versões das ferramentas dos agentes, então a classificação é por padrões conhecidos e conservadora:
// sem correspondência, o turno é uma falha comum (a fila segue as regras de sempre). Correspondência só autoriza a
// continuidade a registrar a saturação e trocar; nunca aprova nada.
//
// O Claude informa a janela no texto (#494, AD-158): "You've hit your 5-hour limit", "weekly limit", às vezes com o nome do
// modelo ("weekly Opus limit"). Só janelas e modelos conhecidos entram entre "hit your" e "limit"; a palavra limit é exigida
// inteira em todos os ramos (limitations não é limite), sem perder os códigos já conhecidos (rate_limit_error).
public static class ErroDeLimiteDoProvedor
{
    // Fronteira de token: nenhuma letra nem dígito, de qualquer caixa, colado ao termo; espaço, pontuação, `_` e `-` separam.
    // Não há emenda por mudança de caixa: um identificador só é aceito quando é um código conhecido escrito por inteiro
    // (RateLimitError, ApiRateLimitError, UsageLimitReached, rate_limit_exceeded), com a fronteira depois do sufixo. Assim
    // limitations, sublimit, SubLimit, misusage, limit2 e qualquer outra palavra colada a limit ficam de fora.
    private const string Inicio = @"(?<![\p{L}\p{N}])";
    private const string Fim = @"(?![\p{L}\p{N}])";
    private const string Sep = "[ _-]?";
    private const string Codigo = "(?:" + Sep + "(?:error|exceeded|reached))?";
    private const string Qualificador =
        @"(?:usage|weekly|daily|session|(?:5|five)[ -]hours?|(?:opus|sonnet|haiku|fable|claude)(?: [0-9]+(?:\.[0-9]+)?)?) ";

    private static readonly Regex Padrao = new(
        @"\b429\b|too many requests|" +
        Inicio + "(?:api" + Sep + ")?rate" + Sep + "(?:limits?|limited)" + Codigo + Fim + "|" +
        Inicio + "usage" + Sep + "limits?" + Codigo + Fim + "|" +
        @"quota (?:exceeded|exhausted)|insufficient[ _-]quota|" +
        Inicio + "limits? (?:reached|exceeded)" + Fim + "|" +
        Inicio + "hit your (?:" + Qualificador + "){0,3}limits?" + Fim + "|limite de uso",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static bool Parece(string? erro) => erro is { Length: > 0 } && Padrao.IsMatch(erro);
}
