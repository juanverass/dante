namespace Dante.Application.IntegracaoDeCi;

// Disparos de CI declarados no host (#417, AD-132), por repositório. Sem rede e sem credencial: só a configuração. Nulo quando o
// host não declara disparo para o alias, e então a ação de disparo do CI não existe para ele.
public interface IDisparosDeCi
{
    DisparoDeCi? Obter(string alias);
}
