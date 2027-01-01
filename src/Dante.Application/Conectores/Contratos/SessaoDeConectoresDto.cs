using Dante.Domain.Agentes;

namespace Dante.Application.Conectores;

// Identidade de quem chama o dante_conectores (#420, AD-124), fixada pelo Worker a partir do canal exclusivo da sessão
// (pipe e token aleatórios, AD-56), nunca de argumento do agente: a sessão, o agente (handle e versão, só para o registro)
// e os conectores concedidos pela versão congelada. Nada que um conector devolva altera este registro.
// Etapa (#426, AD-125): a execução e a etapa da tentativa da demanda que a sessão executa, fixadas pelo orquestrador. Só com ela
// as ferramentas de efeito externo existem para a sessão, e só como pedido de aprovação dessa etapa.
public sealed record SessaoDeConectoresDto(string IdDaSessao, string Agente, IReadOnlyList<ConectorConcedido> Concedidos,
    EtapaDaSessaoDeConectores? Etapa = null);

public sealed record EtapaDaSessaoDeConectores(Guid IdExecucao, Guid IdEtapa);
