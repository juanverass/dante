using System.Text.RegularExpressions;

namespace Dante.Application.Execucoes;

// Erro real de limite devolvido pelo provider no fim de um turno (#344): 429, limite de uso, cota excedida. A forma do
// texto muda entre versões das ferramentas dos agentes, então a classificação é por padrões conhecidos e conservadora:
// sem correspondência, o turno é uma falha comum (a fila segue as regras de sempre). Correspondência só autoriza a
// continuidade a registrar a saturação e trocar; nunca aprova nada.
public static class ErroDeLimiteDoProvedor
{
    private static readonly Regex Padrao = new(
        @"\b429\b|too many requests|rate[ _-]?limit|usage[ _-]?limit|quota (?:exceeded|exhausted)|insufficient[ _-]quota|" +
        @"limit (?:reached|exceeded)|hit your (?:usage )?limit|limite de uso",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static bool Parece(string? erro) => erro is { Length: > 0 } && Padrao.IsMatch(erro);
}
