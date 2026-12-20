namespace Dante.Application.IntegracaoDeCi;

// Por que o CI de uma PR falhou, no commit atual dela (#239, AD-155), neutro de interface. Somente leitura: não escreve no repositório, não
// reexecuta nada e não executa nem obedece ao que está nos logs.
public interface IDiagnosticoDeCiAppService
{
    Task<DiagnosticoDeCiDto> DiagnosticarPullRequestAsync(PedidoDeCiDoPullRequestDto pedido, CancellationToken cancellationToken = default);
}
