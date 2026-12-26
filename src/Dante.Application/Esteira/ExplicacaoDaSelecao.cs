using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

// Por que nenhuma Issue da autorização pode começar agora (#470, AD-149), numa linha: o que pede ação do dono vem antes do que só
// espera. Só números e causas fechadas; nenhum texto de Issue entra aqui.
public static class ExplicacaoDaSelecao
{
    private const int NumerosPorCausa = 5;

    public static string SemCandidata(AutorizacaoPrevia autorizacao, IReadOnlyCollection<IssueDaEsteira> assumidas,
        IReadOnlySet<int> jaAssumidas, SelecaoDeCandidatasDto lida)
    {
        ArgumentNullException.ThrowIfNull(autorizacao);
        ArgumentNullException.ThrowIfNull(assumidas);
        ArgumentNullException.ThrowIfNull(jaAssumidas);
        ArgumentNullException.ThrowIfNull(lida);
        var excluidas = lida.Excluidas.Where(e => autorizacao.AdmiteIssue(e.Numero) && !jaAssumidas.Contains(e.Numero)).ToArray();
        var causas = new List<string>();
        // Prontas no provedor, mas com a vez já gasta numa autorização da cadeia: só uma ordem de refazer as devolve.
        Juntar(autorizacao.EhPermanente ? "já tiveram a vez (reaplique status:ready para voltarem)" : "prontas, mas já tiveram a vez (inclua em refazer)", lida.Candidatas.Select(c => c.Identidade.Numero)
            .Where(n => autorizacao.AdmiteIssue(n) && jaAssumidas.Contains(n)).Select(n => $"#{n}"));
        foreach (var grupo in excluidas.Where(e => e.Motivo != MotivoDaExclusaoDaCandidata.DependenciaNaoConcluida)
                     .GroupBy(e => Texto(e.Motivo)).OrderBy(g => g.Key, StringComparer.Ordinal))
            Juntar(grupo.Key, grupo.Select(e => $"#{e.Numero}"));
        Juntar("paradas à espera de uma pessoa", Assumidas(EstadoDaIssueDaEsteira.AguardandoPessoa));
        Juntar("encerradas sem entrega", Assumidas(EstadoDaIssueDaEsteira.Encerrada));
        Juntar("esperam outra Issue", excluidas.Where(e => e.Motivo == MotivoDaExclusaoDaCandidata.DependenciaNaoConcluida)
            .Select(e => $"#{e.Numero} (#{e.Referencia})"));
        return causas.Count == 0 ? "nenhuma Issue elegível" : $"nenhuma Issue elegível; {string.Join("; ", causas)}";

        // Só a última vez de cada Issue: a que recomeçou não está mais parada nem encerrada (#487).
        IEnumerable<string> Assumidas(EstadoDaIssueDaEsteira estado) =>
            assumidas.GroupBy(i => i.Issue).Select(g => g.MaxBy(i => (i.CriadaEm, i.Tentativa))!).Where(i => i.Estado == estado).OrderBy(i => i.Issue).Select(i => $"#{i.Issue}");

        void Juntar(string causa, IEnumerable<string> numeros)
        {
            var todos = numeros.ToArray();
            if (todos.Length == 0) return;
            causas.Add($"{causa}: {string.Join(", ", todos.Take(NumerosPorCausa))}" +
                (todos.Length > NumerosPorCausa ? $" e mais {todos.Length - NumerosPorCausa}" : ""));
        }
    }

