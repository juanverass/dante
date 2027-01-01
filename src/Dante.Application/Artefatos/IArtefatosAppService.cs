using Dante.Application.Execucoes;

namespace Dante.Application.Artefatos;

// Artefatos versionados das execuções (#425, AD-109). A entrega vem só da sessão vinculada à etapa, sob a posse do
// trabalho; consulta, versões, comparação e leitura são só do dono da execução, e artefato de outro dono é tratado
// exatamente como inexistente. Recusas são ArgumentException (entrada inválida) ou InvalidOperationException (estado),
// com mensagem exibível e sem trecho do conteúdo.
public interface IArtefatosAppService
{
    Task<ArtefatoEntregueDto> EntregarSobPosseAsync(PosseDoTrabalho posse, Guid idEtapa, long numeroDaSessao, string nome,
        byte[] conteudo, CancellationToken cancellationToken = default);

    // A última versão de cada artefato da execução, por nome.
    Task<IReadOnlyList<ArtefatoDto>> ListarAsync(ProprietarioDaExecucao dono, string codigoDaExecucao,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ArtefatoDto>> ListarVersoesAsync(ProprietarioDaExecucao dono, string codigoDaExecucao, string nome,
        CancellationToken cancellationToken = default);

    // versao nula: a última. O conteúdo volta conferido contra o SHA-256 e o tamanho registrados; alterado no disco ou
    // ausente, a leitura é recusada.
    Task<ConteudoDoArtefatoDto> LerAsync(ProprietarioDaExecucao dono, string codigoDaExecucao, string nome, int? versao,
        CancellationToken cancellationToken = default);

    Task<ComparacaoDeArtefatoDto> CompararAsync(ProprietarioDaExecucao dono, string codigoDaExecucao, string nome, int de,
        int para, CancellationToken cancellationToken = default);

    // Limpeza administrativa explícita: as versões do dono de execuções encerradas antes de anteriorA (pela data de
    // encerramento da execução, não pela da versão), e os conteúdos que nenhuma versão referencia mais (só os gravados ou
    // reaproveitados há mais de um dia; cada um conferido e apagado sob a reserva do hash, que a entrega mantém até o
    // commit). Sem aplicar, só conta, com a mesma seleção. Nada disso roda sozinho.
    Task<LimpezaDeArtefatosDto> LimparAsync(ProprietarioDaExecucao dono, DateTimeOffset anteriorA, bool aplicar,
        CancellationToken cancellationToken = default);
}
