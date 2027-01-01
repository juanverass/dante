using Dante.Application.Comum;
using Dante.Application.Conversas;
using Dante.Application.Execucoes;
using Dante.Domain.Conversas;

namespace Dante.Tests;

// #415 (AD-122): portas do módulo conversas em memória. A unidade de trabalho publica inclusões e remoções só ao confirmar
// e recusa, como os índices únicos do banco, a mesma chave do dono duas vezes na conversa, a mesma sequência e uma segunda
// resposta para a mesma mensagem. Sobrevive a uma instância nova do runtime: é o "banco" de um Worker reiniciado.
internal sealed class ConversasEmMemoria : IConversaRepository, IMensagemDaConversaRepository, IUnitOfWorkDaConversas
{
    private readonly object gate = new();
    private readonly List<Conversa> conversas = [];
    private readonly List<MensagemDaConversa> mensagens = [];
    private readonly List<object> inclusoes = [];
    private readonly List<object> remocoes = [];

    public IReadOnlyList<MensagemDaConversa> Mensagens { get { lock (gate) return mensagens.ToArray(); } }
    public IReadOnlyList<Conversa> Conversas { get { lock (gate) return conversas.ToArray(); } }
    public int Confirmacoes { get; private set; }

    Task<Conversa?> IRepository<Conversa>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(conversas.SingleOrDefault(x => x.Id == id));
    }

    Task<MensagemDaConversa?> IRepository<MensagemDaConversa>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(mensagens.SingleOrDefault(x => x.Id == id));
    }

    public Task AdicionarAsync(Conversa entidade, CancellationToken cancellationToken = default)
    {
        lock (gate) inclusoes.Add(entidade);
        return Task.CompletedTask;
    }

    public Task AdicionarAsync(MensagemDaConversa entidade, CancellationToken cancellationToken = default)
    {
        lock (gate) inclusoes.Add(entidade);
        return Task.CompletedTask;
    }

    public void Atualizar(Conversa entidade)
    {
    }

    public void Atualizar(MensagemDaConversa entidade) => throw new InvalidOperationException("Mensagens são imutáveis.");

    public void Remover(Conversa entidade)
    {
        lock (gate) remocoes.Add(entidade);
    }

    public void Remover(MensagemDaConversa entidade)
    {
        lock (gate) remocoes.Add(entidade);
    }

    public void Descartar(Conversa entidade)
    {
        lock (gate) inclusoes.Remove(entidade);
    }

    public void Descartar(MensagemDaConversa entidade)
    {
        lock (gate) inclusoes.Remove(entidade);
    }

    public Task<IReadOnlyList<Conversa>> ListarDoDonoAsync(IReadOnlyList<IdentidadeDeCanal> identidades,
        CancellationToken cancellationToken = default)
    {
        lock (gate)
            return Task.FromResult<IReadOnlyList<Conversa>>([.. conversas
                .Where(x => identidades.Any(i => i.E(x.CanalDoDono, x.IdDoDono))).OrderByDescending(x => x.AtualizadaEm)]);
    }

    public Task<MensagemDaConversa?> ObterPorChaveAsync(Guid idConversa, string chave,
        CancellationToken cancellationToken = default)
    {
        lock (gate)
            return Task.FromResult(mensagens.SingleOrDefault(x => x.IdConversa == idConversa && x.ChaveDeIdempotencia == chave));
    }

    public Task<MensagemDaConversa?> ObterRespostaAsync(Guid idMensagemDoDono, CancellationToken cancellationToken = default)
    {
        lock (gate) return Task.FromResult(mensagens.SingleOrDefault(x => x.IdRespondida == idMensagemDoDono));
    }

    public Task<IReadOnlyList<MensagemDaConversa>> ListarRecentesAsync(Guid idConversa, int maximo,
        CancellationToken cancellationToken = default)
    {
        lock (gate)
            return Task.FromResult<IReadOnlyList<MensagemDaConversa>>([.. mensagens.Where(x => x.IdConversa == idConversa)
                .OrderBy(x => x.Sequencia).TakeLast(maximo)]);
    }

    public Task<IReadOnlyList<MensagemDaConversa>> ListarParaRemoverAsync(Guid idConversa,
        CancellationToken cancellationToken = default)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<MensagemDaConversa>>([.. mensagens.Where(x => x.IdConversa == idConversa)]);
    }

    public Task SalvarAlteracoesAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var novas = inclusoes.OfType<MensagemDaConversa>().ToList();
            foreach (var nova in novas)
            {
                var todas = mensagens.Concat(novas.Where(x => !ReferenceEquals(x, nova))).ToList();
                if (todas.Any(x => x.IdConversa == nova.IdConversa && x.Sequencia == nova.Sequencia) ||
                    (nova.ChaveDeIdempotencia is { } chave &&
                     todas.Any(x => x.IdConversa == nova.IdConversa && x.ChaveDeIdempotencia == chave)) ||
                    (nova.IdRespondida is { } respondida && todas.Any(x => x.IdRespondida == respondida)))
                {
                    inclusoes.Clear();
                    remocoes.Clear();
                    throw new ConflitoDeConcorrenciaException();
                }
            }
            conversas.AddRange(inclusoes.OfType<Conversa>());
            mensagens.AddRange(novas);
            foreach (var removida in remocoes)
            {
                if (removida is Conversa conversa)
                {
                    conversas.Remove(conversa);
                    // A FK em cascata do banco.
                    mensagens.RemoveAll(x => x.IdConversa == conversa.Id);
                }
                else mensagens.Remove((MensagemDaConversa)removida);
            }
            inclusoes.Clear();
            remocoes.Clear();
            Confirmacoes++;
        }
        return Task.CompletedTask;
    }
}
