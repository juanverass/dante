using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.IntegracaoDeCodigo;

// Mutações no provedor de código como ações protegidas do gateway da AD-72 (#350, Epic #334). Cada pedido lê os fatos no
// provedor e no Git local, monta o payload canônico (com os IDs do objeto alvo) e pede a aprovação humana ao gateway;
// nada é escrito no pedido. A execução de um pedido aprovado relê os mesmos fatos (TOCTOU), o gateway compara o hash e
// grava o início (CAS), e só então a porta de escrita age. Quem pede é sempre o dono da execução raiz, por um comando
// dele: nenhum agente pede, aprova ou executa uma mutação, e nenhuma tem autorização prévia nesta etapa.
//
// Recusas no pedido: InvalidOperationException (ou ArgumentException para entrada inválida) com o motivo; nada é pedido.
public interface IMutacoesDeCodigoAppService
{
    // Claim da Issue: ela tem de ser hoje a candidata que a seleção da esteira escolheria (gates da AD-80 relidos).
    Task<PedidoDeAcaoDto> SolicitarReivindicacaoAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias, int issue,
        CancellationToken cancellationToken = default);

    // Push da branch dante/… local (commit inspecionado sobre a branch padrão atual) para uma branch nova no provedor.
    Task<PedidoDeAcaoDto> SolicitarPublicacaoAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias, int issue,
        string branch, CancellationToken cancellationToken = default);

    // PR da branch publicada para a branch padrão, vinculada à Issue reivindicada. Sem título, o da Issue.
    Task<PedidoDeAcaoDto> SolicitarPullRequestAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias, int issue,
        string branch, string? titulo, CancellationToken cancellationToken = default);

    // Comentário de revisão numa PR aberta, preso ao head lido agora.
    Task<PedidoDeAcaoDto> SolicitarComentarioDeRevisaoAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias,
        int pullRequest, string corpo, CancellationToken cancellationToken = default);

    // Transição status:in-progress → status:review da Issue (#352), presa à PR que o D.A.N.T.E. abriu para ela nesta
    // execução (abertura executada no ledger) e ao head lido agora. É a única via do D.A.N.T.E. para status:review.
    Task<PedidoDeAcaoDto> SolicitarEncaminhamentoParaRevisaoAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias,
        int issue, int pullRequest, CancellationToken cancellationToken = default);

    // Disparo do CI manual (#417, AD-132): o workflow que o host declara para o repositório, na branch da PR que o D.A.N.T.E. abriu
    // nesta execução e no head que ele publicou, uma vez por commit. Sem a declaração do host, a ação não existe e nada é pedido.
    Task<PedidoDeAcaoDto> SolicitarDisparoDeCiAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias, int pullRequest,
        CancellationToken cancellationToken = default);

    // Avanço direto da branch dante/… da PR que o D.A.N.T.E. abriu nesta execução (#416, AD-131): do último commit que ele
    // publicou nela (pelo ledger) para o commit da branch local, que descende dele, sem --force. Commit que o D.A.N.T.E. não
    // publicou na PR recusa o pedido e deixa a decisão com o dono.
    Task<PedidoDeAcaoDto> SolicitarAtualizacaoAsync(ProprietarioDaExecucao dono, Guid idExecucao, string alias, int issue,
        int pullRequest, string branch, CancellationToken cancellationToken = default);

    // A execução do dono pelo código (E…), para quem pede por comando. Nulo se não existe ou é de outro dono.
    Task<Guid?> LocalizarExecucaoAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default);

    // Execução única de uma mutação aprovada, pelo gateway. Nulo se o pedido não existe, é de outro dono ou não é uma
    // mutação de código.
    Task<ExecucaoDeAcaoDto?> ExecutarAprovadaAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default);

    // O efeito de uma mutação que ficou Incerta está no provedor, exatamente como foi aprovado (#454, AD-144). Só lê.
    // Nulo se não deu para ler.
    Task<bool?> EfeitoConfirmadoAsync(AprovacaoDeAcao aprovacao, CancellationToken cancellationToken = default);

    // Por que o trabalho de uma Issue já reivindicada não pode continuar agora (fechada, outro status), nulo se pode, e as labels da
    // mesma leitura, para a prioridade da retomada (#464). NaoEncontrada: o provedor respondeu 404 para a Issue (apagada ou
    // transferida). Só lê.
    Task<IssueReivindicadaDto> ConferirIssueReivindicadaAsync(string alias, int issue, CancellationToken cancellationToken = default);

    // A PR e a Issue de uma entrega da esteira agora, do provedor de código (nunca do CI): o head antes de encaminhar e o fim da espera
    // por merge ou conclusão (#497, AD-163). Cada parte é lida de forma independente; nula quando não houve leitura conclusiva (ou, na
    // PR, quando não foi pedida). Nunca lança por falha do provedor. Só lê.
    Task<SituacaoDaEntregaDto> LerEntregaAsync(string alias, int issue, int? pullRequest, CancellationToken cancellationToken = default);

    // O que decide se a PR entregue foi devolvida pela revisão humana (#240, AD-165): a PR, a Issue com as labels (a prioridade dela na
    // fila) e as revisões enviadas, do provedor de código (nunca do CI). Cada parte é lida sozinha e fica nula (ou vazia) sem leitura
    // conclusiva; com a PR ilegível, nada mais é lido. A PR mesclada, fechada ou de fork tem as três partes lidas, para o pedido que não
    // vai ser atendido aparecer com o motivo. Nunca lança por falha do provedor. Só lê.
    Task<LeituraDaDevolucaoDto> LerDevolucaoAsync(string alias, int issue, int pullRequest, CancellationToken cancellationToken = default);
}

public sealed record LeituraDaDevolucaoDto(PullRequestDaEntregaDto? PullRequest, EstadoDoItemDeCodigo? EstadoDaIssue,
    IReadOnlyList<string> Labels, ListaDeRevisoesDto? Revisoes);

public sealed record PullRequestDaEntregaDto(EstadoDoPullRequestDeCodigo Estado, string ShaDoHead, bool DeFork);

public sealed record SituacaoDaEntregaDto(PullRequestDaEntregaDto? PullRequest, EstadoDoItemDeCodigo? EstadoDaIssue);

public sealed record IssueReivindicadaDto(string? Impedimento, IReadOnlyList<string> Labels, bool NaoEncontrada = false);
