namespace Dante.Application.IntegracaoDeCodigo;

// Política da esteira de um repositório (#346, Epic #334): guardada pelo dono do host fora de qualquer repositório de
// trabalho, versionada e identificada pelo SHA-256 dos bytes lidos. Toda seleção registra versão e hash, para que uma
// decisão futura possa provar sob qual política foi tomada.
//
// status:ready é sempre exigida e type:epic é sempre bloqueante. A política só acrescenta labels e diz quem (por ID numérico de
// conta humana) pode pôr uma Issue na fila. esteira:autorizada é opcional (#480, AD-154): exigida, cada Issue precisa dela além de
// status:ready; ausente, a Issue pronta entra sozinha sob a operação que o dono confirmou para o projeto.
public sealed record PoliticaDaEsteira
{
    public const string LabelPronta = "status:ready";
    public const string LabelAutorizada = "esteira:autorizada";
    public const string LabelEpic = "type:epic";
    public const string PrefixoDeStatus = "status:";
    public const int MaximoDeAutorizadores = 20;
    public const int MaximoDeLabels = 10;

    public PoliticaDaEsteira(string alias, string nomeCompleto, int versao, IEnumerable<string> labelsExigidas,
        IEnumerable<string> labelsBloqueantes, IEnumerable<long> autorizadores, int maximoDeCandidatasAvaliadas, string hash,
        IEnumerable<string>? prioridades = null)
    {
        Alias = CodigoValidator.ExigirAlias(alias);
        NomeCompleto = CodigoValidator.ExigirNomeCompleto(nomeCompleto);
        Versao = versao >= 1 ? versao : throw new ArgumentOutOfRangeException(nameof(versao), "Versão da política deve ser positiva.");
        LabelsExigidas = CodigoValidator.ExigirLabels(labelsExigidas, nameof(labelsExigidas));
        LabelsBloqueantes = CodigoValidator.ExigirLabels(labelsBloqueantes, nameof(labelsBloqueantes));
        if (!LabelsExigidas.Contains(LabelPronta))
            throw new ArgumentException($"A política precisa exigir {LabelPronta}.", nameof(labelsExigidas));
        if (!LabelsBloqueantes.Contains(LabelEpic))
            throw new ArgumentException($"A política precisa bloquear {LabelEpic}.", nameof(labelsBloqueantes));
        if (LabelsExigidas.Count > MaximoDeLabels || LabelsBloqueantes.Count > MaximoDeLabels)
            throw new ArgumentException($"A política aceita no máximo {MaximoDeLabels} labels por lista.", nameof(labelsExigidas));
        if (LabelsExigidas.Intersect(LabelsBloqueantes, StringComparer.Ordinal).Any())
            throw new ArgumentException("Uma label não pode ser exigida e bloqueante ao mesmo tempo.", nameof(labelsBloqueantes));
        if (LabelsExigidas.Any(l => l.StartsWith(PrefixoDeStatus, StringComparison.Ordinal) && l != LabelPronta))
            throw new ArgumentException($"A única label de status exigível é {LabelPronta}.", nameof(labelsExigidas));
        Autorizadores = (autorizadores ?? throw new ArgumentNullException(nameof(autorizadores)))
            .Select(id => CodigoValidator.ExigirPositivo(id, nameof(autorizadores))).Distinct().Order().ToArray();
        if (Autorizadores.Count is 0 or > MaximoDeAutorizadores)
            throw new ArgumentException($"A política precisa de 1 a {MaximoDeAutorizadores} autorizadores.", nameof(autorizadores));
        MaximoDeCandidatasAvaliadas = maximoDeCandidatasAvaliadas is >= 1 and <= 100
            ? maximoDeCandidatasAvaliadas
            : throw new ArgumentOutOfRangeException(nameof(maximoDeCandidatasAvaliadas), "Avaliação limitada a 1–100 Issues.");
        Hash = CodigoValidator.ExigirHash(hash);
        // Ordem escolhida pelo dono: ExigirLabels devolveria em ordem alfabética.
        Prioridades = (prioridades ?? []).ToArray();
        if (Prioridades.Count > 0) CodigoValidator.ExigirLabels(Prioridades, nameof(prioridades));
        if (Prioridades.Count > MaximoDeLabels || Prioridades.Distinct(StringComparer.Ordinal).Count() != Prioridades.Count ||
            Prioridades.Any(l => l.StartsWith(PrefixoDeStatus, StringComparison.Ordinal) || LabelsBloqueantes.Contains(l)))
            throw new ArgumentException($"As prioridades são até {MaximoDeLabels} labels distintas, sem status nem bloqueantes.",
                nameof(prioridades));
    }

    public string Alias { get; }
    public string NomeCompleto { get; }
    public int Versao { get; }
    public IReadOnlyList<string> LabelsExigidas { get; }
    public IReadOnlyList<string> LabelsBloqueantes { get; }
    public IReadOnlyList<long> Autorizadores { get; }
    public int MaximoDeCandidatasAvaliadas { get; }
    public string Hash { get; }

    // Labels de prioridade, da mais alta para a mais baixa (#369). Só ordenam candidatas já elegíveis: não autorizam nada.
    public IReadOnlyList<string> Prioridades { get; }

    // Posição da Issue na fila: a primeira label de prioridade presente; sem nenhuma, depois de todas.
    public int OrdemDe(IEnumerable<string> labels)
    {
        var presentes = labels.ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < Prioridades.Count; i++)
            if (presentes.Contains(Prioridades[i])) return i;
        return Prioridades.Count;
    }

    // Labels exigidas cuja última aplicação precisa ser de um autorizador humano.
    public IReadOnlyList<string> LabelsDeAutorizacao => LabelsExigidas.Contains(LabelAutorizada) ? [LabelAutorizada, LabelPronta] : [LabelPronta];
}
