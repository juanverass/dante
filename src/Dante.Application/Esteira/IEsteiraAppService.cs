using Dante.Application.Execucoes;
using Dante.Application.Grupos;

namespace Dante.Application.Esteira;

// Issue escolhida para uma autorização, com tudo o que cria o roteiro. Sem escolha, Motivo diz por quê.
public sealed record EscolhaDaEsteiraDto(string Motivo, int? Issue = null, ResolucaoDeGrupoDto? Grupo = null, string? Objetivo = null,
    TimeSpan? RepetirApos = null);

// Mudou: houve efeito e vale avaliar de novo logo. RepetirApos: antes disso não adianta (CI em andamento, provedor limitado).
public sealed record AvancoDaEsteiraDto(TipoDePassoDaEsteira Passo, string Motivo, bool Mudou, TimeSpan? RepetirApos = null);

// Execução contínua sob autorização prévia (#369, AD-99), neutra de host: quem chama só marca o ritmo e cria o roteiro escolhido.
public interface IEsteiraAppService
{
    // A próxima Issue que a autorização admite agora, ou o motivo de não haver. Só lê.
    Task<EscolhaDaEsteiraDto> EscolherAsync(Guid idAutorizacao, CancellationToken cancellationToken = default);

    // Um passo da Issue assumida: decide pelo ledger e executa no máximo um efeito.
    Task<AvancoDaEsteiraDto> AvancarAsync(Guid idIssueDaEsteira, CancellationToken cancellationToken = default);

    // O dono resolveu a pendência de uma Issue parada. Nulo se não é dele; InvalidOperationException se não está parada.
    Task<IssueDaEsteiraDto?> RetomarAsync(ProprietarioDaExecucao dono, string codigo, CancellationToken cancellationToken = default);
}
