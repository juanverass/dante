using System.Collections.Concurrent;
using System.Text;
using Dante.Application.Esteira;
using Dante.Application.Execucoes;

namespace Dante.Infrastructure.Contextos;

// Integração da branch principal na worktree da execução (#423, AD-134). Merge, nunca rebase: o commit novo tem o head
// publicado como primeiro pai e a principal como segundo, e nenhum commit de nenhum lado é reescrito. A worktree fica presa ao
// diretório validado (AncorarAsync), como na entrega, e a branch só anda por compare-and-swap a partir do head publicado.
//
// Nenhum comando externo do repositório roda: o merge é calculado só com objetos (merge-tree --write-tree), sem configuração do
// sistema nem global, com os atributos lidos da árvore vazia (GIT_ATTR_SOURCE), então nem um driver de merge declarado no
// .gitattributes da branch nem um filtro alcançam o processo. A configuração local com filtro de conteúdo ou driver de merge
// recusa antes de tudo. Só depois do merge calculado a worktree é atualizada (read-tree -m -u do head para o resultado, que
// recusa sobrescrever alteração local). Antes disso, a worktree precisa estar exatamente no head publicado, sem nada além dele.
// Hooks, fsmonitor, gc e manutenção seguem desligados para todo processo (Iniciar).
//
// Uma atualização por worktree de cada vez: a segunda, enquanto a primeira roda, recusa sem tocar em nada. Worktrees de PRs
// diferentes são independentes (index, HEAD e branch próprios) e podem ser atualizadas ao mesmo tempo.
public sealed partial class GerenciadorDeWorktreesGit : IIntegracaoDaBranchPrincipal
{
    // O hash da árvore vazia do Git: como fonte de atributos, nenhum atributo vale.
    private const string ArvoreVazia = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> TravasDaIntegracao = new(StringComparer.Ordinal);

