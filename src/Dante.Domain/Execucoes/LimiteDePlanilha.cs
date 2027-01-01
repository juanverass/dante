using System.Globalization;
using System.Text.RegularExpressions;

namespace Dante.Domain.Execucoes;

// Limite de escrita numa planilha dentro de uma autorização por projeto (#430, AD-130): a planilha (alias do cadastro e o ID estável do
// provedor que ele tinha na proposta: o alias removido e reutilizado para outra planilha não herda o limite), o retângulo em que
// a escrita precisa caber, na forma canônica 'Aba'!A1:B2, e o máximo de células de um pedido. Vive só no conteúdo canônico da
// autorização, preso ao hash dela: mudar qualquer limite é propor outra.
public sealed partial record LimiteDePlanilha
{
    // O mesmo teto de uma escrita na planilha (PlanilhasAppService.MaximoDeCelulasPorEscrita).
    public const int TetoDeCelulas = 200;
    public const int MaximoPorAutorizacao = 20;
    private const int MaximoDeLinhas = 10_000_000;
    private const int MaximoDeColunas = 18_278;
    private const int TamanhoMaximoDoId = 512;

    public LimiteDePlanilha(string alias, string idDaPlanilha, string intervalo, int maximoDeCelulas)
    {
        if (alias is null || !FormatoDoAlias().IsMatch(alias))
            throw new ArgumentException("Alias de planilha inválido no limite.", nameof(alias));
        if (string.IsNullOrWhiteSpace(idDaPlanilha) || idDaPlanilha.Length > TamanhoMaximoDoId || idDaPlanilha.Trim() != idDaPlanilha ||
            idDaPlanilha.Any(char.IsControl))
            throw new ArgumentException("ID de planilha inválido no limite.", nameof(idDaPlanilha));
        if (!TentarLer(intervalo, out var retangulo) || retangulo.ToString() != intervalo)
            throw new ArgumentException("O intervalo do limite precisa ser um retângulo com a aba, na forma 'Aba'!A1:B2.", nameof(intervalo));
        if (maximoDeCelulas is < 1 or > TetoDeCelulas)
            throw new ArgumentException($"O máximo de células por escrita vai de 1 a {TetoDeCelulas}.", nameof(maximoDeCelulas));
        Alias = alias;
        IdDaPlanilha = idDaPlanilha;
        Intervalo = intervalo;
        MaximoDeCelulas = maximoDeCelulas;
    }

    public string Alias { get; }
    public string IdDaPlanilha { get; }
    public string Intervalo { get; }
    public int MaximoDeCelulas { get; }

    // A escrita pedida cabe por inteiro: mesma planilha (o alias e o ID estável dela), mesma aba, retângulo dentro do limite e no máximo
    // as células dele. Intervalo fora da forma canônica não cabe em nenhum limite.
    public bool Cobre(string? alias, string? idDaPlanilha, string? intervalo)
    {
        if (!string.Equals(alias, Alias, StringComparison.Ordinal) || !string.Equals(idDaPlanilha, IdDaPlanilha, StringComparison.Ordinal))
            return false;
        return CobrePeloAlias(alias, intervalo);
    }

    // Só o que o payload do pedido carrega (alias e intervalo), sem o ID: é a condição necessária que a regra do domínio confere ao aprovar.
    // O ID vive no instantâneo do pedido, e quem executa confere Cobre com ele.
    internal bool CobrePeloAlias(string? alias, string? intervalo)
    {
        if (!string.Equals(alias, Alias, StringComparison.Ordinal) || !TentarLer(intervalo, out var pedido)) return false;
        TentarLer(Intervalo, out var limite);
        return pedido.Aba == limite.Aba && pedido.Linha >= limite.Linha && pedido.LinhaFinal <= limite.LinhaFinal &&
               pedido.Coluna >= limite.Coluna && pedido.ColunaFinal <= limite.ColunaFinal && pedido.Celulas <= MaximoDeCelulas;
    }

    // Linhas e colunas de um intervalo na forma canônica; nulo fora dela.
    internal static (long Linhas, long Colunas)? DimensoesDoIntervalo(string? intervalo) => TentarLer(intervalo, out var retangulo)
        ? (retangulo.LinhaFinal - retangulo.Linha + 1L, retangulo.ColunaFinal - retangulo.Coluna + 1L)
        : null;

    private readonly record struct Retangulo(string Aba, int Linha, int Coluna, int LinhaFinal, int ColunaFinal)
    {
        public long Celulas => (long)(LinhaFinal - Linha + 1) * (ColunaFinal - Coluna + 1);

        public override string ToString()
        {
            var inicio = Endereco(Linha, Coluna);
            return $"'{Aba.Replace("'", "''", StringComparison.Ordinal)}'!" +
                   (Linha == LinhaFinal && Coluna == ColunaFinal ? inicio : inicio + ":" + Endereco(LinhaFinal, ColunaFinal));
        }
    }

    private static bool TentarLer(string? texto, out Retangulo retangulo)
    {
        retangulo = default;
        if (texto is null || FormaCanonica().Match(texto) is not { Success: true } m) return false;
        var aba = m.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
        var (linha, coluna) = (Numero(m.Groups[3].Value), Coluna(m.Groups[2].Value));
        var (linhaFinal, colunaFinal) = m.Groups[4].Success ? (Numero(m.Groups[5].Value), Coluna(m.Groups[4].Value)) : (linha, coluna);
        if (aba.Length == 0 || linha < 1 || linhaFinal < linha || colunaFinal < coluna || linhaFinal > MaximoDeLinhas ||
            colunaFinal > MaximoDeColunas) return false;
        retangulo = new Retangulo(aba, linha, coluna, linhaFinal, colunaFinal);
        return true;
    }

    private static int Numero(string texto) => int.Parse(texto, NumberStyles.None, CultureInfo.InvariantCulture);

    private static int Coluna(string letras)
    {
        var indice = 0;
        foreach (var letra in letras) indice = indice * 26 + (letra - 'A' + 1);
        return indice;
    }

    private static string Endereco(int linha, int coluna)
    {
        var nome = "";
        for (var resto = coluna; resto > 0; resto = (resto - 1) / 26) nome = (char)('A' + (resto - 1) % 26) + nome;
        return nome + linha.ToString(CultureInfo.InvariantCulture);
    }

    // Mesmo formato do alias do cadastro de planilhas.
    [GeneratedRegex("^[a-z][a-z0-9_-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex FormatoDoAlias();

    [GeneratedRegex("^'((?:[^']|'')+)'!([A-Z]{1,3})([1-9][0-9]{0,7})(?::([A-Z]{1,3})([1-9][0-9]{0,7}))?$", RegexOptions.CultureInvariant)]
    private static partial Regex FormaCanonica();
}
