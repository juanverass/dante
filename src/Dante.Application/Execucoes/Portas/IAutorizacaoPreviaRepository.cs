using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Autorizações prévias por projeto (#369, AD-97).
public interface IAutorizacaoPreviaRepository : IRepository<AutorizacaoPrevia>
{
    // Todas as ativas, para a esteira; a vigência (prazo) é conferida por quem usa. Sem as autorizações por projeto (#419, AD-112).
    Task<IReadOnlyList<AutorizacaoPrevia>> ListarAtivasAsync(CancellationToken cancellationToken = default);

    // Ativas e pausadas: a pausa para a esteira, não a leitura do que já está em revisão (#497, AD-163). Sem as por projeto.
    Task<IReadOnlyList<AutorizacaoPrevia>> ListarEmVigorAsync(CancellationToken cancellationToken = default);

    // Ativas e pausadas do dono, de todos os formatos: para pausar ou revogar tudo de uma vez (#419, AD-112).
    Task<IReadOnlyList<AutorizacaoPrevia>> ListarEmVigorDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
        CancellationToken cancellationToken = default);

    // A autorização por projeto ativa ou pausada do projeto operacional; no máximo uma. Só o id: quem decide a relê travada.
    Task<Guid?> ObterIdEmVigorDoProjetoAsync(Guid idProjeto, CancellationToken cancellationToken = default);

    // Pedidos aprovados por ela: todos e os decididos depois de um instante. Cada aprovação dada é um uso, qualquer que seja o desfecho.
    Task<(int Total, int Desde)> ContarUsosAsync(Guid idAutorizacao, DateTimeOffset desde, CancellationToken cancellationToken = default);

    // Projeto da demanda da execução, agente solicitante e equipe da raiz, com o hash de cada versão, lidos do ledger (#419, AD-112).
    Task<FatosDoPedido> LerFatosDoPedidoAsync(AprovacaoDeAcao pedido, CancellationToken cancellationToken = default);

    // Relida com a linha travada até o fim da transação, que é obrigatória.
    Task<AutorizacaoPrevia?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default);

    // Relida do banco agora, sem rastreio nem a entidade que a unidade já rastreia: a vigência conferida dentro de uma trava,
    // depois de uma espera, vê uma pausa ou revogação gravada no meio dela.
    Task<AutorizacaoPrevia?> LerAtualAsync(Guid id, CancellationToken cancellationToken = default);

    // Ativa ou pausada; no máximo uma por projeto.
    Task<AutorizacaoPrevia?> ObterEmVigorAsync(string alias, CancellationToken cancellationToken = default);

    // Do dono (de qualquer identidade ligada a ele, #402), mais novas primeiro.
    Task<IReadOnlyList<AutorizacaoPrevia>> ListarDoDonoAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades, int limite,
        CancellationToken cancellationToken = default);
}
