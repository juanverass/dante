namespace Dante.Application.SegurancaDoBrain;

// Quem trabalha e para quê, fixado pelo orquestrador a partir do ledger (#421, AD-123); vai para a proveniência da captura.
// Nada aqui vem do agente nem do texto da sessão.
public sealed record OrigemDaMemoriaDto(string Agente, int VersaoDoAgente, string ProjetoOperacional, string? Equipe,
    string? Demanda);
