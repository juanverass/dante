using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Etapa de escrita sem repositório que quem executa quer rodar na área de trabalho (#414, AD-107). IdExecucao: a execução
// de onde vieram o pedido e o dono; a etapa precisa ser dela. Entradas: execuções anteriores cujas áreas o agente lê.
// As entradas são copiadas na construção (e em todo with): o preparo autoriza e prepara exatamente os IDs recebidos, mesmo
// que quem pediu altere a própria coleção durante as consultas ao ledger.
public sealed record PedidoDeEscritaNaArea(Guid IdExecucao, Guid IdEtapa, AgentKind Agente, AgentPermissionProfile Perfil,
    IReadOnlyList<Guid> Entradas)
{
    private readonly IReadOnlyList<Guid> entradas = ColecaoFixa.Copiar(Entradas);

    public IReadOnlyList<Guid> Entradas
    {
        get => entradas;
        init => entradas = ColecaoFixa.Copiar(value);
    }
}

// A área pronta para ocupar, ou o motivo da recusa. Recusa encerra a etapa sem processo.
public sealed record PreparoDaAreaDto(AreaDeTrabalhoDaExecucaoDto? Area, string? Recusa);

// Conferências da escrita na área antes de qualquer processo, a cada tentativa (#414, AD-107): a etapa e a execução
// existem no ledger, a etapa é da execução do pedido, nenhuma está encerrada e a etapa é de escrita; o host autoriza a escrita do provider
// no sandbox de SO (ConfinamentoDeEscrita, AD-79); cada entrada é outra execução concluída do mesmo dono; e a guarda de
// escrita aceita a área preparada. Qualquer falta recusa com o motivo, sem alternativa. A ocupação e a sessão vêm depois,
// em EscritaNaAreaDeTrabalho, que confere de novo o estado da área e das entradas sob trava.
public sealed class PreparoDaEscritaNaArea(IExecucaoRepository execucoes, IEtapaDaExecucaoRepository etapas,
    IAreasDeTrabalho areas, ConfinamentoDeEscrita confinamento)
{
    // Aviso da sessão de escrita na área; o driver acrescenta os caminhos do sandbox (/trabalho e /entradas/<n>).
    public const string Aviso =
        "Esta etapa escreve só na área de trabalho desta execução, sem Git nem repositório: crie e edite os arquivos do " +
        "resultado lá e resuma na resposta o que produziu.";

    public async Task<PreparoDaAreaDto> PrepararAsync(PedidoDeEscritaNaArea pedido, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pedido);
        // Uma só leitura das entradas, antes de qualquer consulta: a mesma cópia é autorizada no ledger e entregue ao preparo.
        var idsDasEntradas = ColecaoFixa.Copiar(pedido.Entradas);
        var etapa = await etapas.ObterPorIdAsync(pedido.IdEtapa, cancellationToken);
        var execucao = etapa is null ? null : await execucoes.ObterPorIdAsync(etapa.IdExecucao, cancellationToken);
        if (etapa is null || execucao is null) return Recusa("execução ou etapa não registrada no ledger.");
        // O pedido e o dono vieram de pedido.IdExecucao: uma etapa de outra execução nunca escreve com eles.
        if (pedido.IdExecucao == Guid.Empty || etapa.IdExecucao != pedido.IdExecucao || execucao.Id != pedido.IdExecucao)
            return Recusa("a etapa não pertence à execução do pedido.");
        if (!etapa.Escrita) return Recusa("a etapa não é de escrita.");
        if (execucao.Terminal || etapa.Terminal) return Recusa("a execução ou a etapa já foi encerrada.");
        if (etapa.Agente is { } agente && agente != pedido.Agente) return Recusa("o agente do pedido difere do da etapa.");
        // Só o sandbox de SO monta a área: o confinamento da própria CLI (Codex) não serve aqui.
        if (confinamento.Origem(pedido.Agente) != OrigemDoConfinamento.SandboxDeSo)
            return Recusa(confinamento.Recusa(pedido.Agente) ??
                $"o driver {pedido.Agente} não escreve na área de trabalho: ela só existe no sandbox de SO.");
        foreach (var id in idsDasEntradas)
        {
            var entrada = id == execucao.Id ? null : await execucoes.ObterPorIdAsync(id, cancellationToken);
            if (entrada is null || entrada.Estado != EstadoDaExecucao.Concluida || entrada.Canal != execucao.Canal ||
                entrada.IdDoUsuarioNoCanal != execucao.IdDoUsuarioNoCanal)
                return Recusa("entrada declarada não é uma execução anterior concluída do mesmo dono.");
        }
        AreaDeTrabalhoDaExecucaoDto area;
        try
        {
            area = areas.Preparar(execucao.Id, idsDasEntradas);
            GuardaDeEscrita.Exigir(execucao, etapa, pedido.Perfil, area: area);
        }
        catch (InvalidOperationException recusa)
        {
            return Recusa(recusa.Message);
        }
        return new PreparoDaAreaDto(area, null);
    }

    private static PreparoDaAreaDto Recusa(string motivo) => new(null, motivo);
}
