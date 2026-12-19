using Dante.Domain.Automacao;

namespace Dante.Application.Automacao;

// Configuracao é nula quando o conteúdo gravado não passa mais nas validações (então Integra é falso).
public sealed record VersaoDaRotinaDto(Guid Id, int Numero, string HashDaConfiguracao, bool Integra,
    ConfiguracaoDaRotina? Configuracao, long IdDoAutor, DateTimeOffset CriadaEm);
