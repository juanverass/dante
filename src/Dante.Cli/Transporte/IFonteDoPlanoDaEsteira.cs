using Dante.Application.IntegracaoDeCodigo;

namespace Dante.Cli.Transporte;

// Transporte do plano Sombra para a CLI (#361, #362). A CLI só formata o plano no contrato v1 (PlanoDaEsteiraJson) que
// a Application produz; de onde ele vem é decisão do transporte, escolhida explicitamente (ModoDeConexao), sem fallback:
// * local (FonteLocalDoPlanoDaEsteira): no próprio host, compondo a Application e a Infrastructure com a configuração do
//   usuário que executa, como o Worker faz, sem iniciar nenhum serviço, e mapeando o DTO para o v1;
// * remoto (FonteRemotaDoPlanoDaEsteira, AD-87): o endpoint autenticado e somente leitura da WebApi do host, que chama
//   a mesma Application e devolve o mesmo v1. Nenhuma chave da App, banco ou segredo do Worker sai do host; o cliente só
//   tem o próprio token, cujo hash o host conhece.
public interface IFonteDoPlanoDaEsteira
{
    Task<PlanoDaEsteiraJson.PlanoJson> PlanejarAsync(PedidoDoPlanoDaEsteiraDto pedido, CancellationToken cancellationToken);
}

// Como a CLI obtém o plano. Sem --modo nem DANTE_MODO, Local (o comportamento da #361).
public enum ModoDeConexao
{
    Local,
    Remoto
}

// A configuração do host existe e não pode ser composta (o mesmo que impediria o Worker de subir). Mensagem fixa: o
// detalhe pode conter caminhos ou valores da configuração e nunca vai para o terminal.
public sealed class ConfiguracaoLocalInvalidaException(string parte, Exception causa)
    : Exception($"Configuração local inválida: {parte}.", causa)
{
    public string Parte { get; } = parte;
}
