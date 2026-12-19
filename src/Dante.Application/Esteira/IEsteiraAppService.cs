using Dante.Application.Execucoes;
using Dante.Application.Grupos;

namespace Dante.Application.Esteira;

// Issue escolhida para uma autorização, com tudo o que cria o roteiro. Reaberta: a escolhida era uma retomada e já voltou ao andamento,
// sem roteiro novo. Sem escolha, Motivo diz por quê.
public sealed record EscolhaDaEsteiraDto(string Motivo, int? Issue = null, ResolucaoDeGrupoDto? Grupo = null, string? Objetivo = null,
    TimeSpan? RepetirApos = null, bool Reaberta = false);

// Mudou: houve efeito e vale avaliar de novo logo. RepetirApos: antes disso não adianta (CI em andamento, provedor limitado).
public sealed record AvancoDaEsteiraDto(TipoDePassoDaEsteira Passo, string Motivo, bool Mudou, TimeSpan? RepetirApos = null);

// Execução contínua sob autorização prévia (#369, AD-99), neutra de host: quem chama só marca o ritmo e cria o roteiro escolhido.
public interface IEsteiraAppService
{
    // A próxima Issue que a autorização admite agora, ou o motivo de não haver, numa escolha só entre Issue nova e retomada (#464,
    // AD-147): prioridade, a retomada no empate, quantas Issues destrava, número; a retomada que esperou o máximo passa à frente.
    // Retomada é uma Issue que a esteira encerrou porque a sessão acabou antes do fim e cuja execução ainda pode ser recuperada (#454,
    // AD-144). Escolhida a retomada, ela volta ao andamento aqui (o único efeito); Issue nova só é lida.
    Task<EscolhaDaEsteiraDto> EscolherAsync(Guid idAutorizacao, CancellationToken cancellationToken = default);

    // Um passo da Issue assumida: decide pelo ledger e executa no máximo um efeito.
    Task<AvancoDaEsteiraDto> AvancarAsync(Guid idIssueDaEsteira, CancellationToken cancellationToken = default);

    // O dono resolveu a pendência de uma Issue parada, ou quer de volta uma encerrada que ainda é recuperável. Nulo se não é dele; InvalidOperationException se não pode voltar.
    Task<IssueDaEsteiraDto?> RetomarAsync(ProprietarioDaExecucao dono, string codigo, CancellationToken cancellationToken = default);
}
