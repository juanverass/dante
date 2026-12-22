namespace Dante.Application.Conectores;

// Cliente MCP dos conectores (#404): abre a conversa (initialize, tools/list) dentro dos limites do conector e devolve as
// ferramentas anunciadas. Não chama ferramenta nenhuma. Toda falha (credencial ausente no host, contenção indisponível,
// prazo, resposta grande demais, queda, protocolo) chega como FalhaNoConectorException com mensagem segura; o processo
// do conector, quando há um, termina antes do retorno.
// Chamada de ferramenta (#420): a mesma conversa, nos mesmos limites, confere de novo a ferramenta declarada no tools/list
// (mesmo nome, uma vez só, mesmo hash do schema) e só então faz um tools/call. Ferramenta ausente ou com schema mudado no
// servidor falha sem chamar nada.
public interface IClienteMcpDeConectores
{
    bool CredencialDefinida(DefinicaoDeConector conector);

    Task<IReadOnlyList<FerramentaOferecida>> ListarFerramentasAsync(DefinicaoDeConector conector,
        CancellationToken cancellationToken = default);

    Task<RetornoDoConector> ChamarFerramentaAsync(DefinicaoDeConector conector, FerramentaDeclarada ferramenta,
        System.Text.Json.JsonElement argumentos, CancellationToken cancellationToken = default);
}
