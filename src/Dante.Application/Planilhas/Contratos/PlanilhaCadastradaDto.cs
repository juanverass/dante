namespace Dante.Application.Planilhas;

// Perfil local de uma planilha autorizada: alias, ID do provedor e descrições opcionais. Leitura automática só ocorre
// em planilha cadastrada.
public sealed record PlanilhaCadastradaDto
{
    public string Alias { get; init; } = string.Empty;
    public string IdDaPlanilha { get; init; } = string.Empty;
    public string? Titulo { get; init; }
    public string? Descricao { get; init; }
    public IReadOnlyList<RegiaoConhecidaDto> Regioes { get; init; } = [];
    // Projetos operacionais (pela chave) cujas execuções automáticas podem usar a planilha (#430, AD-130). Fora deles, numa execução
    // automática, ela não existe. As sessões interativas não dependem disto.
    public IReadOnlyList<string> Projetos { get; init; } = [];
    public DateTimeOffset CadastradaEm { get; init; }
}
