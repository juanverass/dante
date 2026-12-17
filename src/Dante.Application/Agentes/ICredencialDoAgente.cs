using Dante.Domain.Agentes;

namespace Dante.Application.Agentes;

// Por que a credencial da conta não serve para abrir uma sessão agora, e quando ela vence. Nunca leva o token.
public sealed record CredencialInsuficiente(string Motivo, DateTimeOffset? VenceEm);

// Credencial da conta do provider no host, conferida antes de iniciar um passo (#369, AD-96). Renovar é do host: a CLI
// dele renova o login perto do vencimento, e o sandbox do agente nunca recebe o refresh token (AD-78).
public interface ICredencialDoAgente
{
    // Nulo quando a credencial serve ou quando este host não entrega credencial ao agente (a própria CLI a usa).
    CredencialInsuficiente? Conferir(AgentKind agente);
}
