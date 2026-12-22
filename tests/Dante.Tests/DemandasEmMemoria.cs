using Dante.Application.Comum;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Domain.Demandas;

namespace Dante.Tests;

// #399 (AD-103): portas de projetos operacionais e demandas em memória. A Loja é o "banco", compartilhada entre sessões; cada
// sessão é um escopo com as próprias gravações pendentes, que a recusa não limpa (como no EF: só Descartar tira). Salvar
// recusa, como os índices únicos, chave de projeto, número e (projeto, chave de deduplicação) repetidos. Com
// GravacoesSincronizadas, as sessões só gravam quando todas chegaram ao Salvar: as duas já conferiram a chave antes de
// qualquer uma gravar, como numa corrida real.
internal sealed class DemandasEmMemoria(DemandasEmMemoria.Loja loja)
    : IProjetoOperacionalRepository, IDemandaRepository, IDependenciaDeDemandaRepository, IUnitOfWorkDaOrquestracao
{
    internal sealed class Loja
    {
        internal readonly object Gate = new();
        internal readonly List<ProjetoOperacional> Projetos = [];
        internal readonly List<Demanda> Demandas = [];
        internal readonly List<DependenciaDeDemanda> Dependencias = [];
        private long numero;
        internal Barrier? Sincronizacao;
        // Chamado a cada consulta de projeto por chave: simula o chamador agindo durante a espera do caso de uso.
        internal Action? AoConsultarProjeto;

        internal long Proximo() => Interlocked.Increment(ref numero);

        internal void SincronizarGravacoes(int participantes) => Sincronizacao = new Barrier(participantes);
    }

    private readonly List<object> pendentes = [];

    public Task<ProjetoOperacional?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        lock (loja.Gate) return Task.FromResult(loja.Projetos.SingleOrDefault(projeto => projeto.Id == id));
    }

    Task<Demanda?> IRepository<Demanda>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken)
    {
        lock (loja.Gate) return Task.FromResult(loja.Demandas.SingleOrDefault(demanda => demanda.Id == id));
    }

    Task<DependenciaDeDemanda?> IRepository<DependenciaDeDemanda>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken)
    {
        lock (loja.Gate) return Task.FromResult(loja.Dependencias.SingleOrDefault(aresta => aresta.Id == id));
    }

    public Task AdicionarAsync(ProjetoOperacional entidade, CancellationToken cancellationToken = default) => Pendente(entidade);
    public Task AdicionarAsync(Demanda entidade, CancellationToken cancellationToken = default) => Pendente(entidade);
    public Task AdicionarAsync(DependenciaDeDemanda entidade, CancellationToken cancellationToken = default) => Pendente(entidade);
    public void Atualizar(ProjetoOperacional entidade) { }
    public void Atualizar(Demanda entidade) { }
    public void Atualizar(DependenciaDeDemanda entidade) =>
        throw new InvalidOperationException("Dependências são imutáveis.");
    public void Descartar(ProjetoOperacional entidade) => pendentes.Remove(entidade);
    public void Descartar(Demanda entidade) => pendentes.Remove(entidade);
    public void Descartar(DependenciaDeDemanda entidade) => pendentes.Remove(entidade);
    public void Remover(ProjetoOperacional entidade) => throw new InvalidOperationException("Projetos não são removidos.");
    public void Remover(Demanda entidade) => throw new InvalidOperationException("Demandas não são removidas.");
    public void Remover(DependenciaDeDemanda entidade) => throw new InvalidOperationException("Dependências são imutáveis.");

    public Task<ProjetoOperacional?> ObterPorChaveAsync(string chave, CancellationToken cancellationToken = default)
    {
        loja.AoConsultarProjeto?.Invoke();
        lock (loja.Gate) return Task.FromResult(loja.Projetos.SingleOrDefault(projeto => projeto.Chave == chave));
    }

    public Task<IReadOnlyList<ProjetoOperacional>> ListarDoDonoAsync(string canal, long idDoDono, bool incluirArquivados,
        CancellationToken cancellationToken = default)
    {
        lock (loja.Gate)
            return Task.FromResult<IReadOnlyList<ProjetoOperacional>>(loja.Projetos.Where(projeto =>
                projeto.MesmoDono(canal, idDoDono) &&
                (incluirArquivados || projeto.Estado != EstadoDoProjetoOperacional.Arquivado)).ToArray());
    }

    public Task<IReadOnlyList<ProjetoOperacional>> ListarPorIdsAsync(IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default)
    {
        lock (loja.Gate)
            return Task.FromResult<IReadOnlyList<ProjetoOperacional>>(loja.Projetos.Where(projeto => ids.Contains(projeto.Id))
                .ToArray());
    }

    public Task<int> ContarDemandasAbertasAsync(Guid idProjeto, CancellationToken cancellationToken = default)
    {
        lock (loja.Gate)
            return Task.FromResult(loja.Demandas.Count(demanda => demanda.IdProjeto == idProjeto && !demanda.Terminal));
    }

    public Task<long> ReservarNumeroAsync(CancellationToken cancellationToken = default) => Task.FromResult(loja.Proximo());

    public Task<Demanda?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default)
    {
        lock (loja.Gate) return Task.FromResult(loja.Demandas.SingleOrDefault(demanda => demanda.Numero == numero));
    }

    public Task<Demanda?> ObterPorChaveDeDeduplicacaoAsync(Guid idProjeto, string chave,
        CancellationToken cancellationToken = default)
    {
        lock (loja.Gate)
            return Task.FromResult(loja.Demandas.SingleOrDefault(demanda =>
                demanda.IdProjeto == idProjeto && demanda.ChaveDeDeduplicacao == chave));
    }

    public Task<IReadOnlyList<Demanda>> ListarDoDonoAsync(string canal, long idDoDono, Guid? idProjeto,
        EstadoDaDemanda? estado, CancellationToken cancellationToken = default)
    {
        lock (loja.Gate)
            return Task.FromResult<IReadOnlyList<Demanda>>(loja.Demandas.Where(demanda => demanda.MesmoDono(canal, idDoDono) &&
                (idProjeto is null || demanda.IdProjeto == idProjeto) && (estado is null || demanda.Estado == estado)).ToArray());
    }

    Task<IReadOnlyList<Demanda>> IDemandaRepository.ListarPorIdsAsync(IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        lock (loja.Gate)
            return Task.FromResult<IReadOnlyList<Demanda>>(loja.Demandas.Where(demanda => ids.Contains(demanda.Id)).ToArray());
    }

    Task<IReadOnlyList<DependenciaDeDemanda>> IDependenciaDeDemandaRepository.ListarDoDonoAsync(string canal, long idDoDono,
        CancellationToken cancellationToken)
    {
        lock (loja.Gate)
        {
            var doDono = loja.Demandas.Where(demanda => demanda.MesmoDono(canal, idDoDono)).Select(demanda => demanda.Id).ToHashSet();
            return Task.FromResult<IReadOnlyList<DependenciaDeDemanda>>(loja.Dependencias
                .Where(aresta => doDono.Contains(aresta.IdDemanda)).ToArray());
        }
    }

    public Task<IReadOnlyList<DependenciaDeDemanda>> ListarDaDemandaAsync(Guid idDemanda,
        CancellationToken cancellationToken = default)
    {
        lock (loja.Gate)
            return Task.FromResult<IReadOnlyList<DependenciaDeDemanda>>(loja.Dependencias
                .Where(aresta => aresta.IdDemanda == idDemanda).ToArray());
    }

    public void DescartarAlteracoesPendentes() => pendentes.Clear();

    public Task SalvarAlteracoesAsync(CancellationToken cancellationToken = default)
    {
        if (loja.Sincronizacao is { } barreira && pendentes.OfType<Demanda>().Any())
            barreira.SignalAndWait(TimeSpan.FromSeconds(10), cancellationToken);
        lock (loja.Gate)
        {
            var projetos = pendentes.OfType<ProjetoOperacional>().ToArray();
            var demandas = pendentes.OfType<Demanda>().ToArray();
            var conflito = projetos.Any(novo => loja.Projetos.Any(projeto => projeto.Chave == novo.Chave)) ||
                demandas.Any(nova => loja.Demandas.Any(demanda => demanda.Numero == nova.Numero ||
                    (demanda.IdProjeto == nova.IdProjeto && demanda.ChaveDeDeduplicacao == nova.ChaveDeDeduplicacao)));
            // Como o EF: a gravação recusada não limpa o escopo; o que ficou pendente só sai por Descartar.
            if (conflito) throw new ConflitoDeConcorrenciaException();
            loja.Projetos.AddRange(projetos);
            loja.Demandas.AddRange(demandas);
            loja.Dependencias.AddRange(pendentes.OfType<DependenciaDeDemanda>());
            pendentes.Clear();
        }
        return Task.CompletedTask;
    }

    private Task Pendente(object entidade)
    {
        pendentes.Add(entidade);
        return Task.CompletedTask;
    }

    // Os casos de uso de uma sessão. Grupos e agentes vêm do cadastro em memória dos testes de grupos.
    internal static (IProjetosOperacionaisAppService Projetos, IDemandasAppService Demandas) Servicos(Loja loja,
        CadastroDeGruposEmMemoria grupos)
    {
        var sessao = new DemandasEmMemoria(loja);
        return (new ProjetosOperacionaisAppService(sessao, grupos, grupos.Agentes, sessao),
            new DemandasAppService(sessao, sessao, sessao, sessao));
    }

    internal static readonly ProprietarioDaExecucao Dono = new("telegram", 42);
    internal static readonly ProprietarioDaExecucao OutroDono = new("telegram", 7);
}
