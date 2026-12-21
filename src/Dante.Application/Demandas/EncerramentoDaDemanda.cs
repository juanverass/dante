using Dante.Application.Comum;
using Dante.Application.Execucoes;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;

namespace Dante.Application.Demandas;

// A demanda acompanha o fim da sua tentativa (#406, AD-108), na mesma transação que tornou a execução terminal. Só a
// execução raiz do tipo Tarefa ligada a uma demanda conta; a delegada herda a demanda, mas não a encerra.
// Concluída com entrega: o resultado e a conclusão por critério são gravados (evento ResultadoDaDemandaRegistrado) e a
// demanda é concluída quando o agente dá todos os critérios como atendidos; senão vai a AguardandoPessoa com o motivo.
// Falha, cancelamento da execução ou conclusão sem entrega: AguardandoPessoa com o motivo. Demanda que já saiu de
// EmExecucao (cancelada pelo dono, por exemplo) não muda, e nenhum resultado é gravado para ela.
public static class EncerramentoDaDemanda
{
    internal static async Task AoEncerrarAsync(IDemandaRepository? demandas, IEventoDeOrquestracaoRepository eventos,
        Execucao execucao, EntregaDaDemandaDto? entrega, DateTimeOffset agora, CancellationToken cancellationToken)
    {
        if (!Conta(execucao)) return;
        // Sem a porta, a execução da demanda não termina: a transação inteira é desfeita, nunca uma demanda esquecida.
        if (demandas is null)
            throw new InvalidOperationException("Demandas indisponíveis: a tentativa da demanda não pode ser encerrada.");
        var demanda = await demandas.ObterPorIdAsync(execucao.IdDemanda!.Value, cancellationToken) ??
            throw new InvalidOperationException("Demanda da execução não registrada.");
        if (demanda.Estado != EstadoDaDemanda.EmExecucao) return;
        switch (execucao.Estado)
        {
            case EstadoDaExecucao.Concluida when entrega is not null:
                var segura = ConclusaoDaDemanda.Segura(entrega, out var protegida);
                var atendidos = !protegida && !string.IsNullOrWhiteSpace(segura.Resultado) &&
                    ConclusaoDaDemanda.TodosAtendidos(segura, demanda.CriteriosDeAceite.Length);
                foreach (var evento in ConclusaoDaDemanda.Eventos(execucao, demanda.Codigo, segura, atendidos, agora))
                    await eventos.AdicionarAsync(evento, cancellationToken);
                if (atendidos) demanda.Concluir(agora);
                else demanda.AguardarPessoa(Motivo(MotivoDaEntrega(execucao, segura, protegida)), agora);
                break;
            case EstadoDaExecucao.Concluida:
                demanda.AguardarPessoa(Motivo($"A execução {execucao.Codigo} terminou sem resultado para a demanda."), agora);
                break;
            case EstadoDaExecucao.Falhou:
                demanda.AguardarPessoa(Motivo($"A execução {execucao.Codigo} falhou: {Seguro(execucao.Erro) ?? "sem detalhe"}"),
                    agora);
                break;
            default:
                demanda.AguardarPessoa(Motivo($"A execução {execucao.Codigo} foi cancelada: {Seguro(execucao.Motivo) ?? "sem motivo"}"),
                    agora);
                break;
        }
        demandas.Atualizar(demanda);
    }

    // A execução que decide o estado da demanda: a raiz Tarefa, ligada a uma demanda, já terminal.
    internal static bool Conta(Execucao execucao) =>
        execucao is { IdDemanda: not null, Tipo: TipoDeExecucao.Tarefa, Raiz: true, Terminal: true };

    private static string MotivoDaEntrega(Execucao execucao, EntregaDaDemandaDto entrega, bool protegida) =>
        protegida
            ? $"O resultado da execução {execucao.Codigo} parece conter credencial e não foi gravado; confira com o agente."
            : string.IsNullOrWhiteSpace(entrega.Resultado)
                ? $"A execução {execucao.Codigo} terminou sem resultado para a demanda."
                : entrega.Conclusoes is null
                    ? $"O agente não concluiu contra os critérios de aceite no formato pedido; confira o resultado da execução {execucao.Codigo}."
                    : $"Critérios não atendidos segundo o agente: {string.Join(", ", entrega.Conclusoes.Where(c => !c.Atendido).Select(c => c.Numero))}. " +
                      $"Confira o resultado da execução {execucao.Codigo}.";

    // O texto da execução só chega ao motivo da demanda se não parecer credencial: a origem já grava texto seguro, e esta é
    // a segunda barreira para qualquer caminho que termine a execução.
    private static string? Seguro(string? texto) => ProtecaoDeSegredos.Redigir(texto);

    // Corte sem partir par substituto: o motivo gravado continua Unicode válido.
    private static string Motivo(string texto) => TextoUnicode.Cortar(TextoUnicode.Valido(texto), Demanda.TamanhoMaximoDoMotivo);
}
