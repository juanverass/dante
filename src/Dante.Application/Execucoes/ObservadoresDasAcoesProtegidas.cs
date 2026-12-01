using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// O observador do gateway (AD-72): um registro só, que entrega a descrição do estado real ao observador de cada ação
// (a entrega do roteiro, #311, e as mutações do provedor de código, #350). Ação sem observador: nenhum estado.
public sealed class ObservadoresDasAcoesProtegidas(IReadOnlyList<IObservadorDeAcaoProtegida> observadores)
    : IObservadorDeAcaoProtegida
{
    public IReadOnlyList<IObservadorDeAcaoProtegida> Observadores { get; } = observadores;

    public IReadOnlyCollection<DefinicaoDeAcao> Acoes { get; } = observadores.SelectMany(o => o.Acoes).ToArray();

    public Task<string?> ObservarAsync(AprovacaoDeAcao aprovacao, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aprovacao);
        return Observadores.FirstOrDefault(o => o.Acoes.Any(a => a.Nome == aprovacao.Acao)) is { } observador
            ? observador.ObservarAsync(aprovacao, cancellationToken)
            : Task.FromResult<string?>(null);
    }
}
