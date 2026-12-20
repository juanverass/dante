using Dante.Domain.Comum;

namespace Dante.Domain.Demandas;

// Aresta "a demanda depende de" (AD-103): imutável, sem remoção. Só entre demandas do mesmo dono, com os dois projetos
// ativos, a dependente ainda em Rascunho ou Pronta e a dependência não cancelada, e nunca fechando um ciclo. O banco
// repete as regras num trigger que serializa as arestas de cada dono, então duas gravações concorrentes não fecham um
// ciclo que nenhuma das duas viu.
public sealed class DependenciaDeDemanda : EntidadeBase
{
    private DependenciaDeDemanda()
    {
    }

    private DependenciaDeDemanda(Guid idDemanda, Guid idDependeDe, DateTimeOffset criadaEm)
    {
        IdDemanda = idDemanda;
        IdDependeDe = idDependeDe;
        CriadaEm = criadaEm.ToUniversalTime();
    }

    public Guid IdDemanda { get; private set; }
    public Guid IdDependeDe { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }

    // arestasDoDono: todas as dependências já gravadas do mesmo dono, para conferir o ciclo.
    public static DependenciaDeDemanda Criar(Demanda dependente, ProjetoOperacional projetoDaDependente, Demanda dependencia,
        ProjetoOperacional projetoDaDependencia, IEnumerable<(Guid IdDemanda, Guid IdDependeDe)> arestasDoDono,
        DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(dependente);
        ArgumentNullException.ThrowIfNull(projetoDaDependente);
        ArgumentNullException.ThrowIfNull(dependencia);
        ArgumentNullException.ThrowIfNull(projetoDaDependencia);
        ArgumentNullException.ThrowIfNull(arestasDoDono);
        if (projetoDaDependente.Id != dependente.IdProjeto || projetoDaDependencia.Id != dependencia.IdProjeto)
            throw new InvalidOperationException("O projeto informado não é o da demanda.");
        if (dependente.Id == dependencia.Id) throw new InvalidOperationException("Uma demanda não depende de si mesma.");
        if (!dependencia.MesmoDono(dependente.CanalDoDono, dependente.IdDoDono))
            throw new InvalidOperationException("A dependência é de outro dono.");
        if (!projetoDaDependente.AceitaDemandas)
            throw new InvalidOperationException($"O projeto {projetoDaDependente.Chave} está arquivado.");
        if (!projetoDaDependencia.AceitaDemandas)
            throw new InvalidOperationException(
                $"A dependência {dependencia.Codigo} é do projeto arquivado {projetoDaDependencia.Chave}.");
        if (dependente.Estado is not (EstadoDaDemanda.Rascunho or EstadoDaDemanda.Pronta))
            throw new InvalidOperationException($"A demanda {dependente.Codigo} já não recebe dependências.");
        if (dependencia.Estado == EstadoDaDemanda.Cancelada)
            throw new InvalidOperationException($"A demanda {dependencia.Codigo} está cancelada.");
        var arestas = arestasDoDono.ToArray();
        if (arestas.Contains((dependente.Id, dependencia.Id)))
            throw new InvalidOperationException($"{dependente.Codigo} já depende de {dependencia.Codigo}.");
        if (Alcanca(arestas, dependencia.Id, dependente.Id))
            throw new InvalidOperationException(
                $"{dependencia.Codigo} já depende, direta ou indiretamente, de {dependente.Codigo}: a dependência fecharia um ciclo.");
        return new DependenciaDeDemanda(dependente.Id, dependencia.Id, quando);
    }

    // Há caminho de origem até destino seguindo "depende de"?
    public static bool Alcanca(IEnumerable<(Guid IdDemanda, Guid IdDependeDe)> arestas, Guid origem, Guid destino)
    {
        var porDemanda = arestas.ToLookup(aresta => aresta.IdDemanda, aresta => aresta.IdDependeDe);
        var visitadas = new HashSet<Guid> { origem };
        var pendentes = new Stack<Guid>([origem]);
        while (pendentes.TryPop(out var atual))
        {
            if (atual == destino) return true;
            foreach (var proxima in porDemanda[atual])
                if (visitadas.Add(proxima)) pendentes.Push(proxima);
        }
        return false;
    }
}
