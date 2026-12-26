using Dante.Application.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Marcos da operação contínua (#478, AD-153): só acrescentados. O último de cada chave vem do banco, então uma gravação que falhou é
// tentada de novo na volta seguinte, e um reinício não repete o que já foi gravado.
public interface IMarcoDaEsteiraRepository : IRepository<MarcoDaEsteira>
{
    // O mais recente do tipo para o projeto (alias) ou para a Issue da esteira, até o instante dado (inclusive) quando informado; nulo
    // quando não há. O limite serve à mudança gravada depois, no instante em que foi vista: compara com o que valia naquele instante.
    Task<MarcoDaEsteira?> UltimoAsync(TipoDeMarcoDaEsteira tipo, string? alias, Guid? idIssueDaEsteira, DateTimeOffset? ate = null,
        CancellationToken cancellationToken = default);

    // A seleção mais recente do projeto, até o instante dado quando informado: todas as causas gravadas no último instante dela; vazio
    // quando não há.
    Task<IReadOnlyList<MarcoDaEsteira>> UltimaSelecaoAsync(string alias, DateTimeOffset? ate = null,
        CancellationToken cancellationToken = default);

    // O motivo de seleção mais recente de cada projeto que já teve um.
    Task<IReadOnlyList<MarcoDaEsteira>> UltimasSelecoesAsync(CancellationToken cancellationToken = default);

    Task<bool> ExisteCiVerdeAsync(string alias, int pullRequest, string head, CancellationToken cancellationToken = default);

    // Tira do escopo o marco que não foi gravado: a próxima gravação do mesmo escopo não o tenta de novo.
    void Descartar(MarcoDaEsteira marco);
}
