using System.Globalization;

namespace Dante.Application.Esteira;

// Uma Issue que pode ocupar a vaga: nova (da seleção) ou retomada (encerrada por fim de sessão, AD-144). Prioridade é a posição da
// label na política (menor vem antes); NaFilaDesde é quando a retomada foi encerrada, gravado no ledger.
public sealed record OpcaoDaEsteira(int Issue, int Prioridade, bool Retomada, DateTimeOffset? NaFilaDesde = null)
{
    // Issues abertas e autorizadas que dependem desta, direta ou indiretamente.
    public int Destrava { get; init; }
    // PR entregue que a revisão humana devolveu à fila de correção (#240, AD-165): disputa a vaga pela prioridade, como Issue nova.
    public bool Devolvida { get; init; }
}

// Orquestracao:Esteira:EsperaMaximaDaRetomadaMinutos (#464, AD-147): quanto uma retomada espera na fila antes de passar à frente de
// qualquer prioridade. Ausente, 6 horas.
public sealed record OpcoesDaOrdemDaEsteira(int EsperaMaximaDaRetomadaMinutos = 360)
{
    public const int MaximoEmMinutos = 7 * 24 * 60;

    public TimeSpan EsperaMaxima => TimeSpan.FromMinutes(EsperaMaximaDaRetomadaMinutos);

    public void Validar()
    {
        if (EsperaMaximaDaRetomadaMinutos is < 1 or > MaximoEmMinutos)
            throw new ArgumentException($"Orquestracao:Esteira:EsperaMaximaDaRetomadaMinutos vai de 1 a {MaximoEmMinutos}.");
    }
}

// A ordem única entre retomada e Issue nova (#464, AD-147). Função pura: com o mesmo ledger, a mesma seleção e o mesmo relógio, a mesma
// ordem, inclusive depois de um reinício.
public static class OrdemDaEsteira
{
    // 1. a retomada que esperou o máximo, a mais antiga primeiro; 2. prioridade da política; 3. no empate, a retomada, que já tem
    // trabalho pago; 4. a que destrava mais; 5. o número.
    public static IReadOnlyList<OpcaoDaEsteira> Ordenar(IEnumerable<OpcaoDaEsteira> opcoes, DateTimeOffset agora, TimeSpan esperaMaxima)
    {
        ArgumentNullException.ThrowIfNull(opcoes);
        return opcoes
            .OrderByDescending(o => EsperouOMaximo(o, agora, esperaMaxima))
            .ThenBy(o => EsperouOMaximo(o, agora, esperaMaxima) ? o.NaFilaDesde : null)
            .ThenBy(o => o.Prioridade)
            .ThenByDescending(o => o.Retomada)
            .ThenByDescending(o => o.Destrava)
            .ThenBy(o => o.Issue)
            .ToArray();
    }

    public static bool EsperouOMaximo(OpcaoDaEsteira opcao, DateTimeOffset agora, TimeSpan esperaMaxima)
    {
        ArgumentNullException.ThrowIfNull(opcao);
        return opcao is { Retomada: true, NaFilaDesde: { } desde } && agora - desde >= esperaMaxima;
    }

    // Quantas Issues bloqueadas cada número destrava, seguindo as dependências declaradas. Bloqueadas: Issue aberta e autorizada →
    // dependências declaradas. Ilegíveis: números que a seleção leu e não encontrou. Quem está num ciclo, depende de Issue ilegível
    // ou de outra impedida, direta ou indiretamente, nunca fica livre: não conta nem leva adiante. O que não está no mapa
    // (declaração ilegível, Issue não autorizada) não conta.
    public static IReadOnlyDictionary<int, int> Destravadas(IReadOnlyDictionary<int, IReadOnlyList<int>> bloqueadas, IEnumerable<int> numeros,
        IEnumerable<int>? ilegiveis = null)
    {
        ArgumentNullException.ThrowIfNull(bloqueadas);
        ArgumentNullException.ThrowIfNull(numeros);
        var dependentes = new Dictionary<int, List<int>>();
        foreach (var (issue, dependencias) in bloqueadas)
            foreach (var dependencia in dependencias.Distinct())
            {
                if (!dependentes.TryGetValue(dependencia, out var lista)) dependentes[dependencia] = lista = [];
                lista.Add(issue);
            }
        var impedidas = Impedidas(bloqueadas, dependentes, ilegiveis ?? []);
        var resultado = new Dictionary<int, int>();
        foreach (var numero in numeros.Distinct())
        {
            var vistos = new HashSet<int>();
            var fila = new Queue<int>([numero]);
            while (fila.TryDequeue(out var atual))
                foreach (var dependente in dependentes.GetValueOrDefault(atual) ?? [])
                    if (dependente != numero && !impedidas.Contains(dependente) && vistos.Add(dependente)) fila.Enqueue(dependente);
            resultado[numero] = vistos.Count;
        }
        return resultado;
    }

    // As que nunca ficam livres: os membros de ciclo, os números ilegíveis e, por propagação, todas as que dependem deles.
    private static HashSet<int> Impedidas(IReadOnlyDictionary<int, IReadOnlyList<int>> bloqueadas,
        Dictionary<int, List<int>> dependentes, IEnumerable<int> ilegiveis)
    {
        var impedidas = bloqueadas.Keys.Where(i => Alcanca(bloqueadas, i, i)).Concat(ilegiveis).ToHashSet();
        var fila = new Queue<int>(impedidas);
        while (fila.TryDequeue(out var atual))
            foreach (var dependente in dependentes.GetValueOrDefault(atual) ?? [])
                if (impedidas.Add(dependente)) fila.Enqueue(dependente);
        return impedidas;
    }

    // "próxima: #407 (p0, destrava 4)": o que fica na situação da esteira.
    public static string Motivo(OpcaoDaEsteira opcao, string? prioridade, DateTimeOffset agora, TimeSpan esperaMaxima)
    {
        ArgumentNullException.ThrowIfNull(opcao);
        var partes = new List<string> { prioridade ?? "sem prioridade" };
        if (opcao.Devolvida) partes.Add("devolvida pela revisão");
        if (opcao.Retomada)
            partes.Add(EsperouOMaximo(opcao, agora, esperaMaxima)
                ? $"retomada, esperou {Horas(agora - opcao.NaFilaDesde!.Value)}" : "retomada");
        if (opcao.Destrava > 0) partes.Add($"destrava {opcao.Destrava}");
        return $"próxima: #{opcao.Issue} ({string.Join(", ", partes)})";
    }

    private static string Horas(TimeSpan espera) => espera.TotalHours >= 1
        ? $"{Math.Floor(espera.TotalHours).ToString(CultureInfo.InvariantCulture)} h"
        : $"{Math.Floor(espera.TotalMinutes).ToString(CultureInfo.InvariantCulture)} min";

    private static bool Alcanca(IReadOnlyDictionary<int, IReadOnlyList<int>> bloqueadas, int de, int alvo)
    {
        var vistos = new HashSet<int>();
        var fila = new Queue<int>(bloqueadas.GetValueOrDefault(de) ?? []);
        while (fila.TryDequeue(out var atual))
        {
            if (atual == alvo) return true;
            if (vistos.Add(atual))
                foreach (var proxima in bloqueadas.GetValueOrDefault(atual) ?? []) fila.Enqueue(proxima);
        }
        return false;
    }
}
