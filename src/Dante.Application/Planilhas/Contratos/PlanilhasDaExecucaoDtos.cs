using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Planilhas;

// Quem usa as planilhas numa execução automática (#430, AD-130): a execução e a etapa da demanda, fixadas pelo Worker no canal da sessão.
// Nunca argumento do agente. O projeto vem do ledger, pela demanda da execução.
public sealed record EscopoDePlanilhasDaExecucao(Guid IdExecucao, Guid IdEtapa);

public enum SituacaoDaEscritaPedida
{
    // O pedido ficou com o dono: a autorização do projeto não o cobre, ou não há.
    AguardandoDono,
    // Aprovado (pelo dono ou pela autorização do projeto) e escrito.
    Executada,
    // Nada foi escrito: as células mudaram, a planilha saiu do projeto, o pedido foi recusado, expirou ou falhou sem efeito.
    NaoEscrita,
    // A execução começou e o efeito não é conhecido; nunca é repetida.
    Incerta
}

// O pedido de escrita como o agente o recebe: a célula, o valor anterior lido no pedido e o novo, e o pedido no gateway.
public sealed record PedidoDeEscritaNaPlanilhaDto(SituacaoDaEscritaPedida Situacao, string Planilha, string Intervalo,
    IReadOnlyList<CelulaAlteradaDto> Celulas, AprovacaoDeAcaoDto? Aprovacao, string? Motivo = null);

// O pedido de escrita como o dono o vê antes de decidir (#430, AD-130): o pedido do gateway (id e hash), a planilha e o retângulo, e o
// anterior e o novo de cada célula. O anterior vem do instantâneo cujo SHA-256 é o valores_anteriores_hash do pedido. Com Motivo, o pedido
// não pode mais ser conferido (fora do projeto, da concessão ou do ID, ou sem instantâneo) e nenhum valor é devolvido.
public sealed record PedidoDeEscritaParaODonoDto(Guid IdAprovacao, string HashDoPedido, EstadoDaAprovacaoDeAcao Estado, string Planilha,
    string Intervalo, IReadOnlyList<CelulaAlteradaDto> Celulas, string? Motivo = null);
