using System.Text.RegularExpressions;

namespace Dante.Application.IntegracaoDeCodigo;

// Gramática fechada da seção de dependências (backlog.md: "## Dependências" com "Depende de: #N" ou "Nenhuma."; o
// formulário de Issue gera "### Dependências"). O corpo é texto não confiável: daqui só saem números, nunca instrução.
//
// Fail closed em tudo que não é inequívoco:
// * sem a seção, ou com a seção repetida, não há declaração;
// * sem nenhuma referência, só "Nenhuma" ou "Nenhuma." declara que não há dependência; qualquer outro texto é ambíguo;
// * toda referência na seção conta, inclusive no meio de uma frase ("pode avançar em paralelo com #311" exige a #311);
// * referência a outro repositório (dono/repo#N ou link) não é conferida por esta porta: Externas;
// * a própria Issue, número fora da faixa ou mais que o máximo não deixam a Issue seguir.
public static class DependenciasDaIssue
{
    public const int MaximoDeDependencias = 20;
    private static readonly TimeSpan Limite = TimeSpan.FromMilliseconds(250);

    private static readonly Regex Cabecalho = new(@"^ {0,3}#{2,3}[ \t]+depend[eê]ncias[ \t]*:?[ \t]*#*[ \t]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limite);
    private static readonly Regex OutroCabecalho = new(@"^ {0,3}#{1,6}([ \t]|$)", RegexOptions.CultureInvariant, Limite);
    private static readonly Regex Link = new(@"https?://(?:www\.)?github\.com/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/(?:issues|pull)/(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limite);
    private static readonly Regex Cruzada = new(@"(?<![\w/.-])([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)#(\d+)",
        RegexOptions.CultureInvariant, Limite);
    private static readonly Regex Local = new(@"(?<![\w/&#])#(\d+)(?!\w)", RegexOptions.CultureInvariant, Limite);
    private static readonly Regex Nenhuma = new(@"^(?:[-*+][ \t]+)?nenhuma\.?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limite);

    public static DeclaracaoDeDependencias Extrair(string? corpo, string nomeCompleto, int numeroDaIssue)
    {
        try
        {
            return ExtrairSemLimite(corpo ?? string.Empty, nomeCompleto, numeroDaIssue);
        }
        catch (RegexMatchTimeoutException)
        {
            return DeclaracaoDeDependencias.Com(SituacaoDasDependencias.Ambiguas);
        }
    }

    private static DeclaracaoDeDependencias ExtrairSemLimite(string corpo, string nomeCompleto, int numeroDaIssue)
    {
        var linhas = corpo.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var inicios = Enumerable.Range(0, linhas.Length).Where(i => Cabecalho.IsMatch(linhas[i])).ToArray();
        if (inicios.Length == 0) return DeclaracaoDeDependencias.Com(SituacaoDasDependencias.NaoDeclaradas);
        if (inicios.Length > 1) return DeclaracaoDeDependencias.Com(SituacaoDasDependencias.Ambiguas);

        var secao = linhas.Skip(inicios[0] + 1).TakeWhile(l => !OutroCabecalho.IsMatch(l)).ToArray();
        var texto = string.Join('\n', secao);
        var numeros = new List<int>();
        var externa = false;
        var invalida = false;

        void Anotar(string repositorio, string numero)
        {
            if (!string.Equals(repositorio, nomeCompleto, StringComparison.OrdinalIgnoreCase)) externa = true;
            else if (int.TryParse(numero, System.Globalization.NumberStyles.None,
                         System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0) numeros.Add(n);
            else invalida = true;
        }

        texto = Link.Replace(texto, m =>
        {
            Anotar(m.Groups[1].Value, m.Groups[2].Value);
            return " ";
        });
        texto = Cruzada.Replace(texto, m =>
        {
            Anotar(m.Groups[1].Value, m.Groups[2].Value);
            return " ";
        });
        texto = Local.Replace(texto, m =>
        {
            Anotar(nomeCompleto, m.Groups[1].Value);
            return " ";
        });

        if (invalida) return DeclaracaoDeDependencias.Com(SituacaoDasDependencias.Ambiguas);
        if (externa) return DeclaracaoDeDependencias.Com(SituacaoDasDependencias.Externas);
        if (numeros.Count == 0)
        {
            var restante = secao.Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            return restante is [var unica] && Nenhuma.IsMatch(unica)
                ? DeclaracaoDeDependencias.Com(SituacaoDasDependencias.Nenhuma)
                : DeclaracaoDeDependencias.Com(restante.Length == 0
                    ? SituacaoDasDependencias.NaoDeclaradas
                    : SituacaoDasDependencias.Ambiguas);
        }

        var distintos = numeros.Distinct().Order().ToArray();
        if (distintos.Contains(numeroDaIssue))
            return new DeclaracaoDeDependencias(SituacaoDasDependencias.AutoDependencia, [], numeroDaIssue);
        return distintos.Length > MaximoDeDependencias
            ? DeclaracaoDeDependencias.Com(SituacaoDasDependencias.Demais)
            : new DeclaracaoDeDependencias(SituacaoDasDependencias.Declaradas, distintos);
    }
}
