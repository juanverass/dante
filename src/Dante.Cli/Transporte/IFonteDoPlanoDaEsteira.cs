using Dante.Application.IntegracaoDeCodigo;

namespace Dante.Cli.Transporte;

// Transporte do plano Sombra para a CLI (#361). A CLI só formata o PlanoDaEsteiraDto que a Application devolve; de onde
// ele vem é decisão do transporte:
// * local (FonteLocalDoPlanoDaEsteira): no próprio host, compondo a Application e a Infrastructure com a configuração do
//   usuário que executa, como o Worker faz, sem iniciar nenhum serviço;
// * remoto: ainda não existe. Exige um endpoint autenticado e de leitura restrita no host (issue própria); a CLI nunca
//   chama a WebApi atual, que não tem autenticação, nem leva para outra máquina chave da App, banco ou segredos.
public interface IFonteDoPlanoDaEsteira
{
    Task<PlanoDaEsteiraDto> PlanejarAsync(PedidoDoPlanoDaEsteiraDto pedido, CancellationToken cancellationToken);
}

// A configuração do host existe e não pode ser composta (o mesmo que impediria o Worker de subir). Mensagem fixa: o
// detalhe pode conter caminhos ou valores da configuração e nunca vai para o terminal.
public sealed class ConfiguracaoLocalInvalidaException(string parte, Exception causa)
    : Exception($"Configuração local inválida: {parte}.", causa)
{
    public string Parte { get; } = parte;
}
