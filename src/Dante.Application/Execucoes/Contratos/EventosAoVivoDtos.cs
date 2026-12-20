using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Posição da leitura ao vivo (#410, AD-135): o último evento já entregue (ou passado por ser de outro dono). É o único valor
// que o cliente guarda e devolve ao reconectar; nada mais da conexão precisa sobreviver a ela.
public sealed record CursorDeEventos(long Sequencia);

// Só o que as consultas já mostram ao dono: execução pelo código, etapa pelo número, os estados de uma transição e o motivo
// de um pedido de cancelamento, redigido e cortado como nas consultas. Os dados gravados no evento não saem como vieram:
// podem levar GUID interno (aprovação, sessão), hash, caminho ou autor.
public sealed record EventoAoVivoDto
{
    public long Sequencia { get; init; }
    public TipoDeEventoDeOrquestracao Tipo { get; init; }
    public string Execucao { get; init; } = "";
    public int? Etapa { get; init; }
    // Transição da execução ou da etapa: nomes do estado, conferidos contra o enum.
    public string? De { get; init; }
    public string? Para { get; init; }
    // Pedido de cancelamento.
    public string? Motivo { get; init; }
    // Projeto e demanda da execução (#418, AD-138), os mesmos que as consultas e o painel já mostram: o alias do repositório
    // congelado no contexto e o número da Issue que a esteira assumiu com a execução raiz. Nulos quando não há. Servem ao
    // filtro da web e nunca alargam o que sai: o dono continua sendo conferido antes.
    public string? Projeto { get; init; }
    public int? Demanda { get; init; }
    public DateTimeOffset OcorridoEm { get; init; }
}

// HaMais: o lote encheu e a próxima leitura pode vir na hora, sem esperar o intervalo.
public sealed record LoteDeEventosAoVivoDto(IReadOnlyList<EventoAoVivoDto> Eventos, CursorDeEventos Cursor, bool HaMais);
