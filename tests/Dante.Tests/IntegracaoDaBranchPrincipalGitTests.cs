using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Infrastructure.Contextos;

namespace Dante.Tests;

// #423 (AD-134): a branch principal entra na worktree da PR por merge, com Git e filesystem reais. O commit de merge tem o head
// publicado e a principal como pais, nenhum commit é reescrito, o conflito em migration não toca em nada, e a resolução de um
// conflito só é gravada exatamente como revisada. Nada vai ao remoto, e o checkout principal não muda.
public sealed class IntegracaoDaBranchPrincipalGitTests : IDisposable
{
    private static readonly AutorDoCommit Autor = new("Dante Bot", "dante@example.com");
    private readonly RepositorioGitDeTeste temp = new();

    public void Dispose() => temp.Dispose();

    [Fact]
    public async Task SemConflitoGravaUmMergeComOsDoisPaisESemReescreverNenhumCommit()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "README.md", "# mudado por uma pessoa\n", "novo-na-main.txt", "novo\n");
        var checkout = RepositorioGitDeTeste.Impressao(repo.Caminho);

        var desfecho = await gerenciador.IntegrarAsync(w, Pedido(head, principal));

        var merge = Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(desfecho).Commit;
        Assert.Equal(merge, Git(w, "rev-parse", "HEAD"));
        Assert.Equal(merge, RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", $"refs/heads/{w.Branch}"));
        Assert.Equal($"{merge} {head} {principal}", Git(w, "log", "-1", "--format=%H %P"));
        Assert.Equal("Dante Bot <dante@example.com>|Dante Bot <dante@example.com>",
            Git(w, "log", "-1", "--format=%an <%ae>|%cn <%ce>"));
        Assert.Equal("merge da principal", Git(w, "log", "-1", "--format=%B"));
        // Os dois lados intactos: o commit da PR e o da pessoa continuam na história, com os mesmos SHAs.
        RepositorioGitDeTeste.Git(w.Caminho, "merge-base", "--is-ancestor", head, merge);
        RepositorioGitDeTeste.Git(w.Caminho, "merge-base", "--is-ancestor", principal, merge);
        Assert.Equal(principal, RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", "main"));
        // A worktree está no merge, com o conteúdo dos dois lados e nada pendente.
        Assert.Equal("", Estado(w));
        Assert.Equal("da PR\n", File.ReadAllText(Path.Combine(w.Caminho, "codigo.txt")));
        Assert.Equal("# mudado por uma pessoa\n", File.ReadAllText(Path.Combine(w.Caminho, "README.md")));
        Assert.Equal("novo\n", File.ReadAllText(Path.Combine(w.Caminho, "novo-na-main.txt")));
        Assert.Equal(checkout, RepositorioGitDeTeste.Impressao(repo.Caminho));

        // A principal já está na PR: em dia, e nada muda.
        Assert.IsType<DesfechoDaIntegracaoDto.EmDia>(await gerenciador.IntegrarAsync(w, Pedido(merge, principal)));
        Assert.Equal(merge, Git(w, "rev-parse", "HEAD"));
    }

    // O hash canônico não distingue o bit executável de um arquivo novo; a conclusão confere também a árvore exata e só grava a
    // revisada. Lida de novo, a árvore nova é outra, e só ela (revisada e validada de novo) pode ser gravada.
    [Fact]
    public async Task ConclusaoExigeAArvoreRevisadaMesmoComOMesmoHash()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "codigo.txt", "da principal\n", "script.sh", "echo oi\n");
        var conflito = Assert.IsType<DesfechoDaIntegracaoDto.EmConflito>(await gerenciador.IntegrarAsync(w, Pedido(head, principal)));
        var merge = new ReferenciaDoMergeDto(head, principal, conflito.ArvoreDoMerge);
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "da PR e da principal\n");
        var revisada = await gerenciador.LerResolucaoAsync(w, merge);

        File.SetUnixFileMode(Path.Combine(w.Caminho, "script.sh"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var executavel = await gerenciador.LerResolucaoAsync(w, merge);
        Assert.Equal(revisada.Hash, executavel.Hash);
        Assert.NotEqual(revisada.Arvore, executavel.Arvore);

        Assert.Contains("mudou depois da revisão", Recusa(await gerenciador.ConcluirAsync(w, Conclusao(merge, revisada))));
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));
        var gravado = Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(await gerenciador.ConcluirAsync(w, Conclusao(merge, executavel)));
        Assert.Equal(executavel.Arvore, gravado.Arvore);
        Assert.Equal(executavel.Arvore, Git(w, "rev-parse", "HEAD^{tree}"));
        Assert.StartsWith("100755", Git(w, "ls-tree", "HEAD", "script.sh"));
    }

    // O que o revisor lê no lugar do Git: os dois lados desde a base comum e tudo o que a resolução mudou sobre o merge automático,
    // só com objetos; a referência precisa ser a da integração.
    [Fact]
    public async Task DiferencasDaResolucaoTrazemOsDoisLadosETudoOQueAResolucaoMudou()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "codigo.txt", "da principal\n", "ação/novo.txt", "da principal\n");
        var conflito = Assert.IsType<DesfechoDaIntegracaoDto.EmConflito>(await gerenciador.IntegrarAsync(w, Pedido(head, principal)));
        var merge = new ReferenciaDoMergeDto(head, principal, conflito.ArvoreDoMerge);
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "resolvido\n");
        File.Delete(Path.Combine(w.Caminho, "ação/novo.txt"));
        File.WriteAllText(Path.Combine(w.Caminho, "extra.txt"), "fora do conflito\n");
        var lida = await gerenciador.LerResolucaoAsync(w, merge);

        var diferencas = await gerenciador.DiferencasAsync(w, merge, lida.Arvore, 100_000);
        Assert.Equal(["M codigo.txt"], diferencas.LadoDaPr.Arquivos);
        Assert.Equal(["A ação/novo.txt", "M codigo.txt"], diferencas.LadoDaPrincipal.Arquivos);
        Assert.Equal(["A extra.txt", "D ação/novo.txt", "M codigo.txt"], diferencas.Resolucao.Arquivos.Order(StringComparer.Ordinal));
        // Caminhos legíveis, sem escape octal, e o marcador removido aparece como removido.
        Assert.Contains("b/ação/novo.txt", diferencas.LadoDaPrincipal.Patch);
        Assert.Contains("-<<<<<<<", diferencas.Resolucao.Patch);
        Assert.Contains("+fora do conflito", diferencas.Resolucao.Patch);
        var cortada = await gerenciador.DiferencasAsync(w, merge, lida.Arvore, 10);
        Assert.True(cortada.Resolucao.Cortado);
        Assert.Equal(10, cortada.Resolucao.Patch.Length);
        Assert.Equal(diferencas.Resolucao.Arquivos, cortada.Resolucao.Arquivos);

        await Assert.ThrowsAsync<WorktreeInvalidaException>(() =>
            gerenciador.DiferencasAsync(w, merge with { ArvoreDoMerge = lida.Arvore }, lida.Arvore, 100_000));
        await Assert.ThrowsAsync<WorktreeInvalidaException>(() =>
            gerenciador.DiferencasAsync(w, merge, new string('5', 40), 100_000));
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task CommitAlemDoHeadPublicadoOuWorktreeSujaRecusamSemTocarEmNada()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "README.md", "# outro\n");

        // Alteração local fora do head: recusada, e o arquivo fica como estava.
        File.WriteAllText(Path.Combine(w.Caminho, "rascunho.txt"), "de alguém\n");
        Assert.Contains("alterações fora do head publicado", Recusa(await gerenciador.IntegrarAsync(w, Pedido(head, principal))));
        Assert.Equal("de alguém\n", File.ReadAllText(Path.Combine(w.Caminho, "rascunho.txt")));
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));
        File.Delete(Path.Combine(w.Caminho, "rascunho.txt"));

        // Um commit de uma pessoa sobre o head publicado: a branch não está no head esperado, e ele nunca é sobrescrito.
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "de uma pessoa\n");
        RepositorioGitDeTeste.Git(w.Caminho, "add", "-A");
        RepositorioGitDeTeste.Git(w.Caminho, "-c", "user.name=p", "-c", "user.email=p@p", "commit", "-q", "-m", "pessoa");
        var daPessoa = Git(w, "rev-parse", "HEAD");
        var estado = Estado(w);
        Assert.Contains("head publicado", Recusa(await gerenciador.IntegrarAsync(w, Pedido(head, principal))));
        Assert.Equal((daPessoa, estado), (Git(w, "rev-parse", "HEAD"), Estado(w)));
        Assert.Equal("de uma pessoa\n", File.ReadAllText(Path.Combine(w.Caminho, "codigo.txt")));

        // Pedido fora da forma, principal ausente e identidade inválida também não tocam em nada.
        Assert.Contains("fora da forma", Recusa(await gerenciador.IntegrarAsync(w, Pedido("HEAD", principal))));
        Assert.Contains("não está no repositório local", Recusa(await gerenciador.IntegrarAsync(w,
            Pedido(daPessoa, new string('a', 40)))));
        Assert.Contains("Identidade Git inválida", Recusa(await gerenciador.IntegrarAsync(w,
            new PedidoDeIntegracaoDto(daPessoa, principal, new AutorDoCommit("", "a@b.c"), "m"))));
        Assert.Equal(daPessoa, Git(w, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task ConflitoDeixaOsMarcadoresParaOImplementadorEConcluiSoNoHashRevisado()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "codigo.txt", "da principal\n", "outro.txt", "sem conflito\n");
        var avaliada = await gerenciador.AvaliarAsync(w, head, principal);
        Assert.Equal(Dante.Application.Esteira.SituacaoFrenteAPrincipal.EmConflito, avaliada.Situacao);
        Assert.Equal(["codigo.txt"], avaliada.Conflitos);

        var conflito = Assert.IsType<DesfechoDaIntegracaoDto.EmConflito>(await gerenciador.IntegrarAsync(w, Pedido(head, principal)));
        var merge = new ReferenciaDoMergeDto(head, principal, conflito.ArvoreDoMerge);

        Assert.Equal(["codigo.txt"], conflito.Arquivos);
        // A branch não andou; a worktree tem o resultado, com os marcadores, para a rodada do implementador.
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));
        Assert.Equal(head, RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", $"refs/heads/{w.Branch}"));
        var marcado = File.ReadAllText(Path.Combine(w.Caminho, "codigo.txt"));
        Assert.Contains("<<<<<<<", marcado);
        Assert.Contains("da PR", marcado);
        Assert.Contains("da principal", marcado);
        Assert.Equal("sem conflito\n", File.ReadAllText(Path.Combine(w.Caminho, "outro.txt")));
        // Uma segunda integração com a worktree assim recusa: não há sobreposição de rodadas.
        Assert.Contains("fora do head publicado", Recusa(await gerenciador.IntegrarAsync(w, Pedido(head, principal))));

        // Com marcador, não há conclusão, mesmo com o hash certo.
        var comMarcador = await gerenciador.LerResolucaoAsync(w, merge);
        Assert.Equal(head, comMarcador.Head);
        Assert.Contains("marcador de conflito em codigo.txt", Recusa(await gerenciador.ConcluirAsync(w,
            Conclusao(merge, comMarcador))));

        // O implementador resolve; o hash da resolução é o que a revisão e a validação recebem.
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "da PR e da principal\n");
        var resolvida = await gerenciador.LerResolucaoAsync(w, merge);
        Assert.NotEqual(comMarcador.Hash, resolvida.Hash);
        // O artefato mudou depois da revisão: nada é gravado sem revisar de novo.
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "mudado depois da revisão\n");
        Assert.Contains("mudou depois da revisão", Recusa(await gerenciador.ConcluirAsync(w, Conclusao(merge, resolvida))));
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "da PR e da principal\n");

        var commit = Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(await gerenciador.ConcluirAsync(w,
            Conclusao(merge, resolvida))).Commit;

        Assert.Equal($"{commit} {head} {principal}", Git(w, "log", "-1", "--format=%H %P"));
        Assert.Equal("da PR e da principal", Git(w, "show", "HEAD:codigo.txt"));
        Assert.Equal("sem conflito", Git(w, "show", "HEAD:outro.txt"));
        Assert.Equal("", Estado(w));
        // O commit gravado é exatamente o artefato revisado: o mesmo hash, contra o head publicado, e os dois pais.
        var gravado = await gerenciador.LerMergeAsync(w, head);
        Assert.Equal((commit, resolvida.Hash, true), (gravado.Commit, gravado.Hash, gravado.Limpa));
        Assert.Equal([head, principal], gravado.Pais);
        // Concluída, a mesma conclusão não vale de novo.
        Assert.Contains("head publicado", Recusa(await gerenciador.ConcluirAsync(w, Conclusao(merge, resolvida))));
    }

    // Depois de integrar P1 com conflito e resolver, a principal anda para P2: a mesma resolução (o mesmo hash contra o head) não
    // pode ser gravada com P2 como pai, porque não incorpora as mudanças dele. A conclusão só vale para o merge recalculado.
    [Fact]
    public async Task ConclusaoSoValeParaOHeadEAPrincipalDaIntegracao()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var p1 = CommitNaPrincipal(repo, "codigo.txt", "da principal\n");
        var conflito = Assert.IsType<DesfechoDaIntegracaoDto.EmConflito>(await gerenciador.IntegrarAsync(w, Pedido(head, p1)));
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "resolvido\n");
        var merge = new ReferenciaDoMergeDto(head, p1, conflito.ArvoreDoMerge);
        var resolvida = await gerenciador.LerResolucaoAsync(w, merge);
        var p2 = CommitNaPrincipal(repo, "codigo.txt", "da principal, de novo\n", "so-em-p2.txt", "p2\n");

        // Outra principal com a mesma árvore declarada: o merge recalculado é outro.
        Assert.Contains("não é o da integração", Recusa(await gerenciador.ConcluirAsync(w,
            Conclusao(merge with { Principal = p2 }, resolvida))));
        // A árvore declarada não é a do merge (inventada, ou de outra integração).
        Assert.Contains("não é o da integração", Recusa(await gerenciador.ConcluirAsync(w,
            Conclusao(merge with { ArvoreDoMerge = new string('4', 40) }, resolvida))));
        await Assert.ThrowsAsync<WorktreeInvalidaException>(() => gerenciador.LerResolucaoAsync(w, merge with { Principal = p2 }));
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(w.Caminho, "so-em-p2.txt")));

        // Com a integração verdadeira, grava, e o segundo pai é P1.
        var commit = Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(await gerenciador.ConcluirAsync(w,
            Conclusao(merge, resolvida))).Commit;
        Assert.Equal($"{head} {p1}", Git(w, "log", "-1", "--format=%P", commit));
    }

    // Os conflitos conferidos são os do merge recalculado: um arquivo em conflito com marcador recusa, mesmo que quem pede a
    // conclusão não o tenha listado (não há lista informada).
    [Fact]
    public async Task MarcadorEmQualquerArquivoQueConflitouRecusa()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "a.txt", "da PR\n", "b.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "a.txt", "da principal\n", "b.txt", "da principal\n");
        var conflito = Assert.IsType<DesfechoDaIntegracaoDto.EmConflito>(await gerenciador.IntegrarAsync(w, Pedido(head, principal)));
        Assert.Equal(["a.txt", "b.txt"], conflito.Arquivos);
        var merge = new ReferenciaDoMergeDto(head, principal, conflito.ArvoreDoMerge);

        File.WriteAllText(Path.Combine(w.Caminho, "a.txt"), "resolvido\n");
        var parcial = await gerenciador.LerResolucaoAsync(w, merge);
        Assert.Contains("marcador de conflito em b.txt", Recusa(await gerenciador.ConcluirAsync(w, Conclusao(merge, parcial))));
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));
    }

    // A rodada resolve conflito em código; migration nova ou mudada na resolução não é gravada.
    [Fact]
    public async Task ResolucaoQueCriaOuMudaMigrationRecusa()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "codigo.txt", "da principal\n");
        var conflito = Assert.IsType<DesfechoDaIntegracaoDto.EmConflito>(await gerenciador.IntegrarAsync(w, Pedido(head, principal)));
        var merge = new ReferenciaDoMergeDto(head, principal, conflito.ArvoreDoMerge);
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "resolvido\n");
        Directory.CreateDirectory(Path.Combine(w.Caminho, "src", "Migrations"));
        File.WriteAllText(Path.Combine(w.Caminho, "src", "Migrations", "20261219_Gerada.cs"), "// gerada\n");
        var comMigration = await gerenciador.LerResolucaoAsync(w, merge);

        Assert.Contains("migration src/Migrations/20261219_Gerada.cs", Recusa(await gerenciador.ConcluirAsync(w,
            Conclusao(merge, comMigration))));
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));
    }

    // A principal acrescenta um arquivo rastreado que o .gitignore da PR ignora, e há conflito em outro arquivo: ele está no índice
    // do merge, então entra no hash da resolução e no commit.
    [Fact]
    public async Task ArquivoRastreadoDaPrincipalQueAPrIgnoraEntraNoHashENoCommit()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, ".gitignore", "*.gerado\n", "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "codigo.txt", "da principal\n", "dados.gerado", "rastreado na principal\n");
        var conflito = Assert.IsType<DesfechoDaIntegracaoDto.EmConflito>(await gerenciador.IntegrarAsync(w, Pedido(head, principal)));
        Assert.Equal("rastreado na principal\n", File.ReadAllText(Path.Combine(w.Caminho, "dados.gerado")));
        var merge = new ReferenciaDoMergeDto(head, principal, conflito.ArvoreDoMerge);
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "resolvido\n");
        var resolvida = await gerenciador.LerResolucaoAsync(w, merge);

        // O mesmo conteúdo sem o arquivo da principal daria outro hash: ele conta.
        File.Delete(Path.Combine(w.Caminho, "dados.gerado"));
        Assert.NotEqual(resolvida.Hash, (await gerenciador.LerResolucaoAsync(w, merge)).Hash);
        File.WriteAllText(Path.Combine(w.Caminho, "dados.gerado"), "rastreado na principal\n");

        var commit = Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(await gerenciador.ConcluirAsync(w,
            Conclusao(merge, resolvida))).Commit;
        Assert.Equal("rastreado na principal", Git(w, "show", $"{commit}:dados.gerado"));
        Assert.Equal(resolvida.Hash, (await gerenciador.LerMergeAsync(w, head)).Hash);
    }

    [Fact]
    public async Task AvaliacaoSoLeEDizASituacao()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        Assert.Equal(Dante.Application.Esteira.SituacaoFrenteAPrincipal.EmDia,
            (await gerenciador.AvaliarAsync(w, head, w.ShaBase)).Situacao);
        var principal = CommitNaPrincipal(repo, "README.md", "# outro\n");
        var estado = Estado(w);
        Assert.Equal(Dante.Application.Esteira.SituacaoFrenteAPrincipal.Atrasada,
            (await gerenciador.AvaliarAsync(w, head, principal)).Situacao);
        Assert.Equal(Dante.Application.Esteira.SituacaoFrenteAPrincipal.Desconhecida,
            (await gerenciador.AvaliarAsync(w, head, new string('a', 40))).Situacao);
        Assert.Equal((head, estado), (Git(w, "rev-parse", "HEAD"), Estado(w)));
    }

    [Fact]
    public async Task ConflitoEmMigrationParaEExplicaSemTocarEmNada()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var migration = Path.Combine("src", "Infra", "Migrations", "20261219_Nova.cs");
        var head = await EntregarAsync(gerenciador, w, migration, "// migration da PR\n");
        var principal = CommitNaPrincipal(repo, migration, "// migration da principal\n");
        var estado = Estado(w);

        var desfecho = Assert.IsType<DesfechoDaIntegracaoDto.ConflitoEmMigration>(
            await gerenciador.IntegrarAsync(w, Pedido(head, principal)));

        Assert.Equal(["src/Infra/Migrations/20261219_Nova.cs"], desfecho.Migrations);
        Assert.Equal((head, estado), (Git(w, "rev-parse", "HEAD"), Estado(w)));
        Assert.Equal("// migration da PR\n", File.ReadAllText(Path.Combine(w.Caminho, migration)));
        // Nenhum arquivo novo de migration apareceu.
        Assert.Single(Directory.GetFiles(Path.Combine(w.Caminho, "src", "Infra", "Migrations")));
    }

    [Fact]
    public async Task DriverDeMergeOuFiltroConfiguradoRecusaSemRodarComando()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "codigo.txt", "da principal\n", ".gitattributes", "*.txt merge=perigo\n");
        var marca = Path.Combine(temp.Raiz, "executado");
        RepositorioGitDeTeste.Git(repo.Caminho, "config", "merge.perigo.driver", $"touch {marca}");

        Assert.Contains("driver de merge", Recusa(await gerenciador.IntegrarAsync(w, Pedido(head, principal))));
        Assert.False(File.Exists(marca));
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));

        // Sem a configuração, o atributo da principal não declara comando nenhum: o merge é o do Git, e nada externo roda.
        RepositorioGitDeTeste.Git(repo.Caminho, "config", "--unset", "merge.perigo.driver");
        Assert.IsType<DesfechoDaIntegracaoDto.EmConflito>(await gerenciador.IntegrarAsync(w, Pedido(head, principal)));
        Assert.False(File.Exists(marca));
    }

    // merge.default escolhe um driver mesmo sem atributo nenhum. A avaliação (antes da integração) e a releitura da resolução
    // (depois dela) também passam pela recusa antes do merge-tree: nenhum comando configurado roda.
    [Fact]
    public async Task AvaliacaoEReleituraNaoExecutamDriverConfigurado()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "codigo.txt", "da principal\n");
        var marca = Path.Combine(temp.Raiz, "executado");
        void Configurar()
        {
            RepositorioGitDeTeste.Git(repo.Caminho, "config", "merge.default", "perigo");
            RepositorioGitDeTeste.Git(repo.Caminho, "config", "merge.perigo.driver", $"touch {marca}");
        }
        void Remover()
        {
            RepositorioGitDeTeste.Git(repo.Caminho, "config", "--unset-all", "merge.default");
            RepositorioGitDeTeste.Git(repo.Caminho, "config", "--remove-section", "merge.perigo");
        }

        Configurar();
        var avaliada = await gerenciador.AvaliarAsync(w, head, principal);
        Assert.Equal((Dante.Application.Esteira.SituacaoFrenteAPrincipal.Desconhecida, true), (avaliada.Situacao, avaliada.ComandoExterno));
        Assert.Contains("driver de merge", avaliada.Motivo);
        Assert.False(File.Exists(marca));

        Remover();
        var conflito = Assert.IsType<DesfechoDaIntegracaoDto.EmConflito>(await gerenciador.IntegrarAsync(w, Pedido(head, principal)));
        var merge = new ReferenciaDoMergeDto(head, principal, conflito.ArvoreDoMerge);
        File.WriteAllText(Path.Combine(w.Caminho, "codigo.txt"), "resolvido\n");
        var resolvida = await gerenciador.LerResolucaoAsync(w, merge);

        Configurar();
        var recusa = await Assert.ThrowsAsync<WorktreeInvalidaException>(() => gerenciador.LerResolucaoAsync(w, merge));
        Assert.Contains("driver de merge", recusa.Message);
        Assert.Contains("driver de merge", Recusa(await gerenciador.ConcluirAsync(w, Conclusao(merge, resolvida))));
        Assert.False(File.Exists(marca));
        Assert.Equal(head, Git(w, "rev-parse", "HEAD"));

        // Só merge.default, sem driver declarado: não há comando a recusar, o processo fixa o driver de texto, e a leitura é a mesma.
        Remover();
        RepositorioGitDeTeste.Git(repo.Caminho, "config", "merge.default", "perigo");
        RepositorioGitDeTeste.Git(repo.Caminho, "config", "merge.perigo.name", "sem driver");
        Assert.Equal(resolvida.Hash, (await gerenciador.LerResolucaoAsync(w, merge)).Hash);
        Assert.False(File.Exists(marca));
    }

    // Outra PR já levou a mesma alteração à principal: o merge entra sem conflito e não deixa diferença em relação a ela, o que a
    // leitura do merge diz, para a esteira não pedir uma atualização vazia.
    [Fact]
    public async Task MergeSemDiferencaDaPrincipalEhDito()
    {
        var (repo, w, gerenciador) = await PrepararAsync();
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "codigo.txt", "da PR\n");
        Assert.Equal(Dante.Application.Esteira.SituacaoFrenteAPrincipal.Atrasada, (await gerenciador.AvaliarAsync(w, head, principal)).Situacao);
        var commit = Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(await gerenciador.IntegrarAsync(w, Pedido(head, principal))).Commit;
        var gravado = await gerenciador.LerMergeAsync(w, head);
        Assert.Equal((commit, true), (gravado.Commit, gravado.SemDiferenca));
        Assert.Equal(Git(w, "rev-parse", $"{commit}^{{tree}}"), gravado.Arvore);

        // Com diferença, não.
        var (repo2, w2, gerenciador2) = await PrepararAsync2();
        var head2 = await EntregarAsync(gerenciador2, w2, "codigo.txt", "da PR\n");
        var principal2 = CommitNaPrincipal(repo2, "README.md", "# outro, mudado\n");
        Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(await gerenciador2.IntegrarAsync(w2, Pedido(head2, principal2)));
        Assert.False((await gerenciador2.LerMergeAsync(w2, head2)).SemDiferenca);
    }

    [Fact]
    public async Task DuasPrsAtualizadasAoMesmoTempoNaoDisputamAWorktree()
    {
        var repo = temp.Criar("dante");
        var gerenciador = Gerenciador(repo);
        var primeira = await gerenciador.PlanejarAsync(repo, 7, "dev");
        await gerenciador.CriarOuAdotarAsync(primeira);
        var segunda = await gerenciador.PlanejarAsync(repo, 8, "dev");
        await gerenciador.CriarOuAdotarAsync(segunda);
        var headDaPrimeira = await EntregarAsync(gerenciador, primeira, "a.txt", "primeira\n");
        var headDaSegunda = await EntregarAsync(gerenciador, segunda, "b.txt", "segunda\n");
        var principal = CommitNaPrincipal(repo, "README.md", "# mudado\n");

        var desfechos = await Task.WhenAll(
            Task.Run(() => gerenciador.IntegrarAsync(primeira, Pedido(headDaPrimeira, principal))),
            Task.Run(() => gerenciador.IntegrarAsync(segunda, Pedido(headDaSegunda, principal))));

        var mergeDaPrimeira = Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(desfechos[0]).Commit;
        var mergeDaSegunda = Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(desfechos[1]).Commit;
        Assert.Equal($"{headDaPrimeira} {principal}", Git(primeira, "log", "-1", "--format=%P"));
        Assert.Equal($"{headDaSegunda} {principal}", Git(segunda, "log", "-1", "--format=%P"));
        Assert.Equal((mergeDaPrimeira, mergeDaSegunda), (Git(primeira, "rev-parse", "HEAD"), Git(segunda, "rev-parse", "HEAD")));
        Assert.False(File.Exists(Path.Combine(primeira.Caminho, "b.txt")));
        Assert.False(File.Exists(Path.Combine(segunda.Caminho, "a.txt")));
        Assert.Equal(("", ""), (Estado(primeira), Estado(segunda)));
    }

    [Fact]
    public async Task SegundaAtualizacaoDaMesmaWorktreeEmCursoRecusa()
    {
        var repo = temp.Criar("dante");
        using var entrou = new ManualResetEventSlim();
        using var liberar = new ManualResetEventSlim();
        var vezes = 0;
        var gerenciador = Gerenciador(repo, (etapa, _) =>
        {
            if (etapa != "integrar" || Interlocked.Increment(ref vezes) != 1) return;
            entrou.Set();
            liberar.Wait(TimeSpan.FromSeconds(30));
        });
        var w = await gerenciador.PlanejarAsync(repo, 7, "dev");
        await gerenciador.CriarOuAdotarAsync(w);
        var head = await EntregarAsync(gerenciador, w, "codigo.txt", "da PR\n");
        var principal = CommitNaPrincipal(repo, "README.md", "# mudado\n");

        var primeira = Task.Run(() => gerenciador.IntegrarAsync(w, Pedido(head, principal)));
        Assert.True(entrou.Wait(TimeSpan.FromSeconds(30)));
        Assert.Contains("em curso", Recusa(await gerenciador.IntegrarAsync(w, Pedido(head, principal))));
        Assert.Contains("em curso", Recusa(await gerenciador.ConcluirAsync(w,
            new ConclusaoDaIntegracaoDto(new ReferenciaDoMergeDto(head, principal, new string('3', 40)), new string('a', 64),
                new string('3', 40), Autor, "merge da principal"))));
        liberar.Set();

        var merge = Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(await primeira).Commit;
        Assert.Equal($"{head} {principal}", Git(w, "log", "-1", "--format=%P"));
        Assert.Equal(merge, Git(w, "rev-parse", "HEAD"));
    }

    [Theory]
    [InlineData(true, "merge-tree", "--write-tree", "--name-only", "--no-messages", "-z",
        "1111111111111111111111111111111111111111", "2222222222222222222222222222222222222222")]
    [InlineData(true, "read-tree", "-m", "-u", "1111111111111111111111111111111111111111",
        "2222222222222222222222222222222222222222")]
    [InlineData(true, "commit-tree", "--no-gpg-sign", "-p", "1111111111111111111111111111111111111111", "-p",
        "2222222222222222222222222222222222222222", "-m", "m", "3333333333333333333333333333333333333333")]
    [InlineData(true, "update-ref", "-m", GerenciadorDeWorktreesGit.MensagemDaIntegracao, "refs/heads/dante/dev/e7",
        "1111111111111111111111111111111111111111", "2222222222222222222222222222222222222222")]
    [InlineData(true, "update-index", "-q", "--refresh")]
    // Nunca merge porcelana, rebase, reset, checkout, nomes no lugar de SHAs, ou a ref de outra branch.
    [InlineData(false, "merge", "--no-ff", "main")]
    [InlineData(false, "rebase", "main")]
    [InlineData(false, "reset", "--hard", "1111111111111111111111111111111111111111")]
    [InlineData(false, "checkout", "main")]
    [InlineData(false, "read-tree", "-m", "-u", "HEAD", "main")]
    [InlineData(false, "merge-tree", "--write-tree", "--name-only", "--no-messages", "-z", "HEAD", "main")]
    [InlineData(false, "commit-tree", "--no-gpg-sign", "-p", "1111111111111111111111111111111111111111", "-p",
        "1111111111111111111111111111111111111111", "-m", "m", "3333333333333333333333333333333333333333")]
    [InlineData(false, "update-ref", "-m", GerenciadorDeWorktreesGit.MensagemDaIntegracao, "refs/heads/main",
        "1111111111111111111111111111111111111111", "2222222222222222222222222222222222222222")]
    public void ConjuntoFechadoDaIntegracao(bool permitido, params string[] argumentos)
    {
        Assert.Equal(permitido, GerenciadorDeWorktreesGit.Permitido(argumentos));
        Assert.Equal(permitido, GerenciadorDeWorktreesGit.DaIntegracao(argumentos));
        // O merge e a atualização da worktree nunca entram no conjunto da entrega, que não lê arquivo da worktree.
        if (argumentos[0] is "merge-tree" or "read-tree" or "update-index" && argumentos.Length > 2)
            Assert.False(GerenciadorDeWorktreesGit.SemLeituraDaWorktree(argumentos));
    }

    [Theory]
    [InlineData("<<<<<<< ours\na\n=======\nb\n>>>>>>> theirs\n", true)]
    [InlineData("linha\n>>>>>>> sobra\n", true)]
    [InlineData("Título\n=======\ntexto com <<<<<<< no meio\n", false)]
    public void MarcadorDeConflitoSoNoComecoDaLinha(string conteudo, bool tem) =>
        Assert.Equal(tem, GerenciadorDeWorktreesGit.TemMarcador(System.Text.Encoding.UTF8.GetBytes(conteudo)));

    // ---- apoio ----

    private async Task<(RepositorioCadastrado Repo, WorktreePlanejada Worktree, GerenciadorDeWorktreesGit Gerenciador)>
        PrepararAsync()
    {
        var repo = temp.Criar("dante");
        var gerenciador = Gerenciador(repo);
        var w = await gerenciador.PlanejarAsync(repo, 7, "dev");
        await gerenciador.CriarOuAdotarAsync(w);
        return (repo, w, gerenciador);
    }

    private async Task<(RepositorioCadastrado Repo, WorktreePlanejada Worktree, GerenciadorDeWorktreesGit Gerenciador)>
        PrepararAsync2()
    {
        var repo = temp.Criar("outro");
        var gerenciador = Gerenciador(repo);
        var w = await gerenciador.PlanejarAsync(repo, 8, "dev");
        await gerenciador.CriarOuAdotarAsync(w);
        return (repo, w, gerenciador);
    }

    private GerenciadorDeWorktreesGit Gerenciador(RepositorioCadastrado repo, Action<string, string>? intervencao = null) =>
        new(new OpcoesDeWorktrees { Raiz = temp.RaizDasWorktrees }, new CatalogoFixo(repo))
        {
            IntervencaoNaLeitura = intervencao
        };

    // O head publicado da PR: a entrega do artefato, pelo mesmo Git fechado.
    private static async Task<string> EntregarAsync(GerenciadorDeWorktreesGit gerenciador, WorktreePlanejada w,
        params string[] arquivos)
    {
        for (var i = 0; i < arquivos.Length; i += 2)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(w.Caminho, arquivos[i]))!);
            File.WriteAllText(Path.Combine(w.Caminho, arquivos[i]), arquivos[i + 1]);
        }
        var hash = (await gerenciador.ResumirAlteracoesAsync(w, 0)).Hash;
        return Assert.IsType<DesfechoDoCommitDto.Commitado>(await gerenciador.CommitarAsync(w,
            new CommitDoArtefatoDto(w.ShaBase, hash, Autor, "entrega"))).Sha;
    }

    // Um merge de uma pessoa na principal: arquivos (caminho, conteúdo) aos pares.
    private static string CommitNaPrincipal(RepositorioCadastrado repo, params string[] arquivos)
    {
        for (var i = 0; i < arquivos.Length; i += 2)
        {
            var caminho = Path.Combine(repo.Caminho, arquivos[i]);
            Directory.CreateDirectory(Path.GetDirectoryName(caminho)!);
            File.WriteAllText(caminho, arquivos[i + 1]);
        }
        RepositorioGitDeTeste.Git(repo.Caminho, "add", "-A");
        RepositorioGitDeTeste.Git(repo.Caminho, "-c", "user.name=pessoa", "-c", "user.email=pessoa@example.com", "commit", "-q",
            "-m", "merge de outra PR");
        return RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", "HEAD");
    }

    private static PedidoDeIntegracaoDto Pedido(string head, string principal) => new(head, principal, Autor, "merge da principal");

    // A conclusão pede exatamente o hash e a árvore lidos (os que a revisão e a validação aprovaram).
    private static ConclusaoDaIntegracaoDto Conclusao(ReferenciaDoMergeDto merge, ResolucaoLidaDto lida) =>
        new(merge, lida.Hash, lida.Arvore, Autor, "merge da principal");

    private static string Recusa(DesfechoDaIntegracaoDto desfecho) =>
        Assert.IsType<DesfechoDaIntegracaoDto.Recusada>(desfecho).Motivo;

    private static string Git(WorktreePlanejada w, params string[] argumentos) => RepositorioGitDeTeste.Git(w.Caminho, argumentos);

    private static string Estado(WorktreePlanejada w) =>
        RepositorioGitDeTeste.Git(w.Caminho, "status", "--porcelain", "--untracked-files=all");
}
