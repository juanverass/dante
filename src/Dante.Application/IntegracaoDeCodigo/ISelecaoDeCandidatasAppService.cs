namespace Dante.Application.IntegracaoDeCodigo;

// Seleção das Issues candidatas da esteira de um repositório (#346), somente leitura: lê, confere e ordena. Não faz
// claim, não comenta, não muda label e não inicia agente; quem consumir o resultado só age sobre uma seleção Concluida e
// confere de novo no provedor a identidade da candidata antes de qualquer efeito.
public interface ISelecaoDeCandidatasAppService
{
    Task<SelecaoDeCandidatasDto> SelecionarAsync(string alias, CancellationToken cancellationToken = default);
}
