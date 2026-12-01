namespace Dante.Application.IntegracaoDeCodigo;

// Seleção das Issues candidatas da esteira de um repositório (#346), somente leitura: lê, confere e ordena. Não faz
// claim, não comenta, não muda label e não inicia agente; quem consumir o resultado só age sobre uma seleção Concluida e
// confere de novo no provedor a identidade da candidata antes de qualquer efeito.
public interface ISelecaoDeCandidatasAppService
{
    Task<SelecaoDeCandidatasDto> SelecionarAsync(string alias, CancellationToken cancellationToken = default);

    // Uma Issue só, pelos mesmos passos e gates da seleção, lidos agora (#350): a conferência TOCTOU do claim. O resultado
    // tem no máximo uma candidata ou uma exclusão; só Concluida com a candidata autoriza seguir, e quem segue compara a
    // identidade nova com a do pedido.
    Task<SelecaoDeCandidatasDto> ReavaliarAsync(string alias, int numero, CancellationToken cancellationToken = default);
}
