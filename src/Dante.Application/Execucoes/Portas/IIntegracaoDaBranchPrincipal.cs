using Dante.Application.Esteira;

namespace Dante.Application.Execucoes;

// Atualização da PR atrasada em relação à branch principal (#423, AD-134): a branch principal entra na worktree da execução
// por merge, nunca por rebase, com o Git fechado do GerenciadorDeWorktreesGit. O merge só acrescenta: o primeiro pai é o head
// que o D.A.N.T.E. publicou, o segundo é o commit da principal, e nenhum commit de nenhum dos lados é reescrito. Nada vai ao
// remoto; publicar é a atualização da branch da PR (AD-131), e o merge da PR na principal continua humano.
public interface IIntegracaoDaBranchPrincipal
{
    // Só leitura, sobre objetos: a principal já está no head publicado (EmDia), entra sem conflito (Atrasada) ou conflita, com os
    // arquivos e a árvore do merge (a lista completa, sempre recalculável daqui). Desconhecida, com o motivo, quando não deu para
    // calcular; ComandoExterno quando a configuração do repositório executaria comando (driver de merge, filtro), caso em que
    // nenhum merge-tree roda. Não lança por falha do Git.
    Task<AvaliacaoDaIntegracaoDto> AvaliarAsync(WorktreePlanejada worktree, string headPublicado, string principal,
        CancellationToken cancellationToken = default);

    // Integra a principal na worktree. Em dia: nada. Sem conflito: o commit de merge e a worktree nele. Com conflito: a branch
    // não anda, e a worktree recebe o resultado com os marcadores, para uma rodada do implementador. Conflito em migration:
    // nada muda. Uma atualização por worktree de cada vez; a segunda, enquanto a primeira roda, recusa. Não lança por falha
    // do Git.
    Task<DesfechoDaIntegracaoDto> IntegrarAsync(WorktreePlanejada worktree, PedidoDeIntegracaoDto pedido,
        CancellationToken cancellationToken = default);

    // A resolução do conflito como a revisão e a validação a leem: o HEAD (ainda o head publicado) e o hash canônico da
    // worktree contra ele, com os caminhos rastreados do merge (um arquivo que a principal trouxe e o .gitignore da PR ignoraria
    // continua no artefato). O merge é recalculado e precisa ser o mesmo da integração. Lança WorktreeInvalidaException se a
    // worktree não puder ser conferida ou a integração não for mais a mesma.
    Task<ResolucaoLidaDto> LerResolucaoAsync(WorktreePlanejada worktree, ReferenciaDoMergeDto merge,
        CancellationToken cancellationToken = default);

    // Grava o merge resolvido, exatamente com o conteúdo revisado e validado. O merge é recalculado do head e da principal da
    // integração e precisa dar a mesma árvore; os conflitos são os dele, nunca os informados: nenhum pode conservar marcador,
    // nenhum pode ser de migration, e a resolução não pode criar nem mudar migration além do que o merge trouxe.
    Task<DesfechoDaIntegracaoDto> ConcluirAsync(WorktreePlanejada worktree, ConclusaoDaIntegracaoDto conclusao,
        CancellationToken cancellationToken = default);

    // O commit em que a worktree está, os pais dele e o hash do conteúdo dele contra o head publicado (a mesma forma do hash da
    // resolução), e se a worktree está limpa nele. É o artefato que a validação e a publicação conferem depois do merge gravado.
    // Lança WorktreeInvalidaException se a worktree não puder ser conferida.
    Task<MergeGravadoDto> LerMergeAsync(WorktreePlanejada worktree, string headPublicado,
        CancellationToken cancellationToken = default);

    // O que o revisor da resolução precisa ver sem ler o Git (a revisão é confinada à worktree, e o diretório Git comum fica fora
    // dela): os dois lados desde a base do merge (o que a PR mudou e o que a principal trouxe) e as mudanças da resolução sobre o
    // merge automático com os marcadores, todas, inclusive adições e remoções fora dos arquivos em conflito. O merge é recalculado
    // e precisa ser o da integração, e a árvore da resolução precisa existir. Cada diferença traz a lista completa dos caminhos e
    // o patch até limite caracteres (Cortado diz que passou). Lança WorktreeInvalidaException se algo não puder ser lido.
    Task<DiferencasDaResolucaoDto> DiferencasAsync(WorktreePlanejada worktree, ReferenciaDoMergeDto merge,
        string arvoreDaResolucao, int limite, CancellationToken cancellationToken = default);

    // A posse exclusiva da atualização desta worktree enquanto um passo roda (ler, decidir, gravar o evento e executar, inclusive
    // a rodada do implementador e a revisão). Vale entre processos do host e é solta pelo sistema se o processo morrer. Nula quando
    // outro passo a segura agora: quem chama espera, sem ler nem escrever nada. Lança WorktreeInvalidaException se a worktree não
    // puder ser conferida.
    Task<IAsyncDisposable?> TravarAtualizacaoAsync(WorktreePlanejada worktree, CancellationToken cancellationToken = default);
}

