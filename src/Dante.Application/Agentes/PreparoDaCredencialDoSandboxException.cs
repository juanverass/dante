namespace Dante.Application.Agentes;

// Falha ao preparar a credencial que a sessão de escrita recebe por descritor (#513, AD-170): a referência do token de longa duração
// deixou de servir entre a admissão e a abertura, ou o descritor não pôde ser criado. Nenhuma sessão abre e nenhuma outra forma de
// entrega é tentada; o registro de sessões entrega o motivo ao observador do passo, que volta à fila em espera da conta, e a
// tentativa seguinte refaz o preparo do zero. A mensagem tem só o motivo seguro (qual regra falhou), nunca o token nem trecho da
// referência.
public sealed class PreparoDaCredencialDoSandboxException(string motivo)
    : Exception(Prefixo + motivo)
{
    // Início fixo da mensagem, que o registro de sessões mantém como erro da abertura. O passo reconhece a falha pelo tipo da exceção,
    // nunca por este texto: um erro do agente ou do provider que o imite não vira espera.
    public const string Prefixo = "Preparo da credencial da sessão de escrita falhou: ";

    public string Motivo { get; } = motivo;
}
