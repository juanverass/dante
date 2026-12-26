using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Planilhas;

// O estado real de uma escrita em planilha que ficou Incerta (#430, AD-130): os valores exibidos agora no intervalo do pedido, para o dono
// conferir. Delega ao caso de uso das execuções, que confere o projeto da execução, a concessão e o ID da planilha do pedido antes de ler;
// sem ele composto (sem banco ou sem as portas de planilhas), nenhum estado.
public sealed class ObservadorDaEscritaEmPlanilha(Func<IPlanilhasDaExecucaoAppService?> planilhas) : IObservadorDeAcaoProtegida
{
    public IReadOnlyCollection<DefinicaoDeAcao> Acoes { get; } = [CatalogoDeAcoes.EscreverPlanilha];

    public async Task<string?> ObservarAsync(AprovacaoDeAcao aprovacao, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aprovacao);
        return planilhas() is { } servico ? await servico.ObservarAsync(aprovacao, cancellationToken) : null;
    }
}
