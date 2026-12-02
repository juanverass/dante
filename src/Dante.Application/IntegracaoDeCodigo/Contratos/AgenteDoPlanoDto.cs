using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Application.IntegracaoDeCodigo;

// Participante do grupo resolvido com a versão atual do agente (a que uma execução congelaria): papel, passos do
// roteiro, se implementa na continuidade por cota (AD-84), a origem do confinamento de escrita conferida pelo host
// (AD-79; nula quando não escreve ou não é autorizado), a recusa de capacidade e a cota lida agora (nula quando o
// agente não precisa de cota no plano).
public sealed record AgenteDoPlanoDto(string Papel, string Handle, AgentKind Driver, int VersaoDoAgente,
    string HashDaVersao, bool Escreve, IReadOnlyList<string> Passos, bool ImplementadorDaContinuidade,
    OrigemDoConfinamento? Confinamento, string? Recusa, LeituraDeCota? Cota);
