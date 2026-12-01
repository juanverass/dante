using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Application.Execucoes;

// Checkpoint de handoff (#344) como o próximo implementador e a pessoa o veem: resumo sanitizado, sem transcript.
public sealed record CheckpointDeContinuidadeDto(int Numero, MotivoDoCheckpoint Motivo, TipoDePassoDoRoteiro Passo,
    int Rodada, string? PapelDeOrigem, string? PapelDeDestino, string? Alias, string? Branch, string? ShaBase,
    string? HashDasAlteracoes, IReadOnlyList<string> ArquivosAlterados, int ArquivosOmitidos, string Leituras,
    string ProximaAcao, Guid? IdEtapaDeContinuacao, DateTimeOffset CriadoEm)
{
    internal static CheckpointDeContinuidadeDto De(CheckpointDeContinuidade c) => new(c.Numero, c.Motivo, c.Passo, c.Rodada,
        c.PapelDeOrigem, c.PapelDeDestino, c.Alias, c.Branch, c.ShaBase, c.HashDasAlteracoes, c.ArquivosAlterados,
        c.ArquivosOmitidos, c.Leituras, c.ProximaAcao, c.IdEtapaDeContinuacao, c.CriadoEm);
}
