using Dante.Application.Agentes;
using Dante.Domain.Agentes;

namespace Dante.Infrastructure.Agentes;

// Padrão de ICredencialDoAgente: o D.A.N.T.E. não entrega credencial, e a CLI lê e renova a própria.
internal sealed class CredencialDaPropriaCli : ICredencialDoAgente
{
    public CredencialInsuficiente? Conferir(AgentKind agente) => null;
}
