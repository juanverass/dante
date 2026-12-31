using Dante.Application.Comum;
using Dante.Domain.Artefatos;

namespace Dante.Application.Artefatos;

// Versões de artefato no ledger (#425, AD-109). As listas são retratos de leitura, sem rastreamento.
public interface IArtefatoRepository : IRepository<Artefato>
{
    // A versão mais recente do nome na execução; nula quando o artefato ainda não existe.
    Task<Artefato?> ObterUltimaAsync(Guid idExecucao, string nome, CancellationToken cancellationToken = default);
    Task<Artefato?> ObterVersaoAsync(Guid idExecucao, string nome, int numeroDaVersao,
        CancellationToken cancellationToken = default);
    // Todas as versões de todos os artefatos da execução, por nome e versão.
    Task<IReadOnlyList<Artefato>> ListarDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default);
    // Limpeza administrativa: as versões do dono em execuções encerradas antes do instante (pela data de encerramento da
    // execução; uma versão antiga de execução encerrada há pouco fica).
    Task<IReadOnlyList<Artefato>> ListarParaLimpezaAsync(string canal, long idDoDono, DateTimeOffset anteriorA,
        CancellationToken cancellationToken = default);
    // Hashes, entre os informados, referenciados por alguma versão de qualquer dono, fora as versões em exceto.
    Task<IReadOnlySet<string>> HashesEmUsoAsync(IReadOnlyCollection<string> hashes, IReadOnlyCollection<Guid> exceto,
        CancellationToken cancellationToken = default);
}