public sealed record AvaliacaoDaIntegracaoDto(SituacaoFrenteAPrincipal Situacao, IReadOnlyList<string> Conflitos,
    string? Motivo = null)
{
    // A árvore do merge calculado (Atrasada e EmConflito).
    public string? Arvore { get; init; }
    // O merge não foi calculado porque a configuração local executaria comando externo: é do dono, nunca um palpite.
    public bool ComandoExterno { get; init; }
}

// A resolução na worktree como árvore Git (gravada no banco de objetos pelo retrato) e o hash dela contra o head publicado. A
// validação recebe exatamente essa árvore (AD-98 sobre árvore): o que roda é o que tem esse hash. SemDiferenca: a árvore é a da
// principal, ou seja, a PR não muda mais nada nela.
public sealed record ResolucaoLidaDto(string Head, string Arvore, string Hash, bool Vazio)
{
    public bool SemDiferenca { get; init; }
}

// HeadPublicado: o último commit que o D.A.N.T.E. publicou na branch da PR (a cadeia do ledger, AD-131). A branch da worktree
// precisa estar exatamente nele: um commit a mais, de quem for, recusa. Principal: o commit da branch principal a integrar, já
// presente no repositório cadastrado (IBaseDoRepositorio o traz).
public sealed record PedidoDeIntegracaoDto(string HeadPublicado, string Principal, AutorDoCommit Autor, string Mensagem);

// A integração com conflito, como ela foi calculada: o head, a principal e a árvore do merge (com os marcadores). A resolução e
// a conclusão só valem para exatamente essa integração.
public sealed record ReferenciaDoMergeDto(string HeadPublicado, string Principal, string ArvoreDoMerge);

// HashRevisado e ArvoreRevisada: o hash e a árvore Git exata da resolução que a revisão aprovou e a validação conferiu. O hash
// sozinho não distingue tudo (o bit executável de um arquivo novo, por exemplo): a conclusão só grava exatamente essa árvore.
public sealed record ConclusaoDaIntegracaoDto(ReferenciaDoMergeDto Merge, string HashRevisado, string ArvoreRevisada,
    AutorDoCommit Autor, string Mensagem);

// Uma diferença entre duas árvores, para leitura: os caminhos ("<status> <caminho>", todos) e o patch textual, sem filtro nem
// driver externo, até o limite pedido.
public sealed record DiferencaDto(IReadOnlyList<string> Arquivos, string Patch, bool Cortado);

// BaseDoMerge: a base comum do head publicado e da principal. LadoDaPr: base → head publicado. LadoDaPrincipal: base → principal.
// Resolucao: o merge automático (com os marcadores) → a árvore da resolução.
public sealed record DiferencasDaResolucaoDto(string BaseDoMerge, DiferencaDto LadoDaPr, DiferencaDto LadoDaPrincipal,
    DiferencaDto Resolucao);

// Pais: todos, na ordem. Limpa: nada na worktree nem no index além do commit. Arvore: a do commit (o que a validação recebe).
// SemDiferenca: a árvore do merge é a do segundo pai (a principal): a PR não muda mais nada nela.
public sealed record MergeGravadoDto(string Commit, IReadOnlyList<string> Pais, string Hash, bool Limpa)
{
    public string Arvore { get; init; } = "";
    public bool SemDiferenca { get; init; }
}

// Desfecho dito pelo Git fechado. Só Integrada e EmConflito mudam algo; Incerta pode ter mudado e nada é repetido.
public abstract record DesfechoDaIntegracaoDto
{
    private DesfechoDaIntegracaoDto()
    {
    }

    // A principal já está no head publicado: nada a fazer.
    public sealed record EmDia : DesfechoDaIntegracaoDto;

    // O commit de merge, filho do head publicado e da principal, na branch e na worktree. Arvore: a árvore Git dele.
    public sealed record Integrada(string Commit) : DesfechoDaIntegracaoDto
    {
        public string? Arvore { get; init; }
    }

    // A branch não andou; a worktree tem o resultado com os marcadores nestes arquivos. ArvoreDoMerge prende a resolução a ele.
    public sealed record EmConflito(IReadOnlyList<string> Arquivos, string ArvoreDoMerge) : DesfechoDaIntegracaoDto;

    // Conflito que toca migration: nada mudou. Só uma pessoa resolve; a esteira não gera migration.
    public sealed record ConflitoEmMigration(IReadOnlyList<string> Arquivos, IReadOnlyList<string> Migrations)
        : DesfechoDaIntegracaoDto;

    // Nada mudou, com o motivo.
    public sealed record Recusada(string Motivo) : DesfechoDaIntegracaoDto;

    public sealed record Incerta(string Motivo, string EstadoObservado) : DesfechoDaIntegracaoDto;
}
