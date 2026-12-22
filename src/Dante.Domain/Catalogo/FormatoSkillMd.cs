using Dante.Domain.Execucoes;

namespace Dante.Domain.Catalogo;

// Lê o SKILL.md de uma pasta de skill (AD-115): cabeçalho entre linhas "---" com name e description, uma chave por linha
// e o valor na mesma linha (aspas simples ou duplas em volta são tiradas), seguido das instruções em Markdown. Qualquer
// outra chave é recusada, não ignorada: allowed-tools, model, permissões ou hooks mudariam o que o agente pode fazer, e
// uma skill só traz instruções.
public static class FormatoSkillMd
{
    private static readonly string[] Chaves = ["name", "description"];

    public static ConteudoDaSkill Ler(string skillMd, IEnumerable<ArquivoDeApoioDaSkill> arquivos)
    {
        ArgumentNullException.ThrowIfNull(skillMd);
        var linhas = skillMd.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (linhas.Length == 0 || linhas[0].TrimEnd() != "---")
            throw new ArgumentException("O SKILL.md precisa começar com o cabeçalho entre linhas \"---\" (name e description).");
        var valores = new Dictionary<string, string>(StringComparer.Ordinal);
        var fim = -1;
        for (var indice = 1; indice < linhas.Length; indice++)
        {
            var linha = linhas[indice].TrimEnd();
            if (linha == "---")
            {
                fim = indice;
                break;
            }
            if (linha.Trim().Length == 0) continue;
            var separador = linha.IndexOf(':');
            if (separador <= 0 || char.IsWhiteSpace(linha[0]))
                throw new ArgumentException($"Linha {indice + 1} do cabeçalho do SKILL.md não é \"chave: valor\".");
            var chave = linha[..separador].Trim();
            if (!Chaves.Contains(chave, StringComparer.Ordinal))
                throw new ArgumentException(
                    $"O cabeçalho do SKILL.md só aceita name e description; {ChaveRecusada(chave, indice + 1)} foi recusada. " +
                    "Uma skill traz só instruções e não muda ferramentas, permissões nem modelo.");
            var valor = SemAspas(linha[(separador + 1)..].Trim());
            if (valor.Length == 0 || valor is "|" or ">" or "|-" or ">-")
                throw new ArgumentException($"{chave} no SKILL.md precisa de um valor na mesma linha.");
            if (!valores.TryAdd(chave, valor))
                throw new ArgumentException($"{chave} aparece mais de uma vez no SKILL.md.");
        }
        if (fim < 0) throw new ArgumentException("O cabeçalho do SKILL.md não foi fechado com \"---\".");
        if (!valores.TryGetValue("name", out var nome) || !valores.TryGetValue("description", out var descricao))
            throw new ArgumentException("O SKILL.md precisa de name e description no cabeçalho.");
        Skill.ValidarNome(nome);
        return new ConteudoDaSkill(nome, descricao, string.Join('\n', linhas[(fim + 1)..]), arquivos);
    }

    // A chave recusada só é repetida na mensagem se a InspecaoDeCredenciais (AD-145) não vê credencial nela; senão a
    // mensagem aponta só a linha, sem ecoar o valor.
    private static string ChaveRecusada(string chave, int linha) =>
        InspecaoDeCredenciais.EmTexto(chave) is null ? $"a chave \"{chave}\"" : $"a chave da linha {linha} (possível credencial)";

    private static string SemAspas(string valor) =>
        valor.Length >= 2 && (valor[0], valor[^1]) is ('"', '"') or ('\'', '\'') ? valor[1..^1] : valor;
}
