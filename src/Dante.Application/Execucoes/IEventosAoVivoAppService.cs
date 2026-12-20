namespace Dante.Application.Execucoes;

// Leitor de eventos ao vivo do ledger (#410, AD-135), neutro de interface: a supervisão local é o primeiro adaptador e a
// web reutiliza o mesmo contrato. Sem estado próprio: o adaptador guarda o cursor entre uma leitura e a seguinte.
public interface IEventosAoVivoAppService
{
    // Cursor de quem começa agora, sem histórico: a maior sequência confirmada, só depois de provado que nenhuma abaixo
    // dela ainda pode confirmar. Sem essa prova no prazo, falha em vez de começar num ponto que perderia evento.
    Task<CursorDeEventos> InicioAsync(CancellationToken cancellationToken = default);

    // Os eventos do dono depois do cursor, em ordem, e o cursor seguinte. O cursor só passa de uma sequência que falta
    // quando está provado que a transação que a reservou terminou sem ela; até lá, nada depois dela sai.
    Task<LoteDeEventosAoVivoDto> LerAsync(ProprietarioDaExecucao proprietario, CursorDeEventos cursor,
        CancellationToken cancellationToken = default);
}
