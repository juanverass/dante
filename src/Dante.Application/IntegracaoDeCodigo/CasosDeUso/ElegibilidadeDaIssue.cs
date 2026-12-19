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

    // Quando a Issue entrou na fila pela última vez: a última aplicação de status:ready no histórico.
    public static DateTimeOffset? ProntaDesde(HistoricoDeLabelsDto historico)
    {
        ArgumentNullException.ThrowIfNull(historico);
        return historico.Eventos.Where(e => e.Label == PoliticaDaEsteira.LabelPronta && e.Adicionada).Max(e => (DateTimeOffset?)e.Em);
    }

    // Para cada label de autorização, o último evento dela no histórico completo tem de ser a aplicação por uma conta
    // humana listada na política (por ID, nunca por login), sem GitHub App no meio (#371, AD-91). Remoção posterior,
    // aplicação por App ou bot, conta apagada, conta fora da lista ou histórico incompleto não autorizam
    // (NaoAutorizadaPorHumano). Aplicação por uma GitHub App em nome do autorizador também não (o ator é a pessoa, mas
    // quem agiu foi a App), nem um evento cujo caminho o provedor não informou: ausência não é prova de ação direta.
    // Devolve os autorizadores, ou o motivo da recusa da primeira label que não autoriza.
    //
    // Mesmo autorizada, a Issue só é candidata: Direta não distingue a pessoa na interface de um token OAuth ou pessoal
    // da mesma conta (a CLI gh, um agente com essas credenciais). A autorização humana verificável de uma execução é a
    // aprovação do claim pelo dono no gateway da AD-72, vinculada ao hash da identidade da Issue.
    public static (IReadOnlyList<UsuarioDeCodigoDto>? Autorizadores, MotivoDaExclusaoDaCandidata? Recusa) AutorizadaPorHumano(
        HistoricoDeLabelsDto historico, PoliticaDaEsteira politica)
    {
        ArgumentNullException.ThrowIfNull(historico);
        ArgumentNullException.ThrowIfNull(politica);
        if (!historico.Completo) return (null, MotivoDaExclusaoDaCandidata.HistoricoIncompleto);
        var ordenados = historico.Eventos.OrderBy(e => e.Em).ThenBy(e => e.Id).ToArray();
        var autores = new List<UsuarioDeCodigoDto>();
        foreach (var label in politica.LabelsDeAutorizacao)
        {
            var ultimo = ordenados.LastOrDefault(e => e.Label == label);
            if (ultimo is not { Adicionada: true, Ator: { Humano: true } ator } || !politica.Autorizadores.Contains(ator.Id))
                return (null, MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano);
            switch (ultimo.Proveniencia)
            {
                case ProvenienciaDoEvento.Direta: break;
                case ProvenienciaDoEvento.ViaGitHubApp: return (null, MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp);
                default: return (null, MotivoDaExclusaoDaCandidata.ProvenienciaDaAutorizacaoIndeterminada);
            }
            autores.Add(ator);
        }

        return (autores.DistinctBy(a => a.Id).ToArray(), null);
    }
}