    public async Task<DesfechoDaIntegracaoDto> IntegrarAsync(WorktreePlanejada worktree, PedidoDeIntegracaoDto pedido,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worktree);
        ArgumentNullException.ThrowIfNull(pedido);
        if (pedido.Autor.Problema() is { } autorInvalido)
            return new DesfechoDaIntegracaoDto.Recusada($"Identidade Git inválida ({autorInvalido}); nada foi feito.");
        if (!Sha1().IsMatch(pedido.HeadPublicado) || !Sha1().IsMatch(pedido.Principal) || string.IsNullOrWhiteSpace(pedido.Mensagem))
            return new DesfechoDaIntegracaoDto.Recusada("Pedido de integração fora da forma; nada foi feito.");
        return await TravadoAsync(worktree, ancora => IntegrarAncoradoAsync(ancora, worktree, pedido, cancellationToken),
            cancellationToken);
    }

    public async Task<AvaliacaoDaIntegracaoDto> AvaliarAsync(WorktreePlanejada worktree, string headPublicado, string principal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worktree);
        if (headPublicado is null || principal is null || !Sha1().IsMatch(headPublicado) || !Sha1().IsMatch(principal))
            return new(SituacaoFrenteAPrincipal.Desconhecida, [], "head ou principal fora da forma");
        try
        {
            using var ancora = await AncorarAsync(worktree, cancellationToken);
            // Antes de qualquer merge-tree, como na integração: um driver configurado (inclusive por merge.default, sem atributo
            // nenhum) nunca chega a ser considerado.
            if (await ComandoExternoAsync(ancora, cancellationToken) is { } externo)
                return new(SituacaoFrenteAPrincipal.Desconhecida, [], externo) { ComandoExterno = true };
            foreach (var commit in new[] { headPublicado, principal })
                if (await ConsultarNaIntegracaoAsync(ancora, cancellationToken, "rev-parse", "--verify", "--quiet",
                        $"{commit}^{{commit}}") != commit)
                    return new(SituacaoFrenteAPrincipal.Desconhecida, [], $"o commit {commit[..12]} não está no repositório local");
            if ((await GitDaIntegracaoAsync(ancora, cancellationToken, "merge-base", "--is-ancestor", principal, headPublicado))
                .Codigo == 0)
                return new(SituacaoFrenteAPrincipal.EmDia, []);
            if (await MergeAsync(ancora, headPublicado, principal, cancellationToken) is not { } merge)
                return new(SituacaoFrenteAPrincipal.Desconhecida, [], "o Git não conseguiu calcular o merge");
            return merge.Conflitos.Count == 0 ? new(SituacaoFrenteAPrincipal.Atrasada, []) { Arvore = merge.Arvore }
                : new(SituacaoFrenteAPrincipal.EmConflito, merge.Conflitos) { Arvore = merge.Arvore };
        }
        catch (Exception exception) when (exception is WorktreeInvalidaException or IOException or UnauthorizedAccessException)
        {
            return new(SituacaoFrenteAPrincipal.Desconhecida, [], Curto(exception));
        }
    }

    public async Task<ResolucaoLidaDto> LerResolucaoAsync(WorktreePlanejada worktree, ReferenciaDoMergeDto merge,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worktree);
        ArgumentNullException.ThrowIfNull(merge);
        if (!ReferenciaValida(merge)) throw new WorktreeInvalidaException("A referência do merge está fora da forma.");
        using var ancora = await AncorarAsync(worktree, cancellationToken);
        var head = await HeadAsync(ancora, cancellationToken) ??
            throw new WorktreeInvalidaException("Não foi possível ler o HEAD da worktree.");
        if (head != merge.HeadPublicado)
            throw new WorktreeInvalidaException("A branch da worktree não está no head da integração.");
        if (await MergeAsync(ancora, merge.HeadPublicado, merge.Principal, cancellationToken) is not { } recalculado ||
            recalculado.Arvore != merge.ArvoreDoMerge)
            throw new WorktreeInvalidaException("O merge recalculado não é o da integração.");
        var retrato = await RetratarAsync(ancora, head, cancellationToken, merge.ArvoreDoMerge) ??
            throw new WorktreeInvalidaException("O conteúdo da worktree não pôde ser lido.");
        var daPrincipal = await ConsultarNaIntegracaoAsync(ancora, cancellationToken, "rev-parse", "--verify", "--quiet",
            $"{merge.Principal}^{{tree}}");
        ancora.Leitura.ConferirNoLugar();
        return new ResolucaoLidaDto(head, retrato.Arvore, retrato.Hash, retrato.Vazio) { SemDiferenca = daPrincipal == retrato.Arvore };
    }

    public async Task<DesfechoDaIntegracaoDto> ConcluirAsync(WorktreePlanejada worktree, ConclusaoDaIntegracaoDto conclusao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worktree);
        ArgumentNullException.ThrowIfNull(conclusao);
        if (conclusao.Autor.Problema() is { } autorInvalido)
            return new DesfechoDaIntegracaoDto.Recusada($"Identidade Git inválida ({autorInvalido}); nada foi feito.");
        if (conclusao.Merge is not { } merge || !ReferenciaValida(merge) || !Sha256().IsMatch(conclusao.HashRevisado ?? "") ||
            !Sha1().IsMatch(conclusao.ArvoreRevisada ?? "") || string.IsNullOrWhiteSpace(conclusao.Mensagem))
            return new DesfechoDaIntegracaoDto.Recusada("Pedido de conclusão fora da forma; nada foi feito.");
        return await TravadoAsync(worktree, ancora => ConcluirAncoradoAsync(ancora, worktree, conclusao, cancellationToken),
            cancellationToken);
    }

    public async Task<MergeGravadoDto> LerMergeAsync(WorktreePlanejada worktree, string headPublicado,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worktree);
        if (headPublicado is null || !Sha1().IsMatch(headPublicado)) throw new WorktreeInvalidaException("O head publicado está fora da forma.");
        using var ancora = await AncorarAsync(worktree, cancellationToken);
        var head = await HeadAsync(ancora, cancellationToken) ??
            throw new WorktreeInvalidaException("Não foi possível ler o HEAD da worktree.");
        var pais = new List<string>();
        for (var i = 1; i <= 3; i++)
        {
            if (await ConsultarNaIntegracaoAsync(ancora, cancellationToken, "rev-parse", "--verify", "--quiet", $"{head}^{i}")
                is not { } pai) break;
            if (!Sha1().IsMatch(pai)) throw new WorktreeInvalidaException("Um pai do commit não pôde ser lido.");
            pais.Add(pai);
        }
        var arvore = await ConsultarNaIntegracaoAsync(ancora, cancellationToken, "rev-parse", "--verify", "--quiet",
            $"{head}^{{tree}}");
        if (arvore is null || !Sha1().IsMatch(arvore) ||
            await HashDaArvoreAsync(ancora, headPublicado, arvore, cancellationToken) is not { } hash)
            throw new WorktreeInvalidaException("O conteúdo do commit não pôde ser lido.");
        var preparadas = await GitDaIntegracaoAsync(ancora, cancellationToken, "diff-index", "--cached", "--name-only", "-z",
            "HEAD");
        var retrato = await RetratarAsync(ancora, head, cancellationToken) ??
            throw new WorktreeInvalidaException("O conteúdo da worktree não pôde ser lido.");
        var daPrincipal = pais.Count == 2
            ? await ConsultarNaIntegracaoAsync(ancora, cancellationToken, "rev-parse", "--verify", "--quiet", $"{pais[1]}^{{tree}}")
            : null;
        ancora.Leitura.ConferirNoLugar();
        return new MergeGravadoDto(head, pais, hash, preparadas is { Codigo: 0, Saida.Length: 0 } && retrato.Vazio)
        {
            Arvore = arvore, SemDiferenca = daPrincipal == arvore
        };
    }

    public async Task<DiferencasDaResolucaoDto> DiferencasAsync(WorktreePlanejada worktree, ReferenciaDoMergeDto merge,
        string arvoreDaResolucao, int limite, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worktree);
        ArgumentNullException.ThrowIfNull(merge);
        ArgumentOutOfRangeException.ThrowIfNegative(limite);
        if (!ReferenciaValida(merge) || arvoreDaResolucao is null || !Sha1().IsMatch(arvoreDaResolucao))
            throw new WorktreeInvalidaException("A referência do merge está fora da forma.");
        using var ancora = await AncorarAsync(worktree, cancellationToken);
        if (await HeadAsync(ancora, cancellationToken) != merge.HeadPublicado)
            throw new WorktreeInvalidaException("A branch da worktree não está no head da integração.");
        if (await MergeAsync(ancora, merge.HeadPublicado, merge.Principal, cancellationToken) is not { } recalculado ||
            recalculado.Arvore != merge.ArvoreDoMerge)
            throw new WorktreeInvalidaException("O merge recalculado não é o da integração.");
        if (await ConsultarNaIntegracaoAsync(ancora, cancellationToken, "rev-parse", "--verify", "--quiet",
                $"{arvoreDaResolucao}^{{tree}}") != arvoreDaResolucao)
            throw new WorktreeInvalidaException("A árvore da resolução não está no repositório.");
        var baseDoMerge = await ConsultarNaIntegracaoAsync(ancora, cancellationToken, "merge-base", merge.HeadPublicado,
            merge.Principal);
        if (baseDoMerge is null || !Sha1().IsMatch(baseDoMerge))
            throw new WorktreeInvalidaException("A base comum do merge não pôde ser lida.");
        return new DiferencasDaResolucaoDto(baseDoMerge,
            await DiferencaAsync(ancora, baseDoMerge, merge.HeadPublicado, limite, cancellationToken),
            await DiferencaAsync(ancora, baseDoMerge, merge.Principal, limite, cancellationToken),
            await DiferencaAsync(ancora, merge.ArvoreDoMerge, arvoreDaResolucao, limite, cancellationToken));
    }

    // Só objetos, sem driver nem conversão de texto (atributos da árvore vazia, --no-ext-diff, --no-textconv).
    private async Task<DiferencaDto> DiferencaAsync(Ancora ancora, string de, string para, int limite,
        CancellationToken cancellationToken)
    {
        var nomes = await GitDaIntegracaoAsync(ancora, cancellationToken, "diff", "--no-ext-diff", "--no-textconv", "--no-color",
            "--no-renames", "--name-status", "-z", de, para);
        if (nomes.Codigo != 0) throw new WorktreeInvalidaException("As diferenças do merge não puderam ser lidas.");
        var partes = nomes.Saida.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (partes.Length % 2 != 0) throw new WorktreeInvalidaException("As diferenças do merge não puderam ser lidas.");
        var arquivos = Enumerable.Range(0, partes.Length / 2).Select(i => $"{partes[2 * i]} {partes[2 * i + 1]}").ToArray();
        var patch = await GitDaIntegracaoAsync(ancora, cancellationToken, "diff", "--no-ext-diff", "--no-textconv", "--no-color",
            "--no-renames", de, para);
        if (patch.Codigo != 0) throw new WorktreeInvalidaException("As diferenças do merge não puderam ser lidas.");
        var cortado = patch.Saida.Length > limite;
        return new DiferencaDto(arquivos, cortado ? patch.Saida[..limite] : patch.Saida, cortado);
    }

    // Arquivo da trava no diretório Git privado da worktree: fora dos arquivos de trabalho (não entra em hash nem em commit) e
    // removido com ela.
    internal const string ArquivoDaTrava = "dante-atualizacao-da-pr.lock";

    public async Task<IAsyncDisposable?> TravarAtualizacaoAsync(WorktreePlanejada worktree,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worktree);
        using var ancora = await AncorarAsync(worktree, cancellationToken);
        var caminho = Path.Combine(ancora.GitDir, ArquivoDaTrava);
        try
        {
            // FileShare.None vira flock exclusivo sem espera no Linux: outro descritor, do mesmo processo ou de outro, não o obtém.
            // O sistema o solta quando o processo morre, então uma queda nunca deixa a PR presa.
            var trava = new FileStream(caminho, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
                Options = FileOptions.None
            });
            return new TravaDaAtualizacao(trava);
        }
        catch (IOException) when (File.Exists(caminho))
        {
            return null;
        }
    }

    private sealed class TravaDaAtualizacao(FileStream arquivo) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => arquivo.DisposeAsync();
    }

    private static bool ReferenciaValida(ReferenciaDoMergeDto merge) =>
        Sha1().IsMatch(merge.HeadPublicado ?? "") && Sha1().IsMatch(merge.Principal ?? "") &&
        Sha1().IsMatch(merge.ArvoreDoMerge ?? "") && merge.HeadPublicado != merge.Principal;

    // A trava da worktree e a âncora valem até o fim da operação.
    private async Task<DesfechoDaIntegracaoDto> TravadoAsync(WorktreePlanejada worktree,
        Func<Ancora, Task<DesfechoDaIntegracaoDto>> operacao, CancellationToken cancellationToken)
    {
        var trava = TravasDaIntegracao.GetOrAdd(worktree.Caminho, _ => new SemaphoreSlim(1, 1));
        if (!await trava.WaitAsync(TimeSpan.Zero, cancellationToken))
            return new DesfechoDaIntegracaoDto.Recusada("Outra atualização desta worktree está em curso; nada foi feito.");
        try
        {
            Ancora ancora;
            try
            {
                ancora = await AncorarAsync(worktree, cancellationToken);
            }
            catch (Exception exception) when (exception is WorktreeInvalidaException or IOException or
                                                  UnauthorizedAccessException or OperationCanceledException)
            {
                return new DesfechoDaIntegracaoDto.Recusada($"A worktree não pôde ser conferida ({Curto(exception)}); nada foi feito.");
            }
            using (ancora)
                return await operacao(ancora);
        }
        finally
        {
            trava.Release();
        }
    }

    private async Task<DesfechoDaIntegracaoDto> IntegrarAncoradoAsync(Ancora ancora, WorktreePlanejada worktree,
        PedidoDeIntegracaoDto pedido, CancellationToken cancellationToken)
    {
        // 1. Sem efeito visível: a worktree no head publicado, sem nada além dele, a principal presente e o merge calculado só
        // com objetos.
        string head, arvore;
        IReadOnlyList<string> conflitos;
        try
        {
            IntervencaoNaLeitura?.Invoke("integrar", "");
            if (await ConferirAntesDoMergeAsync(ancora, pedido.HeadPublicado, pedido.Principal, cancellationToken) is
                { } recusa)
                return recusa;
            head = pedido.HeadPublicado;
            if ((await GitDaIntegracaoAsync(ancora, cancellationToken, "merge-base", "--is-ancestor", pedido.Principal,
                    head)).Codigo == 0)
                return new DesfechoDaIntegracaoDto.EmDia();
            var preparadas = await GitDaIntegracaoAsync(ancora, cancellationToken, "diff-index", "--cached", "--name-only",
                "-z", "HEAD");
            if (preparadas.Codigo != 0 || preparadas.Saida.Length > 0)
                return Recusa("A worktree tem alterações preparadas fora do head publicado");
            var retrato = await RetratarAsync(ancora, head, cancellationToken);
            if (retrato is null) return Recusa("O conteúdo da worktree não pôde ser lido");
            if (!retrato.Vazio) return Recusa("A worktree tem alterações fora do head publicado");
            if (await MergeAsync(ancora, head, pedido.Principal, cancellationToken) is not { } merge)
                return Recusa("O Git não conseguiu calcular o merge");
            (arvore, conflitos) = (merge.Arvore, merge.Conflitos);
        }
        catch (Exception exception) when (exception is WorktreeInvalidaException or IOException or
                                              UnauthorizedAccessException or OperationCanceledException)
        {
            return Recusa($"A integração não pôde ser preparada ({Curto(exception)})");
        }

        // Conflito em migration: nada é tocado, e uma pessoa resolve.
        if (ArquivosDeMigration.Filtrar(conflitos) is { Count: > 0 } migrations)
            return new DesfechoDaIntegracaoDto.ConflitoEmMigration(conflitos, migrations);

        // 2. Com conflito, a branch não anda: a worktree recebe o resultado com os marcadores, e o index acompanha.
        if (conflitos.Count > 0)
        {
            if (await AtualizarAWorktreeAsync(ancora, head, arvore, cancellationToken) is { } falha)
                return await IncertaAsync(ancora, worktree, falha);
            return new DesfechoDaIntegracaoDto.EmConflito(conflitos, arvore);
        }

        // 3. Sem conflito: o commit de merge com a árvore calculada, a branch por compare-and-swap e a worktree nele.
        return await GravarMergeAsync(ancora, worktree, head, pedido.Principal, arvore, pedido.Autor, pedido.Mensagem,
            atualizarArquivos: true, cancellationToken);
    }

    // A conclusão vale só para a integração que deixou o conflito: o merge do head e da principal dela é recalculado e precisa dar a
    // mesma árvore (outra principal, mesmo com o mesmo conteúdo na worktree, daria outra), e os conflitos são os dele.
    private async Task<DesfechoDaIntegracaoDto> ConcluirAncoradoAsync(Ancora ancora, WorktreePlanejada worktree,
        ConclusaoDaIntegracaoDto conclusao, CancellationToken cancellationToken)
    {
        var referencia = conclusao.Merge;
        string arvore;
        try
        {
            IntervencaoNaLeitura?.Invoke("concluir", "");
            if (await ConferirAntesDoMergeAsync(ancora, referencia.HeadPublicado, referencia.Principal, cancellationToken) is
                { } recusa)
                return recusa;
            if ((await GitDaIntegracaoAsync(ancora, cancellationToken, "merge-base", "--is-ancestor", referencia.Principal,
                    referencia.HeadPublicado)).Codigo == 0)
                return Recusa("A branch principal já está no head publicado; não há merge a concluir");
            if (await MergeAsync(ancora, referencia.HeadPublicado, referencia.Principal, cancellationToken) is not { } merge)
                return Recusa("O Git não conseguiu recalcular o merge");
            if (merge.Arvore != referencia.ArvoreDoMerge)
                return Recusa("O merge recalculado não é o da integração (outro head ou outra principal)");
            if (merge.Conflitos.Count == 0)
                return Recusa("O merge não tem conflito a resolver; ele é gravado pela integração");
            if (ArquivosDeMigration.Filtrar(merge.Conflitos) is { Count: > 0 } migrations)
                return new DesfechoDaIntegracaoDto.ConflitoEmMigration(merge.Conflitos, migrations);
            var retrato = await RetratarAsync(ancora, referencia.HeadPublicado, cancellationToken, referencia.ArvoreDoMerge);
            if (retrato is null) return Recusa("O conteúdo da worktree não pôde ser lido");
            // O hash e a árvore exata: o hash sozinho não vê, por exemplo, o bit executável de um arquivo novo.
            if (retrato.Hash != conclusao.HashRevisado || retrato.Arvore != conclusao.ArvoreRevisada)
                return Recusa("A resolução mudou depois da revisão e da validação");
            var resolvida = await EntradasAsync(ancora, retrato.Arvore, cancellationToken);
            if (await ComMarcadorAsync(ancora, resolvida, merge.Conflitos, cancellationToken) is { } marcado)
                return Recusa($"Ainda há marcador de conflito em {marcado}");
            // A rodada resolve o conflito; migration, só a que o merge trouxe, como ele trouxe.
            var doMerge = await EntradasAsync(ancora, merge.Arvore, cancellationToken);
            if (resolvida.Keys.Union(doMerge.Keys).Where(ArquivosDeMigration.Eh).Order(StringComparer.Ordinal)
                    .FirstOrDefault(c => resolvida.GetValueOrDefault(c) != doMerge.GetValueOrDefault(c)) is { } migration)
                return Recusa($"A resolução cria ou altera a migration {migration}; a esteira não gera migration");
            arvore = retrato.Arvore;
        }
        catch (Exception exception) when (exception is WorktreeInvalidaException or IOException or
                                              UnauthorizedAccessException or OperationCanceledException)
        {
            return Recusa($"A conclusão não pôde ser preparada ({Curto(exception)})");
        }
        // Os arquivos já são a resolução: só o index acompanha o commit.
        return await GravarMergeAsync(ancora, worktree, referencia.HeadPublicado, referencia.Principal, arvore, conclusao.Autor,
            conclusao.Mensagem, atualizarArquivos: false, cancellationToken);
    }

    private sealed record MergeCalculado(string Arvore, IReadOnlyList<string> Conflitos);

    // O merge só com objetos: "<árvore>\0<caminho em conflito>\0…", código 0 sem conflito e 1 com conflito; qualquer outro código
    // ou forma é falha (nulo).
    //
    // Todo merge-tree passa por aqui, e aqui a configuração é conferida antes (avaliação, integração, releitura da resolução e
    // conclusão): um comando externo configurado lança WorktreeInvalidaException sem que o merge rode.
    private async Task<MergeCalculado?> MergeAsync(Ancora ancora, string head, string principal,
        CancellationToken cancellationToken)
    {
        if (await ComandoExternoAsync(ancora, cancellationToken) is { } externo) throw new WorktreeInvalidaException(externo);
        var merge = await GitDaIntegracaoAsync(ancora, cancellationToken, "merge-tree", "--write-tree", "--name-only",
            "--no-messages", "-z", head, principal);
        var partes = merge.Saida.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (merge.Codigo is not (0 or 1) || partes.Length == 0 || !Sha1().IsMatch(partes[0])) return null;
        var conflitos = partes.Skip(1).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return (merge.Codigo == 1) == (conflitos.Length > 0) ? new MergeCalculado(partes[0], conflitos) : null;
    }

    // Caminho → "<modo> <oid>" de uma árvore inteira.
    private async Task<Dictionary<string, string>> EntradasAsync(Ancora ancora, string arvore,
        CancellationToken cancellationToken)
    {
        var lista = await GitDaIntegracaoAsync(ancora, cancellationToken, "ls-tree", "-r", "-z", "--full-tree", arvore);
        if (lista.Codigo != 0) throw new WorktreeInvalidaException("Uma árvore do merge não pôde ser lida.");
        var entradas = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in lista.Saida.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = item.IndexOf('\t');
            var campos = tab < 0 ? [] : item[..tab].Split(' ');
            if (campos.Length != 3 || !Sha1().IsMatch(campos[2]))
                throw new WorktreeInvalidaException("Uma árvore do merge não pôde ser lida.");
            entradas[item[(tab + 1)..]] = $"{campos[0]} {campos[2]}";
        }
        return entradas;
    }

    // Recusas comuns, sem efeito: comando externo configurado, branch fora do head publicado (um commit a mais, de quem for,
    // nunca é sobrescrito) e principal ausente.
    private async Task<DesfechoDaIntegracaoDto?> ConferirAntesDoMergeAsync(Ancora ancora, string headPublicado,
        string principal, CancellationToken cancellationToken)
    {
        if (await ComandoExternoAsync(ancora, cancellationToken) is { } externo) return Recusa(externo);
        var head = await HeadAsync(ancora, cancellationToken);
        if (head is null) return Recusa("Não foi possível ler o HEAD da worktree");
        if (head != headPublicado)
            return Recusa("A branch da worktree não está no head publicado da PR (commit a mais ou histórico diferente); " +
                "nenhum commit é sobrescrito");
        var lido = await ConsultarNaIntegracaoAsync(ancora, cancellationToken, "rev-parse", "--verify", "--quiet",
            $"{principal}^{{commit}}");
        return lido == principal ? null : Recusa("O commit da branch principal não está no repositório local");
    }

    // Nulo quando nenhuma configuração lida pelo Git (local, incluídas, de ambiente) declara filtro de conteúdo ou driver de merge;
    // senão, o motivo. Sem leitura, também recusa.
    private async Task<string?> ComandoExternoAsync(Ancora ancora, CancellationToken cancellationToken)
    {
        var comandos = await GitDaIntegracaoAsync(ancora, cancellationToken, "config", "--null", "--get-regexp",
            ExpressaoDaIntegracao);
        if (comandos.Codigo == 0)
            return "O Git deste repositório tem filtro de conteúdo ou driver de merge configurado (" +
                string.Join(", ", comandos.Saida.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Select(item => item.Split('\n', 2)[0]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                    .Take(5)) + "), que executa comando externo";
        return comandos.Codigo == 1 ? null : "Não foi possível ler a configuração do Git";
    }

    // O primeiro arquivo em conflito que ainda tem marcador na árvore da resolução; nulo se nenhum.
    private async Task<string?> ComMarcadorAsync(Ancora ancora, IReadOnlyDictionary<string, string> resolvida,
        IReadOnlyList<string> arquivos, CancellationToken cancellationToken)
    {
        foreach (var arquivo in arquivos)
        {
            // Removido na resolução, ou link e submódulo: não há texto a conferir.
            if (resolvida.GetValueOrDefault(arquivo)?.Split(' ') is not [var modo, var blob] || modo is not ("100644" or "100755"))
                continue;
            using var bytes = new MemoryStream();
            if (!await LerBlobAsync(ancora, blob, null, bytes, cancellationToken))
                throw new WorktreeInvalidaException("Um arquivo da resolução não pôde ser lido.");
            if (TemMarcador(bytes.ToArray())) return arquivo;
        }
        return null;
    }

    internal static bool TemMarcador(byte[] conteudo)
    {
        var texto = Encoding.UTF8.GetString(conteudo);
        return texto.Split('\n').Any(linha => linha.StartsWith("<<<<<<<", StringComparison.Ordinal) ||
                                              linha.StartsWith(">>>>>>>", StringComparison.Ordinal));
    }

    // read-tree -m -u do head para o alvo: só os arquivos que mudam são escritos, e o Git recusa sobrescrever alteração local.
    // Nulo quando deu certo; senão, o motivo.
    private async Task<string?> AtualizarAWorktreeAsync(Ancora ancora, string head, string alvo,
        CancellationToken cancellationToken)
    {
        try
        {
            IntervencaoNaLeitura?.Invoke("atualizar", "");
            ancora.Leitura.ConferirNoLugar();
            // O index da entrega não tem os dados de stat dos arquivos (read-tree sem -u): sem renovar, o Git os vê como
            // alterados. A renovação só compara; o que estiver de fato alterado continua recusado pelo read-tree.
            await GitDaIntegracaoAsync(ancora, cancellationToken, "update-index", "-q", "--refresh");
            var lido = await GitDaIntegracaoAsync(ancora, cancellationToken, "read-tree", "-m", "-u", head, alvo);
            return lido.Codigo == 0 ? null : "O Git recusou atualizar a worktree" + Detalhe(lido.Erro);
        }
        catch (Exception exception) when (exception is WorktreeInvalidaException or IOException or OperationCanceledException)
        {
            return $"A atualização da worktree foi interrompida ({Curto(exception)})";
        }
    }

    // O commit de merge e o único movimento de ref: a branch da execução do head publicado para ele, por compare-and-swap.
    private async Task<DesfechoDaIntegracaoDto> GravarMergeAsync(Ancora ancora, WorktreePlanejada worktree, string head,
        string principal, string arvore, AutorDoCommit autor, string mensagem, bool atualizarArquivos,
        CancellationToken cancellationToken)
    {
        string novo;
        try
        {
            var objeto = await GitDaIntegracaoAsync(ancora, Ambiente(autor), cancellationToken, "commit-tree",
                "--no-gpg-sign", "-p", head, "-p", principal, "-m", mensagem, arvore);
            if (objeto.Codigo != 0 || !Sha1().IsMatch(objeto.Saida))
                return Recusa("O Git recusou criar o commit de merge" + Detalhe(objeto.Erro));
            novo = objeto.Saida;
            IntervencaoNaLeitura?.Invoke("mover", "");
            ancora.Leitura.ConferirNoLugar();
        }
        catch (Exception exception) when (exception is WorktreeInvalidaException or IOException or OperationCanceledException)
        {
            return Recusa($"O commit de merge não foi criado ({Curto(exception)})");
        }
        string? falha = null;
        try
        {
            var movida = await GitDaIntegracaoAsync(ancora, cancellationToken, "update-ref", "-m", MensagemDaIntegracao,
                $"refs/heads/{worktree.Branch}", novo, head);
            if (movida.Codigo != 0) falha = "O Git recusou mover a branch" + Detalhe(movida.Erro);
        }
        catch (Exception exception) when (exception is WorktreeInvalidaException or IOException or OperationCanceledException)
        {
            falha = "A gravação do merge foi interrompida";
        }
        var referencia = await TentarAsync(() => ConsultarNaIntegracaoAsync(ancora, CancellationToken.None, "rev-parse",
            "--verify", "--quiet", $"refs/heads/{worktree.Branch}^{{commit}}"));
        if (referencia == head && falha is not null) return Recusa(falha);
        if (referencia != novo)
            return await IncertaAsync(ancora, worktree, falha ?? "A branch não está no commit de merge gravado");
        var depois = atualizarArquivos
            ? await AtualizarAWorktreeAsync(ancora, head, novo, CancellationToken.None)
            : await TentarAsync(async () => (await GitDaIntegracaoAsync(ancora, CancellationToken.None, "read-tree", arvore))
                .Codigo == 0 ? null : "O index da worktree não acompanhou o merge");
        if (depois is not null)
            return await IncertaAsync(ancora, worktree, $"O merge foi gravado na branch, mas a worktree não acompanhou ({depois})");
        return new DesfechoDaIntegracaoDto.Integrada(novo) { Arvore = arvore };
    }

    private async Task<DesfechoDaIntegracaoDto> IncertaAsync(Ancora ancora, WorktreePlanejada worktree, string motivo) =>
        new DesfechoDaIntegracaoDto.Incerta(motivo + "; o resultado não é conhecido e nada será repetido.",
            await DescreverAncoradoAsync(ancora, worktree, CancellationToken.None));

    private static DesfechoDaIntegracaoDto.Recusada Recusa(string motivo) => new($"{motivo}; nada foi feito.");

    internal const string MensagemDaIntegracao = "dante: integração da branch principal";

    // Filtro de conteúdo e driver de merge: os dois comandos externos que um merge e uma atualização da worktree acionariam.
    internal const string ExpressaoDaIntegracao = "^(filter\\..*\\.(clean|smudge|process)|merge\\..*\\.driver)$";

    // Os comandos da integração: consultas, o merge só sobre objetos, a atualização da worktree do head para um resultado,
    // o commit com os dois pais e a branch por compare-and-swap. Nunca merge porcelana, rebase, reset, checkout ou push.
    internal static bool DaIntegracao(IReadOnlyList<string> argumentos) => Permitido(argumentos) && argumentos switch
    {
        ["rev-parse", ..] or ["symbolic-ref", "--quiet", "HEAD"] => true,
        ["config", "--null", "--get-regexp", ExpressaoDaIntegracao] => true,
        ["diff-index", "--cached", "--name-only", "-z", "HEAD"] => true,
        ["merge-base", "--is-ancestor", _, _] or ["merge-base", _, _] or ["merge-tree", ..] or ["read-tree", ..] => true,
        ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--no-renames", ..] => true,
        ["update-index", "-q", "--refresh"] => true,
        ["ls-tree", "-r", "-z", "--full-tree", _] => true,
        ["commit-tree", "--no-gpg-sign", "-p", _, "-p", _, "-m", _, _] => true,
        ["update-ref", "-m", MensagemDaIntegracao, _, _, _] => true,
        _ => false
    };

    // Sem configuração do sistema nem global, atributos só da árvore vazia, nenhuma busca preguiçosa de objetos, e GIT_DIR fixo
    // no diretório Git da âncora.
    private Task<(int Codigo, string Saida, string Erro)> GitDaIntegracaoAsync(Ancora ancora,
        IReadOnlyDictionary<string, string>? ambiente, CancellationToken cancellationToken, params string[] argumentos)
    {
        if (!DaIntegracao(argumentos)) throw new InvalidOperationException("Comando Git fora do conjunto da integração.");
        var completo = ComGitDir(ancora, ambiente);
        completo["GIT_NO_LAZY_FETCH"] = "1";
        completo["GIT_CONFIG_NOSYSTEM"] = "1";
        completo["GIT_CONFIG_GLOBAL"] = "/dev/null";
        completo["GIT_ATTR_NOSYSTEM"] = "1";
        completo["GIT_ATTR_SOURCE"] = ArvoreVazia;
        // merge.default escolhe um driver mesmo sem atributo: fixado no de texto do próprio Git, acima de qualquer arquivo.
        completo["GIT_CONFIG_COUNT"] = "3";
        completo["GIT_CONFIG_KEY_0"] = "core.attributesFile";
        completo["GIT_CONFIG_VALUE_0"] = "/dev/null";
        completo["GIT_CONFIG_KEY_1"] = "merge.default";
        completo["GIT_CONFIG_VALUE_1"] = "text";
        // Os caminhos dos patches que o revisor lê como estão, sem escapes octais.
        completo["GIT_CONFIG_KEY_2"] = "core.quotePath";
        completo["GIT_CONFIG_VALUE_2"] = "false";
        return GitAsync(ancora.Cwd, completo, null, cancellationToken, argumentos);
    }

    private Task<(int Codigo, string Saida, string Erro)> GitDaIntegracaoAsync(Ancora ancora,
        CancellationToken cancellationToken, params string[] argumentos) =>
        GitDaIntegracaoAsync(ancora, null, cancellationToken, argumentos);

    private async Task<string?> ConsultarNaIntegracaoAsync(Ancora ancora, CancellationToken cancellationToken,
        params string[] argumentos)
    {
        var resultado = await GitDaIntegracaoAsync(ancora, cancellationToken, argumentos);
        return resultado.Codigo == 0 ? resultado.Saida : null;
    }
}
