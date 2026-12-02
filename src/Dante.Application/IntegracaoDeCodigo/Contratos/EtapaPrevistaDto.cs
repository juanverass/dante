namespace Dante.Application.IntegracaoDeCodigo;

// Uma etapa prevista: dado, não comando. Papel e Agente vêm do grupo resolvido (nulos sem grupo). AcaoProtegida é a
// ação do catálogo (AD-72) que a etapa exigiria; Gates, os que precisam estar satisfeitos antes dela. Rodadas: no passo
// de correção, quantas vezes o laço corrigir → revisar pode se repetir.
public sealed record EtapaPrevistaDto(int Ordem, TipoDeEtapaPrevista Tipo, string? Papel, string? Agente,
    string? AcaoProtegida, IReadOnlyList<GateDaEsteira> Gates, string Descricao, int? Rodadas = null);
