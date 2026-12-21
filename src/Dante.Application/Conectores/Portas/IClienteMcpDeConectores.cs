namespace Dante.Application.Conectores;

// Cliente MCP dos conectores (#404): abre a conversa (initialize, tools/list) dentro dos limites do conector e devolve as
// ferramentas anunciadas. Não chama ferramenta nenhuma. Toda falha (credencial ausente no host, contenção indisponível,
// prazo, resposta grande demais, queda, protocolo) chega como FalhaNoConectorException com mensagem segura; o processo
// do conector, quando há um, termina antes do retorno.
public interface IClienteMcpDeConectores
{
    bool CredencialDefinida(DefinicaoDeConector conector);

    Task<IReadOnlyList<FerramentaOferecida>> ListarFerramentasAsync(DefinicaoDeConector conector,
        CancellationToken cancellationToken = default);
}
