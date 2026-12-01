namespace Dante.Application.IntegracaoDeCodigo;

// Gates de label e de autorização humana da política da esteira (#346, Epic #334 D3). Funções puras sobre dados já
// lidos e conferidos; nenhuma ausência autoriza.
public static class ElegibilidadeDaIssue
{
    // Labels atuais: todas as exigidas, nenhuma bloqueante e exatamente uma status:* (backlog.md: toda Issue aberta e
    // executável tem exatamente um status; duas são inconsistência, e a Issue não segue).
    public static MotivoDaExclusaoDaCandidata? Labels(IReadOnlyCollection<string> labels, PoliticaDaEsteira politica)
    {
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(politica);
        if (politica.LabelsBloqueantes.Any(labels.Contains)) return MotivoDaExclusaoDaCandidata.LabelBloqueante;
        if (labels.Count(l => l.StartsWith(PoliticaDaEsteira.PrefixoDeStatus, StringComparison.Ordinal)) != 1)
            return labels.Contains(PoliticaDaEsteira.LabelPronta)
                ? MotivoDaExclusaoDaCandidata.StatusAmbiguo
                : MotivoDaExclusaoDaCandidata.LabelExigidaAusente;
        return politica.LabelsExigidas.All(labels.Contains) ? null : MotivoDaExclusaoDaCandidata.LabelExigidaAusente;
    }

    // Para cada label de autorização, o último evento dela no histórico completo tem de ser a aplicação por uma conta
    // humana listada na política (por ID, nunca por login). Remoção posterior, aplicação por App ou bot, conta apagada,
    // conta fora da lista ou histórico incompleto não autorizam. Devolve os autorizadores, ou null.
    public static IReadOnlyList<UsuarioDeCodigoDto>? AutorizadaPorHumano(HistoricoDeLabelsDto historico, PoliticaDaEsteira politica)
    {
        ArgumentNullException.ThrowIfNull(historico);
        ArgumentNullException.ThrowIfNull(politica);
        if (!historico.Completo) return null;
        var ordenados = historico.Eventos.OrderBy(e => e.Em).ThenBy(e => e.Id).ToArray();
        var autores = new List<UsuarioDeCodigoDto>();
        foreach (var label in PoliticaDaEsteira.LabelsDeAutorizacao)
        {
            var ultimo = ordenados.LastOrDefault(e => e.Label == label);
            if (ultimo is not { Adicionada: true, Ator: { Humano: true } ator } || !politica.Autorizadores.Contains(ator.Id))
                return null;
            autores.Add(ator);
        }

        return autores.DistinctBy(a => a.Id).ToArray();
    }
}