    // A mesma explicação como causa fechada, para o marco da seleção (#478, AD-153): a que pede ação do dono vem antes da que só espera.
    // Sem nenhuma causa, nenhuma Issue elegível.
    public static MotivoDaOciosidade Causa(AutorizacaoPrevia autorizacao, IReadOnlyCollection<IssueDaEsteira> assumidas,
        IReadOnlySet<int> jaAssumidas, SelecaoDeCandidatasDto lida)
    {
        ArgumentNullException.ThrowIfNull(autorizacao);
        ArgumentNullException.ThrowIfNull(assumidas);
        ArgumentNullException.ThrowIfNull(jaAssumidas);
        ArgumentNullException.ThrowIfNull(lida);
        var causas = lida.Excluidas.Where(e => autorizacao.AdmiteIssue(e.Numero) && !jaAssumidas.Contains(e.Numero))
            .Select(e => Causa(e.Motivo)).ToHashSet();
        if (lida.Candidatas.Any(c => autorizacao.AdmiteIssue(c.Identidade.Numero) && jaAssumidas.Contains(c.Identidade.Numero)))
            causas.Add(MotivoDaOciosidade.JaTeveAVez);
        var ultimas = assumidas.GroupBy(i => i.Issue).Select(g => g.MaxBy(i => (i.CriadaEm, i.Tentativa))!).ToArray();
        if (ultimas.Any(i => i.Estado == EstadoDaIssueDaEsteira.AguardandoPessoa)) causas.Add(MotivoDaOciosidade.IssuesParadas);
        if (ultimas.Any(i => i.Estado == EstadoDaIssueDaEsteira.Encerrada)) causas.Add(MotivoDaOciosidade.IssuesEncerradas);
        return OrdemDasCausas.FirstOrDefault(causas.Contains, MotivoDaOciosidade.SemIssueElegivel);
    }

    private static readonly MotivoDaOciosidade[] OrdemDasCausas =
    [
        MotivoDaOciosidade.SemAutorizacaoHumana, MotivoDaOciosidade.MarcacoesImpeditivas, MotivoDaOciosidade.DependenciaInvalida,
        MotivoDaOciosidade.JaTeveAVez, MotivoDaOciosidade.IssuesParadas, MotivoDaOciosidade.IssuesEncerradas,
        MotivoDaOciosidade.NaoAvaliadas, MotivoDaOciosidade.DependenciaPendente
    ];

    private static MotivoDaOciosidade Causa(MotivoDaExclusaoDaCandidata motivo) => motivo switch
    {
        MotivoDaExclusaoDaCandidata.DependenciaNaoConcluida => MotivoDaOciosidade.DependenciaPendente,
        MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp or MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano or
            MotivoDaExclusaoDaCandidata.ProvenienciaDaAutorizacaoIndeterminada or MotivoDaExclusaoDaCandidata.HistoricoIncompleto =>
            MotivoDaOciosidade.SemAutorizacaoHumana,
        MotivoDaExclusaoDaCandidata.LabelExigidaAusente or MotivoDaExclusaoDaCandidata.LabelBloqueante or
            MotivoDaExclusaoDaCandidata.StatusAmbiguo => MotivoDaOciosidade.MarcacoesImpeditivas,
        MotivoDaExclusaoDaCandidata.MudouDuranteALeitura or MotivoDaExclusaoDaCandidata.NaoAvaliada => MotivoDaOciosidade.NaoAvaliadas,
        _ => MotivoDaOciosidade.DependenciaInvalida
    };

    private static string Texto(MotivoDaExclusaoDaCandidata motivo) => motivo switch
    {
        MotivoDaExclusaoDaCandidata.AutorizacaoDelegadaPorApp => "label aplicada por um app, reaplique pela sua conta",
        MotivoDaExclusaoDaCandidata.NaoAutorizadaPorHumano or MotivoDaExclusaoDaCandidata.ProvenienciaDaAutorizacaoIndeterminada or
            MotivoDaExclusaoDaCandidata.HistoricoIncompleto => "sem autorização humana comprovada nas labels",
        MotivoDaExclusaoDaCandidata.LabelExigidaAusente or MotivoDaExclusaoDaCandidata.LabelBloqueante or
            MotivoDaExclusaoDaCandidata.StatusAmbiguo => "labels não permitem",
        MotivoDaExclusaoDaCandidata.MudouDuranteALeitura or MotivoDaExclusaoDaCandidata.NaoAvaliada => "não avaliadas nesta leitura",
        _ => "seção de dependências inválida"
    };
}
