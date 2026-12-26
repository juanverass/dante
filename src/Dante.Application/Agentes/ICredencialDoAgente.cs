using Dante.Domain.Agentes;

namespace Dante.Application.Agentes;

// Por que a credencial da conta não serve para abrir uma sessão agora, e quando ela vence. Nunca leva o token.
// RenovavelNoHost falso (#512, AD-169): renovar o login do host não resolve (a referência do token de longa duração foi recusada
// ou vence antes da sessão); a conta espera e relê a referência, sem trocar o refresh token.
public sealed record CredencialInsuficiente(string Motivo, DateTimeOffset? VenceEm, bool RenovavelNoHost = true);

// Credencial da conta do provider no host, conferida antes de iniciar um passo (#369, AD-96). Renovar é do host, nunca do
// sandbox do agente, que não recebe o refresh token (AD-78).
public interface ICredencialDoAgente
{
    // Nulo quando a credencial serve ou quando este host não entrega credencial ao agente (a própria CLI a usa).
    CredencialInsuficiente? Conferir(AgentKind agente);

    // Renovação preventiva no host, antes de despachar uma sessão (AD-141): verdadeiro quando o login foi renovado, falso
    // quando a tentativa falhou e nulo quando este host não renova a credencial desta conta.
    Task<bool?> RenovarAsync(AgentKind agente, CancellationToken cancellationToken) => Task.FromResult<bool?>(null);

    // Aviso para o painel sobre a credencial da conta, sem o token (#512, AD-169): a referência do token de longa duração recusada
    // ou perto do vencimento. Nulo quando não há o que avisar. Não lança nem bloqueia.
    string? Aviso(AgentKind agente) => null;
}
