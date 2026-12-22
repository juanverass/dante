using System.Text.Json;

namespace Dante.Application.Conectores;

// Ferramentas de leitura dos conectores externos numa sessão (#420, AD-124). Listar e Chamar releem o catálogo do host a
// cada vez: revogar o conector, a ferramenta ou o risco de leitura no host vale na chamada seguinte. Só existe para a
// sessão a ferramenta que a versão concede E que o host declara como leitura, com schema; qualquer outra é recusada com a
// mesma mensagem de ferramenta inexistente.
public interface IFerramentasDeConectoresAppService
{
    IReadOnlyList<FerramentaDeConectorExpostaDto> Listar(SessaoDeConectoresDto sessao);

    // Recusas do gateway chegam como ChamadaRecusadaException; argumento fora do schema, como ArgumentException. Conector
    // fora do ar não é exceção: volta como desfecho Indisponivel.
    Task<ChamadaDeConectorDto> ChamarAsync(SessaoDeConectoresDto sessao, string ferramenta, JsonElement argumentos,
        CancellationToken cancellationToken = default);
}
