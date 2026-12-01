using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// O que foi gravado sob posse (#344): a decisão, o checkpoint, as trocas e, quando o passo continua noutra etapa ou mais
// tarde, a etapa que retoma. Retomada: a execução estava aguardando cota e voltou a ter quem escreva.
public sealed record AplicacaoDaContinuidadeDto(TipoDeDecisaoDeContinuidade Tipo, string? Papel, string? De,
    DateTimeOffset? AguardarAte, string Motivo, int? NumeroDoCheckpoint, int Trocas, int MaximoDeTrocas,
    int ArquivosAlterados, Guid? IdEtapaDeContinuacao, bool Retomada);
