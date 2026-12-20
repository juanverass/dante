namespace Dante.Application.IntegracaoDeCi;

// Últimos diagnósticos por PR, em memória: servem para ver a evolução, não para decidir, e um reinício os apaga. O CI é a fonte; as
// execuções antigas continuam no provedor.
public sealed class HistoricoDeDiagnosticosDeCi
{
    private const int PorPr = 5;
    private const int MaximoDePrs = 200;
    private readonly object gate = new();
    private readonly Dictionary<(string Alias, int Pr), List<ResumoDoDiagnosticoDeCiDto>> porPr = [];

    // Os anteriores a este. O mesmo commit com as mesmas categorias só atualiza o horário.
    internal IReadOnlyList<ResumoDoDiagnosticoDeCiDto> Registrar(string alias, int pr, ResumoDoDiagnosticoDeCiDto novo)
    {
        lock (gate)
        {
            if (!porPr.TryGetValue((alias, pr), out var lista))
            {
                if (porPr.Count >= MaximoDePrs) porPr.Remove(porPr.MinBy(p => p.Value[0].ObtidoEm).Key);
                porPr[(alias, pr)] = lista = [];
            }
            if (lista.Count > 0 && lista[0].Sha == novo.Sha && lista[0].Categorias.SequenceEqual(novo.Categorias)) lista.RemoveAt(0);
            var anteriores = lista.ToArray();
            lista.Insert(0, novo);
            if (lista.Count > PorPr) lista.RemoveAt(PorPr);
            return anteriores;
        }
    }
}
