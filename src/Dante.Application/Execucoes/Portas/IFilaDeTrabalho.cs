using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Fila durável no PostgreSQL (AD-67). Contrato para produtores e para o processador:
//
// - Produtor (caso de uso): cria execução/etapa pelos métodos do domínio, chama EnfileirarAsync e depois
//   IUnitOfWorkDaOrquestracao.SalvarAlteracoesAsync: execução, etapa, evento e trabalho entram numa única transação
//   (outbox). Chave de deduplicação repetida faz o salvamento inteiro falhar com ConflitoDeConcorrenciaException, e a
//   execução não é criada; o chamador consulta ObterPorChaveAsync num escopo novo para achar a existente. A notificação
//   (LISTEN/NOTIFY) sai do banco só no commit; o processador também faz polling, então notificação perdida só atrasa.
// - Processador: ReivindicarAsync (FOR UPDATE SKIP LOCKED, geração + 1, lease), RenovarAsync a cada heartbeat e
//   gravações só por GravarComPosseAsync. Nenhum destes métodos mantém transação aberta depois de retornar: a CLI roda
//   sempre fora de transação.
//
// Agora é o relógio da fila: lease, disponibilidade e carimbos usam este instante (controlável nos testes).
public interface IFilaDeTrabalho
{
    DateTimeOffset Agora { get; }

    Task EnfileirarAsync(TrabalhoDaFila trabalho, CancellationToken cancellationToken = default);

    // Leitura sem rastreamento; nulo quando a chave nunca foi enfileirada.
    Task<TrabalhoDaFila?> ObterPorChaveAsync(string chaveDeDeduplicacao, CancellationToken cancellationToken = default);

    // Leitura sem rastreamento pelo id; nulo quando não existe. Dentro de GravarComPosseAsync, a linha já está travada: quem
    // grava sob posse confere aqui que o trabalho é o da etapa em que vai gravar (#425, AD-109).
    Task<TrabalhoDaFila?> ObterPorIdAsync(Guid idTrabalho, CancellationToken cancellationToken = default);

    // Tudo ou nada numa transação do ledger: para casos de uso que reutilizam gravações que já salvam (o job legado
    // registrado pelo ledger da #299) e precisam do trabalho na mesma transação.
    Task ExecutarEmTransacaoAsync(Func<CancellationToken, Task> gravacao, CancellationToken cancellationToken = default);

    // O próximo trabalho pendente e disponível, ou reivindicado com lease vencido; nulo quando não há.
    Task<TrabalhoReivindicado?> ReivindicarAsync(IdentidadeDoProcessador processador, TimeSpan lease,
        CancellationToken cancellationToken = default);

    // Reivindicação justa (#490, AD-157): entre os prontos, só os que cabem no retrato das contas, na ordem de DistribuicaoDaFila;
    // os que esperam vaga ficam pendentes (o lease vencido volta a pendente), com o motivo em ultimo_erro. O resultado traz conta, projeto e classe do escolhido.
    Task<TrabalhoReivindicado?> ReivindicarAsync(IdentidadeDoProcessador processador, TimeSpan lease, RetratoDasContas retrato,
        CancellationToken cancellationToken = default);

    // Só o motivo de quem espera vaga, sem reivindicar nada (#490, AD-157): o processador chama quando todos os slots estão ocupados,
    // para o trabalho que chega enquanto a conta não tem vaga não ficar sem motivo. Lease vencido de quem espera volta a pendente.
    Task RegistrarEsperaAsync(RetratoDasContas retrato, CancellationToken cancellationToken = default);

    // Heartbeat: estende o lease só se a posse ainda vale. Falso: posse perdida.
    Task<bool> RenovarAsync(PosseDoTrabalho posse, TimeSpan lease, CancellationToken cancellationToken = default);

    // Grava sob posse, numa transação com a linha do trabalho travada (FOR UPDATE) e posse conferida dentro dela:
    // geração, dono, estado reivindicado e lease não vencido. Recusa com PosseDoTrabalhoPerdidaException sem gravar
    // nada. encerrarComo nulo mantém o trabalho reivindicado (início de etapa); Pendente devolve à fila disponível em
    // disponivelEm (retomada automática), os demais encerram o trabalho na mesma transação da gravação.
    Task GravarComPosseAsync(PosseDoTrabalho posse, Func<CancellationToken, Task>? gravacao,
        EstadoDoTrabalho? encerrarComo, string? motivo = null, DateTimeOffset? disponivelEm = null,
        CancellationToken cancellationToken = default);

    // Devolve à fila sem resultado, para nova tentativa a partir de disponivelEm (backoff ou slot ocupado).
    // contarTentativa=false desfaz o incremento da reivindicação. Quem decide desistir ao esgotar as tentativas é o
    // processador, que encerra a execução sob posse. Falso: posse perdida.
    Task<bool> DevolverAsync(PosseDoTrabalho posse, DateTimeOffset disponivelEm, string? erro, bool contarTentativa,
        CancellationToken cancellationToken = default);

    // Instante em que o próximo trabalho fica reivindicável (timer, backoff ou lease a vencer); nulo sem trabalho.
    // O processador dorme até ele, sem busy loop.
    Task<DateTimeOffset?> ProximaDisponibilidadeAsync(CancellationToken cancellationToken = default);

    // Só instantes futuros (#490, AD-157): com a reivindicação justa, um trabalho pronto que espera vaga não vira busy loop; quem o
    // acorda é a vaga liberada, o limite vencido ou o polling.
    Task<DateTimeOffset?> ProximaDisponibilidadeFuturaAsync(CancellationToken cancellationToken = default);

    // Recuperação na inicialização: devolve à fila, disponíveis já, os trabalhos reivindicados por outro boot deste host
    // (morto: o Worker é instância única no host). A geração não muda; a próxima reivindicação a incrementa, e o boot
    // antigo, se ainda existir, perde a posse. Retorna quantos foram devolvidos.
    Task<int> DevolverDeBootsAnterioresAsync(IdentidadeDoProcessador atual, CancellationToken cancellationToken = default);

    // Cancelamento pelo dono (#305), dentro de ExecutarEmTransacaoAsync: trava (FOR UPDATE, sem SKIP LOCKED) os
    // trabalhos não terminais da execução até o fim da transação e os devolve sem rastreamento. Uma reivindicação
    // concorrente pula as linhas travadas; uma reivindicação já confirmada aparece como Reivindicado.
    Task<IReadOnlyList<TrabalhoDaFila>> TravarAtivosDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default);

    // Na mesma transação que travou o trabalho: Pendente → Descartado. Falso se ele não estava mais pendente.
    Task<bool> DescartarPendenteAsync(Guid idTrabalho, string motivo, CancellationToken cancellationToken = default);

    // Disponibiliza uma única vez o trabalho inicial de um roteiro supervisionado, na transação que o travou.
    Task<bool> LiberarAguardandoClaimAsync(Guid idTrabalho, CancellationToken cancellationToken = default);

    // Leitura sem rastreamento dos trabalhos não terminais de várias execuções (#305), para classificar a espera.
    Task<IReadOnlyList<TrabalhoDaFila>> ListarAtivosAsync(IReadOnlyCollection<Guid> idsExecucao,
        CancellationToken cancellationToken = default);
}
