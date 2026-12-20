using Dante.Domain.Demandas;

namespace Dante.Application.Demandas;

// Dependencias: códigos D… (ou números) de demandas do mesmo dono. ChaveDeDeduplicacao: a mesma chave no mesmo projeto
// devolve a demanda já gravada, sem conferir nem alterar o resto do pedido.
public sealed record NovaDemandaDto(string ChaveDoProjeto, string Titulo, string Objetivo,
    TipoDeDestinatario TipoDeDestinatario, string Destinatario, OrigemDaDemanda Origem, string ChaveDeDeduplicacao)
{
    public IReadOnlyList<string> CriteriosDeAceite { get; init; } = [];
    public PrioridadeDaDemanda Prioridade { get; init; } = PrioridadeDaDemanda.Media;
    public DateTimeOffset? Prazo { get; init; }
    public string? ReferenciaDaOrigem { get; init; }
    public IReadOnlyList<string> Dependencias { get; init; } = [];
    // Nasce em Pronta em vez de Rascunho.
    public bool Pronta { get; init; }
}
