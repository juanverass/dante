namespace Dante.Application.Execucoes;

// O que o ledger guarda de uma validação (#369, AD-98): só metadados.
public sealed record ValidacaoRegistradaDto(SituacaoDaValidacao Situacao, string HashDoArtefato, string? Etapa, int Tentativa,
    string? HashDaConfiguracao, DateTimeOffset Quando);
