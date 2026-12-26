using Dante.Application.Execucoes;
using Dante.Application.Grupos;

namespace Dante.Application.Esteira;

// Issue escolhida para uma autorização, com tudo o que cria o roteiro. Reaberta: a escolhida era uma retomada e já voltou ao andamento,
// sem roteiro novo. Sem escolha, Motivo diz por quê.
public sealed record EscolhaDaEsteiraDto(string Motivo, int? Issue = null, ResolucaoDeGrupoDto? Grupo = null, string? Objetivo = null,
    TimeSpan? RepetirApos = null, bool Reaberta = false)
{
    // Vez da Issue sob a autorização; passa de 1 só na operação permanente.
    public int Tentativa { get; init; } = 1;
    // Posição da Issue nova na política (a mesma da OrdemDaEsteira), que segue com a execução para a fila (#500, AD-166).
    public int? Prioridade { get; init; }
    // A autorização deixou de valer entre a listagem e a escolha (troca ou pausa): nada a dizer sobre o projeto, que já é de outra.
    public bool ForaDeVigor { get; init; }
    // A escolhida é a correção de uma PR devolvida pela revisão humana (#240, AD-165): nasce sem claim, com a PR no vínculo, e a worktree
    // parte da branch da PR. O diagnóstico do CI do head, quando houver, entra no objetivo antes da criação (Head).
    public DevolucaoDaPrDto? Devolucao { get; init; }
    public string? HeadDevolvido { get; init; }
}

// Mudou: houve efeito e vale avaliar de novo logo. RepetirApos: antes disso não adianta (CI em andamento, provedor limitado).
public sealed record AvancoDaEsteiraDto(TipoDePassoDaEsteira Passo, string Motivo, bool Mudou, TimeSpan? RepetirApos = null);

// Execução contínua sob autorização prévia (#369, AD-99), neutra de host: quem chama só marca o ritmo e cria o roteiro escolhido.
public interface IEsteiraAppService
{
    // A próxima Issue que a autorização admite agora, ou o motivo de não haver, numa escolha só entre Issue nova e retomada (#464,
    // AD-147): prioridade, a retomada no empate, quantas Issues destrava, número; a retomada que esperou o máximo passa à frente.
    // Retomada é uma Issue que a esteira encerrou porque a sessão acabou antes do fim e cuja execução ainda pode ser recuperada (#454,
    // AD-144). Escolhida a retomada, ela volta ao andamento aqui; Issue nova só é lida. Na operação permanente, encerra antes a vez
    // parada das que o dono devolveu à fila no GitHub.
    Task<EscolhaDaEsteiraDto> EscolherAsync(Guid idAutorizacao, CancellationToken cancellationToken = default);

    // Na operação permanente, encerra as Issues paradas cuja execução o dono cancelou: sem isso, elas não voltariam à fila nunca.
    Task EncerrarCanceladasAsync(Guid idAutorizacao, CancellationToken cancellationToken = default);

    // Encerra a espera das Issues paradas à espera de uma pessoa que já não precisam dela (#497, AD-163), lendo só o provedor de código:
    // PR mesclada ou Issue fechada como concluída viram entregues; a parada só por causa do CI, com a execução concluída e a PR aberta,
    // volta ao andamento para ser encaminhada à revisão sem esperar o CI. Idempotente: o que já mudou não é lido de novo.
    Task EncerrarEsperasAsync(Guid idAutorizacao, CancellationToken cancellationToken = default);

    // Um passo da Issue assumida: decide pelo ledger e executa no máximo um efeito.
    Task<AvancoDaEsteiraDto> AvancarAsync(Guid idIssueDaEsteira, CancellationToken cancellationToken = default);

    // O que validar de novo numa Issue em Revalidar; nulo quando ainda não é hora. Conteúdo que mudou para a Issue e chama o dono.
    Task<RevalidacaoDto?> PrepararRevalidacaoAsync(Guid idIssueDaEsteira, CancellationToken cancellationToken = default);

    Task RegistrarRevalidacaoAsync(RevalidacaoDto revalidacao, ResultadoDaValidacaoDto resultado, CancellationToken cancellationToken = default);

    // O dono resolveu a pendência de uma Issue parada, ou quer de volta uma encerrada que ainda é recuperável. Nulo se não é dele; InvalidOperationException se não pode voltar.
    Task<IssueDaEsteiraDto?> RetomarAsync(ProprietarioDaExecucao dono, string codigo, CancellationToken cancellationToken = default);
}
