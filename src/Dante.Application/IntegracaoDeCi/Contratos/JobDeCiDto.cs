namespace Dante.Application.IntegracaoDeCi;

// Estado indefinido é recusado na fronteira, também por `with`: nunca chega à consolidação.
public sealed record JobDeCiDto
{
    private readonly EstadoDaExecucao estado;

    public required long IdDoJob { get; init; }
    public required string Nome { get; init; }
    public required EstadoDaExecucao Estado { get => estado; init => estado = CiValidator.ExigirDefinido(value, nameof(Estado)); }
    public required Uri UrlOficial { get; init; }
    // Quando o job entrou na fila desta tentativa (cada reexecução cria jobs novos). Opcional: o provedor pode não informar.
    public DateTimeOffset? CriadoEm { get; init; }
    public DateTimeOffset? IniciadoEm { get; init; }
    public DateTimeOffset? ConcluidoEm { get; init; }
    public IReadOnlyList<EtapaDeJobDeCiDto> Etapas { get; init; } = [];
}
