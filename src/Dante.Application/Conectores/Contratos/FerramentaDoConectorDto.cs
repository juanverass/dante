using Dante.Domain.Execucoes;

namespace Dante.Application.Conectores;

// Ferramenta declarada no host: nome e risco vêm do arquivo do conector, nunca do servidor.
public sealed record FerramentaDoConectorDto(string Nome, ClasseDeRisco Risco, SituacaoDaFerramenta Situacao);
