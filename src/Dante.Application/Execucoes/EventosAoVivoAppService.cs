using System.Text.Json;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Leitura ao vivo do ledger (#410, AD-135). Só consulta: nada aqui grava ou inicia processo.
//
// A sequência é global e as transações confirmam fora de ordem: a leitura pode ver 7 antes de 6. Entregar 7 e avançar o
// cursor perderia o 6 para sempre. Por isso a entrega para na primeira sequência que falta e só passa dela com prova: quem
// grava evento reserva a sequência dentro da transação do INSERT, sob uma trava compartilhada que dura até o fim dela
// (EventoDeOrquestracaoRepository); quando ninguém segura essa trava, toda sequência reservada até ali confirmou ou foi
// desfeita, e uma nova leitura mostra qual. Tempo de espera, sozinho, nunca prova rollback e não é usado.
public sealed class EventosAoVivoAppService(
    IEventoDeOrquestracaoRepository eventos,
    IExecucaoRepository execucoes,
    IEtapaDaExecucaoRepository etapas,
    TimeProvider? relogio = null,
    IIssueDaEsteiraRepository? issuesDaEsteira = null) : IEventosAoVivoAppService
{
    public const int TamanhoDoLote = 32;
    // Quanto o início espera a prova. Gravações seguram a trava só até o commit, então ela costuma vir na primeira tentativa.
    public static readonly TimeSpan EsperaDoInicio = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan IntervaloDoInicio = TimeSpan.FromMilliseconds(50);

    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<CursorDeEventos> InicioAsync(CancellationToken cancellationToken = default)
    {
        var limite = relogio.GetUtcNow() + EsperaDoInicio;
        while (true)
        {
            // Nesta ordem: toda sequência até a maior lida foi reservada antes da prova, então já confirmou ou foi desfeita.
            var ultima = await eventos.UltimaSequenciaAsync(cancellationToken);
            if (await eventos.ReservasEncerradasAsync(cancellationToken)) return new(ultima);
            if (relogio.GetUtcNow() >= limite)
                throw new InvalidOperationException("Não foi possível confirmar o ponto de partida dos eventos.");
            await Task.Delay(IntervaloDoInicio, relogio, cancellationToken);
        }
    }

    public async Task<LoteDeEventosAoVivoDto> LerAsync(ProprietarioDaExecucao proprietario, CursorDeEventos cursor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proprietario);
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentOutOfRangeException.ThrowIfNegative(cursor.Sequencia);
        var lidos = await eventos.ListarDepoisDeAsync(cursor.Sequencia, TamanhoDoLote, cancellationToken);
        var (seguros, proximo, parou) = Seguros(lidos, cursor, cursor.Sequencia);
        if (parou && await eventos.ReservasEncerradasAsync(cancellationToken))
        {
            // Tudo até o último lido foi reservado antes da prova: o que ainda falta abaixo dele foi desfeito. Lê de novo
            // para pegar o que confirmou no meio-tempo; uma falta acima dele espera a próxima prova.
            var provadoAte = lidos[^1].Sequencia;
            lidos = await eventos.ListarDepoisDeAsync(cursor.Sequencia, TamanhoDoLote, cancellationToken);
            (seguros, proximo, parou) = Seguros(lidos, cursor, provadoAte);
        }
        var haMais = lidos.Count == TamanhoDoLote && !parou;
        return new(await DoProprietarioAsync(proprietario, seguros, cancellationToken), proximo, haMais);
    }

    // Os eventos que podem sair agora, em ordem, o cursor depois deles e se a entrega parou numa falta. Uma falta só é
    // atravessada quando todas as sequências que faltam são no máximo desfeitasAte. Lido em ordem de sequência.
    internal static (IReadOnlyList<EventoDeOrquestracao> Seguros, CursorDeEventos Cursor, bool Parou) Seguros(
        IReadOnlyList<EventoDeOrquestracao> lidos, CursorDeEventos cursor, long desfeitasAte)
    {
        var seguros = new List<EventoDeOrquestracao>(lidos.Count);
        var atual = cursor.Sequencia;
        foreach (var evento in lidos)
        {
            if (evento.Sequencia <= atual) continue;
            if (evento.Sequencia != atual + 1 && evento.Sequencia - 1 > desfeitasAte) return (seguros, new(atual), true);
            seguros.Add(evento);
            atual = evento.Sequencia;
        }
        return (seguros, new(atual), false);
    }

    // Só eventos de execução do proprietário (ou de uma identidade ligada a ele). Evento sem execução não tem dono e não sai.
    private async Task<IReadOnlyList<EventoAoVivoDto>> DoProprietarioAsync(ProprietarioDaExecucao proprietario,
        IReadOnlyList<EventoDeOrquestracao> seguros, CancellationToken cancellationToken)
    {
        var donas = new Dictionary<Guid, Execucao>();
        foreach (var id in seguros.Select(e => e.IdExecucao).OfType<Guid>().Distinct())
            if (await execucoes.ObterPorIdAsync(id, cancellationToken) is { } execucao &&
                proprietario.EDono(execucao.Canal, execucao.IdDoUsuarioNoCanal))
                donas[id] = execucao;
        if (donas.Count == 0) return [];
        var numeros = (await etapas.ConsultarDasExecucoesAsync(donas.Keys.ToArray(), cancellationToken))
            .ToDictionary(e => e.Id, e => e.Numero);
        // Demanda (#418): a Issue que a esteira assumiu com a execução raiz; a delegada herda a da raiz.
        var demandas = new Dictionary<Guid, int?>();
        foreach (var raiz in donas.Values.Select(e => e.IdExecucaoRaiz).Distinct())
            demandas[raiz] = issuesDaEsteira is null ? null
                : (await issuesDaEsteira.ObterDaExecucaoAsync(raiz, cancellationToken))?.Issue;
        return seguros.Where(e => e.IdExecucao is { } id && donas.ContainsKey(id)).Select(e =>
        {
            var (de, para, motivo) = Publicos(e.Tipo, e.Dados);
            var execucao = donas[e.IdExecucao!.Value];
            return new EventoAoVivoDto
            {
                Sequencia = e.Sequencia,
                Tipo = e.Tipo,
                Execucao = execucao.Codigo,
                Etapa = e.IdEtapa is { } idEtapa && numeros.TryGetValue(idEtapa, out var numero) ? numero : null,
                De = de,
                Para = para,
                Motivo = motivo,
                Projeto = AcompanhamentoDeExecucoesAppService.Contexto(execucao.Contexto).Alias,
                Demanda = demandas[execucao.IdExecucaoRaiz],
                OcorridoEm = e.OcorridoEm
            };
        }).ToArray();
    }

    // Lista fechada do que sai dos dados: os estados de uma transição, só se forem nomes do enum do tipo, e o motivo do
    // cancelamento pela mesma leitura e proteção do detalhe da execução. Qualquer outra chave, de qualquer tipo, fica.
    internal static (string? De, string? Para, string? Motivo) Publicos(TipoDeEventoDeOrquestracao tipo, string? dados) =>
        tipo switch
        {
            TipoDeEventoDeOrquestracao.ExecucaoTransitou => Estados<EstadoDaExecucao>(dados),
            TipoDeEventoDeOrquestracao.EtapaTransitou => Estados<EstadoDaEtapa>(dados),
            TipoDeEventoDeOrquestracao.CancelamentoSolicitado => (null, null, AcompanhamentoDeExecucoesAppService.Seguro(
                PedidoDeCancelamento.Motivo(dados), AcompanhamentoDeExecucoesAppService.TamanhoMaximoDoTexto)),
            _ => (null, null, null)
        };

    private static (string?, string?, string?) Estados<TEstado>(string? dados) where TEstado : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(dados)) return (null, null, null);
        try
        {
            using var json = JsonDocument.Parse(dados);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return (null, null, null);
            return (Estado("de"), Estado("para"), null);

            string? Estado(string chave) =>
                json.RootElement.TryGetProperty(chave, out var valor) && valor.ValueKind == JsonValueKind.String &&
                valor.GetString() is { } nome && Enum.GetNames<TEstado>().Contains(nome, StringComparer.Ordinal)
                    ? nome : null;
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }
}
