using Dante.Domain.Agentes;

namespace Dante.Application.SegurancaDoBrain;

// Vínculo lido pelo orquestrador na abertura da sessão: a concessão da versão congelada e o espaço/projeto do Brain ligado ao
// projeto operacional naquele momento. Trocar o vínculo depois vale para as sessões novas.
public sealed record VinculoDaMemoriaDto(EscopoDeMemoria Concessao, Guid? IdEspacoDoBrain, Guid? IdProjetoDoBrain,
    OrigemDaMemoriaDto Origem);
