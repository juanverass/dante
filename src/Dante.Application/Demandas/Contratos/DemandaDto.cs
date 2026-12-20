using Dante.Domain.Demandas;

namespace Dante.Application.Demandas;

public sealed record DemandaDto
{
    public Guid Id { get; init; }
    public long Numero { get; init; }
    public string Codigo { get; init; } = "";
    public string ChaveDoProjeto { get; init; } = "";
    public string Titulo { get; init; } = "";
    public string Objetivo { get; init; } = "";
    public string HashDoObjetivoOriginal { get; init; } = "";
    public IReadOnlyList<string> CriteriosDeAceite { get; init; } = [];
    public TipoDeDestinatario TipoDeDestinatario { get; init; }
    public string Destinatario { get; init; } = "";
    public PrioridadeDaDemanda Prioridade { get; init; }
    public DateTimeOffset? Prazo { get; init; }
    public OrigemDaDemanda Origem { get; init; }
    public string? ReferenciaDaOrigem { get; init; }
    public string ChaveDeDeduplicacao { get; init; } = "";
    public EstadoDaDemanda Estado { get; init; }
    public string? Motivo { get; init; }
    // Códigos D… de que esta demanda depende, em ordem de número.
    public IReadOnlyList<string> Dependencias { get; init; } = [];
    public DateTimeOffset CriadaEm { get; init; }
    public DateTimeOffset AtualizadaEm { get; init; }
}

// Criada é falso quando a chave de deduplicação devolveu uma demanda já gravada.
public sealed record CriacaoDeDemandaDto(DemandaDto Demanda, bool Criada);
