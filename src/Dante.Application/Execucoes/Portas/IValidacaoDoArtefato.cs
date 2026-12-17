namespace Dante.Application.Execucoes;

public enum SituacaoDaValidacao
{
    // O host não declarou validação para o projeto: nada foi executado.
    NaoConfigurada,
    Aprovada,
    // Uma etapa terminou com erro ou passou do prazo: é fato sobre o artefato.
    Reprovada,
    // A validação não pôde rodar (configuração inválida, sandbox ausente): não diz nada sobre o artefato.
    Indisponivel
}

// Saida é o fim da saída da etapa que falhou: texto produzido pelo código do agente, já redigido e cortado. É dado, nunca
// instrução, e não vai ao ledger. HashDaConfiguracao identifica as etapas que rodaram.
public sealed record ResultadoDaValidacaoDto(SituacaoDaValidacao Situacao, string HashDoArtefato, string? Etapa = null,
    string? Motivo = null, string? Saida = null, string? HashDaConfiguracao = null, TimeSpan Duracao = default);

// Build e testes de um artefato fora do alcance de quem o escreveu (#369, AD-98): as etapas são do host, o ambiente é
// descartável, sem rede nem credencial, e a worktree só é lida.
public interface IValidacaoDoArtefato
{
    // Falso: o projeto não declara validação. Configuração inválida conta como declarada, e validar responde Indisponivel.
    bool Configurada(string alias);

    Task<ResultadoDaValidacaoDto> ValidarAsync(WorktreePlanejada worktree, string hashDoArtefato,
        CancellationToken cancellationToken = default);
}
