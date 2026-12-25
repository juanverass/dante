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

    // O artefato como árvore Git exata (#423, AD-134): a fonte é o head publicado com essa árvore por cima, inteira, sem sobrepor
    // a worktree e sem limpar ignorados (um arquivo rastreado pelo merge que o .gitignore casaria continua). O hash é o do artefato
    // que a árvore representa, lido junto com ela pelo mesmo Git fechado; quem chama confere depois que a worktree ainda é essa
    // árvore. Quem não sabe validar uma árvore responde Indisponivel, sem validar outra coisa no lugar.
    Task<ResultadoDaValidacaoDto> ValidarArvoreAsync(WorktreePlanejada worktree, string head, string arvore, string hashDoArtefato,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ResultadoDaValidacaoDto(SituacaoDaValidacao.Indisponivel, hashDoArtefato,
            Motivo: "Esta validação não sabe validar uma árvore Git."));
}
