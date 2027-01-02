using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Dante.Infrastructure.Validacao;

namespace Dante.Tests;

// #369 (AD-98): configuração da validação e, opt-in (DANTE_TEST_OS_SANDBOX=1), a execução real em bubblewrap e systemd com Git e
// worktree de verdade. O "agente" destes testes escreve código hostil; nenhuma etapa depende de .NET nem de rede.
public sealed class ValidacaoNoSandboxTests : IDisposable
{
    private readonly RepositorioGitDeTeste temp = new();
    private readonly string pasta = Directory.CreateTempSubdirectory("dante-val-").FullName;

    public void Dispose()
    {
        temp.Dispose();
        Directory.Delete(pasta, true);
    }

    [Fact]
    public void ConfiguracaoFechadaRecusaCampoComandoEMontagemForaDaForma()
    {
        Assert.Equal(64, Ler(Valida()).Hash.Length);
        Assert.NotEqual(Ler(Valida()).Hash, Ler(Valida(j => j["prazoMinutos"] = 31)).Hash);
        foreach (var mudanca in new Action<JsonObject>[]
                 {
                     j => j["extra"] = 1, j => j["versao"] = 2, j => j["prazoMinutos"] = 0, j => j["prazoMinutos"] = 121,
                     j => j["etapas"] = new JsonArray(), j => j["etapas"]![0]!["comando"] = new JsonArray("dotnet"),
                     j => j["etapas"]![0]!["nome"] = "com espaço", j => j["etapas"]![0]!["comando"] = "ls",
                     j => j["montagens"] = new JsonArray(new JsonObject { ["origem"] = "/home/dono", ["destino"] = "/base/x" }),
                     j => j["montagens"] = new JsonArray(new JsonObject { ["origem"] = "/home", ["destino"] = "/base/x" }),
                     j => j["montagens"] = new JsonArray(new JsonObject { ["origem"] = "/srv/nuget", ["destino"] = "/usr/x" }),
                     j => j["montagens"] = new JsonArray(new JsonObject { ["origem"] = "/srv/nuget", ["destino"] = "/base/../etc" }),
                     j => j["ambiente"] = new JsonObject { ["LD_PRELOAD"] = "/x" }, j => j["ambiente"] = new JsonObject { ["PATH"] = "/x" },
                     j => j["ambiente"] = new JsonObject { ["GITHUB_TOKEN"] = "x" }
                 })
            Assert.Throws<InvalidDataException>(() => Ler(Valida(mudanca)));
        Assert.Throws<InvalidDataException>(() => ConfiguracaoDaValidacao.Ler("[]"u8.ToArray(), "/home/dono"));
    }

    [Fact]
    public async Task SemArquivoNaoConfiguradaEInvalidaFicaIndisponivel()
    {
        var (validacao, worktree) = await PrepararAsync(null);
        Assert.False(validacao.Configurada("@dante"));
        Assert.Equal(SituacaoDaValidacao.NaoConfigurada, (await validacao.ValidarAsync(worktree, new('a', 64))).Situacao);
        File.WriteAllText(Path.Combine(pasta, "dante.validacao.json"), "{}");
        Assert.True(validacao.Configurada("@dante"));
        Assert.Equal(SituacaoDaValidacao.Indisponivel, (await validacao.ValidarAsync(worktree, new('a', 64))).Situacao);
    }

    [Fact]
    public void SaidaComCredencialEhOmitidaESemControle()
    {
        Assert.Equal("linha [31mvermelha", ValidacaoNoSandbox.Diagnostico("linha \u001b[31mvermelha\u0007\n"));
        Assert.DoesNotContain("ghp_", ValidacaoNoSandbox.Diagnostico("token ghp_abcdefghijklmnopqrstuvwxyz0123456789"));
        Assert.Null(ValidacaoNoSandbox.Diagnostico("  \n"));
    }

    [SandboxDeSoFact]
    public async Task FonteEhABaseMaisOArtefatoSemOsIgnoradosEOHostFicaIntacto()
    {
        var (validacao, worktree) = await PrepararAsync("""
            set -eu
            test "$(cat codigo.txt)" = alterado
            test "$(cat pasta/novo.txt)" = novo
            test ! -e apagado.txt
            test ! -e obj/veneno.dll
            test "$(git rev-parse HEAD)" = "$(git rev-parse "$BASE")"
            git log -1 --format=%s >/dev/null
            test ! -e /worktree
            test ! -e /home/agente
            if touch /repo.git/x 2>/dev/null; then echo HOST; exit 9; fi
            if (exec 3<>/dev/tcp/1.1.1.1/443) 2>/dev/null; then echo REDE; exit 8; fi
            if env | grep -iE 'token|senha|dante_|sock'; then exit 7; fi
            echo alterado-pelo-build > codigo.txt
            """);
        File.WriteAllText(Path.Combine(worktree.Caminho, "codigo.txt"), "alterado\n");
        Directory.CreateDirectory(Path.Combine(worktree.Caminho, "pasta"));
        File.WriteAllText(Path.Combine(worktree.Caminho, "pasta", "novo.txt"), "novo\n");
        File.Delete(Path.Combine(worktree.Caminho, "apagado.txt"));
        Directory.CreateDirectory(Path.Combine(worktree.Caminho, "obj"));
        File.WriteAllText(Path.Combine(worktree.Caminho, "obj", "veneno.dll"), "pré-compilado pelo agente");

        var hash = await HashAsync(worktree);
        var resultado = await validacao.ValidarAsync(worktree, hash);
        Assert.True(resultado.Situacao == SituacaoDaValidacao.Aprovada, $"{resultado.Situacao} {resultado.Etapa} {resultado.Motivo} {resultado.Saida}");
        Assert.Equal((hash, 64), (resultado.HashDoArtefato, resultado.HashDaConfiguracao!.Length));
        Assert.Equal("alterado\n", File.ReadAllText(Path.Combine(worktree.Caminho, "codigo.txt")));
        Assert.Equal(hash, await HashAsync(worktree));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(pasta, "e")));
    }

    [SandboxDeSoFact]
    public async Task EtapaQueFalhaReprovaComASaidaEAsSeguintesNaoRodam()
    {
        var (validacao, worktree) = await PrepararAsync("echo 'erro CS1002'; echo detalhe >&2; exit 3");
        File.WriteAllText(Path.Combine(worktree.Caminho, "codigo.txt"), "x\n");
        var resultado = await validacao.ValidarAsync(worktree, await HashAsync(worktree));
        Assert.Equal((SituacaoDaValidacao.Reprovada, "testar"), (resultado.Situacao, resultado.Etapa));
        Assert.Contains("código 3", resultado.Motivo);
        Assert.Contains("erro CS1002", resultado.Saida);
        Assert.Contains("detalhe", resultado.Saida);
        // Hash diferente do pedido: nada roda, e nada é dito sobre o artefato.
        Assert.Equal(SituacaoDaValidacao.Indisponivel, (await validacao.ValidarAsync(worktree, new('0', 64))).Situacao);
    }

    // #469 (AD-148): disco no fim antes ou durante a etapa não diz nada sobre o artefato.
    [SandboxDeSoFact]
    public async Task DiscoNoFimNaoReprovaOArtefato()
    {
        var (validacao, worktree) = await PrepararAsync("echo 'erro CS0016'; exit 1", new EspacoFixo(falta: null, esgotado: "sem espaço"));
        File.WriteAllText(Path.Combine(worktree.Caminho, "codigo.txt"), "x\n");
        var durante = await validacao.ValidarAsync(worktree, await HashAsync(worktree));
        Assert.Equal((SituacaoDaValidacao.Indisponivel, "testar", "sem espaço."), (durante.Situacao, durante.Etapa, durante.Motivo));
    }

    // O build gasta disco: ficar abaixo do mínimo para começar, sem esgotar, não absolve uma falha real.
    [SandboxDeSoTheory]
    [InlineData(null, SituacaoDaValidacao.Reprovada)]
    [InlineData("sem espaço", SituacaoDaValidacao.Indisponivel)]
    public async Task SoOMinimoParaComecarNaoAbsolveFalhaReal(string? falta, SituacaoDaValidacao esperada)
    {
        var (validacao, worktree) = await PrepararAsync("echo 'erro CS1002'; exit 1", new EspacoFixo(falta, esgotado: null));
        File.WriteAllText(Path.Combine(worktree.Caminho, "codigo.txt"), "x\n");
        var resultado = await validacao.ValidarAsync(worktree, await HashAsync(worktree));
        Assert.Equal((esperada, falta is null ? "testar" : null), (resultado.Situacao, resultado.Etapa));
    }

    private sealed class EspacoFixo(string? falta, string? esgotado) : IEspacoDoHost
    {
        public string? Falta() => falta;
        public string? Esgotado() => esgotado;
    }

    // Como o servidor de compilação do .NET: fica vivo segurando a saída depois que a etapa termina.
    [SandboxDeSoFact]
    public async Task ProcessoDeixadoPelaEtapaNaoAtrasaNemSobrevive()
    {
        var (validacao, worktree) = await PrepararAsync("sleep 300 & echo terminei; exit 4");
        File.WriteAllText(Path.Combine(worktree.Caminho, "codigo.txt"), "x\n");
        var resultado = await validacao.ValidarAsync(worktree, await HashAsync(worktree));
        Assert.Equal((SituacaoDaValidacao.Reprovada, "terminei"), (resultado.Situacao, resultado.Saida));
        Assert.True(resultado.Duracao < TimeSpan.FromSeconds(20), resultado.Duracao.ToString());
    }

    [SandboxDeSoFact]
    public async Task CancelamentoEncerraAEtapaELimpaOEstado()
    {
        var (validacao, worktree) = await PrepararAsync("sleep 600 & sleep 600");
        File.WriteAllText(Path.Combine(worktree.Caminho, "codigo.txt"), "x\n");
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await validacao.ValidarAsync(worktree, await HashAsync(worktree), prazo.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(pasta, "e")));
    }

    // #513 (AD-170): antes de cada etapa, nenhuma montagem da validação (a worktree do preparo, as bases, o Git) alcança a referência
    // do token de longa duração, nem por um link físico dela numa base. Alcançável, a validação fica indisponível com o motivo e
    // nenhuma etapa roda; o estado da validação sai.
    [LinuxTheory]
    [InlineData("worktree")]
    [InlineData("base")]
    [InlineData("link-fisico-na-base")]
    public async Task ReferenciaDoTokenAlcancavelPelasMontagensDeixaAValidacaoIndisponivel(string caso)
    {
        var (_, worktree) = await PrepararAsync(null);
        var baseDoProjeto = Directory.CreateDirectory(Path.Combine(pasta, "base-do-projeto")).FullName;
        var referencia = Path.Combine(caso == "worktree" ? worktree.Caminho : caso == "base" ? baseDoProjeto : pasta, "ref-513.json");
        File.WriteAllText(referencia, "{\"token\":\"" + CredencialPorDescritorTests.Segredo + "\"}");
        File.SetUnixFileMode(referencia, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        if (caso == "link-fisico-na-base") Assert.Equal(0, link(referencia, Path.Combine(baseDoProjeto, "pacote.json")));
        var marcador = Path.Combine(pasta, "etapa-rodou");
        File.WriteAllText(Path.Combine(pasta, "dante.validacao.json"), new JsonObject
        {
            ["versao"] = 1, ["prazoMinutos"] = 1, ["memoriaMiB"] = 512, ["tarefas"] = 64,
            ["montagens"] = new JsonArray(new JsonObject { ["origem"] = baseDoProjeto, ["destino"] = "/base/projeto" }),
            ["etapas"] = new JsonArray(new JsonObject { ["nome"] = "testar", ["comando"] = new JsonArray("/usr/bin/touch", marcador) })
        }.ToJsonString());
        var validacao = new ValidacaoNoSandbox(new ArquivosDaEsteira(pasta, new RepositoryRegistry(Path.Combine(pasta, "repositories.json"))),
            gerenciador, Path.Combine(pasta, "e"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            referenciasProtegidas: [referencia]);

        var resultado = await validacao.ValidarAsync(worktree, await HashAsync(worktree));
        Assert.Equal(SituacaoDaValidacao.Indisponivel, resultado.Situacao);
        Assert.Contains(caso == "link-fisico-na-base" ? "tem outro nome (link físico)" : "é alcançável pela montagem", resultado.Motivo);
        Assert.DoesNotContain(CredencialPorDescritorTests.Segredo, resultado.Motivo);
        Assert.False(File.Exists(marcador));
        Assert.False(Directory.Exists(Path.Combine(pasta, "e")) && Directory.EnumerateDirectories(Path.Combine(pasta, "e")).Any());
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int link(string existente, string novo);

    // Evidência viva: compila e testa um projeto real. DANTE_TEST_VALIDACAO_POLITICAS aponta o diretório que
    // deploy/esteira/preparar-base.sh preencheu para @dante, e DANTE_TEST_VALIDACAO_REPO, o repositório.
    [SandboxDeSoFact]
    public async Task ProjetoRealCompilaETestaSemRede()
    {
        if (Environment.GetEnvironmentVariable("DANTE_TEST_VALIDACAO_POLITICAS") is not { Length: > 0 } politicas ||
            Environment.GetEnvironmentVariable("DANTE_TEST_VALIDACAO_REPO") is not { Length: > 0 } origem) return;
        var clone = Path.Combine(pasta, "repo");
        RepositorioGitDeTeste.Git(pasta, "clone", "-q", origem, clone);
        var repo = new Dante.Application.Contextos.RepositorioCadastrado("@dante", clone);
        gerenciador = new GerenciadorDeWorktreesGit(new OpcoesDeWorktrees { Raiz = temp.RaizDasWorktrees }, new CatalogoFixo(repo));
        var worktree = await gerenciador.PlanejarAsync(repo, 1, "dev");
        await gerenciador.CriarOuAdotarAsync(worktree);
        var validacao = new ValidacaoNoSandbox(new ArquivosDaEsteira(politicas, new RepositoryRegistry(Path.Combine(pasta, "r.json"))),
            gerenciador, Path.Combine(pasta, "e"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        File.AppendAllText(Path.Combine(worktree.Caminho, "README.md"), "\nvalidado\n");
        var bom = await validacao.ValidarAsync(worktree, await HashAsync(worktree));
        Assert.True(bom.Situacao == SituacaoDaValidacao.Aprovada, $"{bom.Situacao} {bom.Etapa} {bom.Motivo} {bom.Duracao}\n{bom.Saida}");
        File.WriteAllText(Path.Combine(worktree.Caminho, "src", "Dante.Domain", "Quebrado.cs"), "public class { }");
        var ruim = await validacao.ValidarAsync(worktree, await HashAsync(worktree));
        Assert.Equal((SituacaoDaValidacao.Reprovada, "compilar"), (ruim.Situacao, ruim.Etapa));
        Assert.Contains("CS1001", ruim.Saida);
    }

    // #423 (AD-134): a fonte da validação de uma árvore exata, com o próprio script do preparo e Git real (fora do sandbox, com os
    // caminhos do sandbox trocados pelos do teste). A PR muda codigo.txt e ignora gerado/; a principal muda o README e rastreia
    // gerado/tabela.txt. A fonte tem os dois lados e o arquivo rastreado que o .gitignore casaria, com o head publicado como HEAD.
    [Fact]
    public async Task FonteDaArvoreTemOsDoisLadosEORastreadoQueOGitignoreCasaria()
    {
        var (worktree, head, arvore, _) = await MergeAsync();
        var fonte = Path.Combine(pasta, "fonte");
        var script = ValidacaoNoSandbox.PreparoDaArvore.Replace("/repo.git", Path.Combine(worktree.CaminhoDoRepositorio, ".git"))
            .Replace("/trabalho/fonte", fonte);
        var processo = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/bash")
        {
            ArgumentList = { "-c", script, "preparar", head, arvore }, WorkingDirectory = pasta, RedirectStandardError = true
        })!;
        await processo.WaitForExitAsync();
        Assert.True(processo.ExitCode == 0, await processo.StandardError.ReadToEndAsync());
        Assert.Equal("da PR\n", File.ReadAllText(Path.Combine(fonte, "codigo.txt")));
        Assert.Equal("# da principal\n", File.ReadAllText(Path.Combine(fonte, "README.md")));
        Assert.Equal("rastreado pela principal\n", File.ReadAllText(Path.Combine(fonte, "gerado", "tabela.txt")));
        Assert.Equal(head, RepositorioGitDeTeste.Git(fonte, "rev-parse", "HEAD"));
        Assert.Equal(arvore, RepositorioGitDeTeste.Git(fonte, "write-tree"));
        // Os arquivos são exatamente o index (a árvore), sem nada a mais nem a menos.
        Assert.Equal("", RepositorioGitDeTeste.Git(fonte, "diff", "--name-only"));
        Assert.Equal("", RepositorioGitDeTeste.Git(fonte, "ls-files", "--others"));
    }

    // A mesma fonte no sandbox real: build e testes veem a árvore exata, sem a worktree e sem limpeza de ignorados.
    [SandboxDeSoFact]
    public async Task ArvoreDoMergeEhValidadaInteiraNoSandbox()
    {
        var (worktree, head, arvore, hash) = await MergeAsync();
        File.WriteAllText(Path.Combine(pasta, "dante.validacao.json"), new JsonObject
        {
            ["versao"] = 1, ["prazoMinutos"] = 1, ["memoriaMiB"] = 512, ["tarefas"] = 64,
            ["ambiente"] = new JsonObject { ["HEAD_PUBLICADO"] = head },
            ["etapas"] = new JsonArray(new JsonObject
            {
                ["nome"] = "testar", ["comando"] = new JsonArray("/usr/bin/bash", "-c", """
                    set -eu
                    test "$(cat codigo.txt)" = "da PR"
                    test "$(cat README.md)" = "# da principal"
                    test "$(cat gerado/tabela.txt)" = "rastreado pela principal"
                    test "$(git rev-parse HEAD)" = "$HEAD_PUBLICADO"
                    test ! -e /worktree
                    """)
            })
        }.ToJsonString());
        var validacao = new ValidacaoNoSandbox(new ArquivosDaEsteira(pasta, new RepositoryRegistry(Path.Combine(pasta, "repositories.json"))),
            gerenciador, Path.Combine(pasta, "e"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var resultado = await validacao.ValidarArvoreAsync(worktree, head, arvore, hash);
        Assert.True(resultado.Situacao == SituacaoDaValidacao.Aprovada, $"{resultado.Situacao} {resultado.Etapa} {resultado.Motivo} {resultado.Saida}");
        Assert.Equal(hash, resultado.HashDoArtefato);
        Assert.Equal(SituacaoDaValidacao.Indisponivel, (await validacao.ValidarArvoreAsync(worktree, head, "x", hash)).Situacao);
    }

    // A PR entregue e a principal com outro merge: o merge gravado na worktree, com a árvore e o hash lidos juntos.
    private async Task<(WorktreePlanejada Worktree, string Head, string Arvore, string Hash)> MergeAsync()
    {
        var repo = temp.Criar("dante");
        gerenciador = new GerenciadorDeWorktreesGit(new OpcoesDeWorktrees { Raiz = temp.RaizDasWorktrees }, new CatalogoFixo(repo));
        var worktree = await gerenciador.PlanejarAsync(repo, 1, "dev");
        await gerenciador.CriarOuAdotarAsync(worktree);
        File.WriteAllText(Path.Combine(worktree.Caminho, "codigo.txt"), "da PR\n");
        File.WriteAllText(Path.Combine(worktree.Caminho, ".gitignore"), "gerado/\n");
        var autor = new AutorDoCommit("Dante Bot", "dante@example.com");
        var head = Assert.IsType<DesfechoDoCommitDto.Commitado>(await gerenciador.CommitarAsync(worktree,
            new CommitDoArtefatoDto(worktree.ShaBase, await HashAsync(worktree), autor, "entrega"))).Sha;
        File.WriteAllText(Path.Combine(repo.Caminho, "README.md"), "# da principal\n");
        Directory.CreateDirectory(Path.Combine(repo.Caminho, "gerado"));
        File.WriteAllText(Path.Combine(repo.Caminho, "gerado", "tabela.txt"), "rastreado pela principal\n");
        RepositorioGitDeTeste.Git(repo.Caminho, "add", "-A");
        RepositorioGitDeTeste.Git(repo.Caminho, "-c", "user.name=p", "-c", "user.email=p@p", "commit", "-q", "-m", "outra PR");
        var principal = RepositorioGitDeTeste.Git(repo.Caminho, "rev-parse", "HEAD");
        Assert.IsType<DesfechoDaIntegracaoDto.Integrada>(await gerenciador.IntegrarAsync(worktree,
            new PedidoDeIntegracaoDto(head, principal, autor, "merge da principal")));
        var merge = await gerenciador.LerMergeAsync(worktree, head);
        return (worktree, head, merge.Arvore, merge.Hash);
    }

    private static ConfiguracaoDaValidacao Ler(JsonObject json) =>
        ConfiguracaoDaValidacao.Ler(JsonSerializer.SerializeToUtf8Bytes(json), "/home/dono");

    private static JsonObject Valida(Action<JsonObject>? mudanca = null)
    {
        var json = new JsonObject
        {
            ["versao"] = 1, ["prazoMinutos"] = 5,
            ["montagens"] = new JsonArray(new JsonObject { ["origem"] = "/srv/nuget", ["destino"] = "/base/nuget" }),
            ["ambiente"] = new JsonObject { ["NUGET_PACKAGES"] = "/base/nuget" },
            ["etapas"] = new JsonArray(new JsonObject { ["nome"] = "compilar", ["comando"] = new JsonArray("/usr/bin/dotnet", "build") })
        };
        mudanca?.Invoke(json);
        return json;
    }

    private GerenciadorDeWorktreesGit gerenciador = null!;

    private async Task<string> HashAsync(WorktreePlanejada worktree) => (await gerenciador.ResumirAlteracoesAsync(worktree, 0)).Hash;

    private async Task<(ValidacaoNoSandbox, WorktreePlanejada)> PrepararAsync(string? script, IEspacoDoHost? espaco = null)
    {
        var repo = temp.Criar("dante");
        File.WriteAllText(Path.Combine(repo.Caminho, "apagado.txt"), "some\n");
        File.WriteAllText(Path.Combine(repo.Caminho, ".gitignore"), "obj/\n");
        RepositorioGitDeTeste.Git(repo.Caminho, "add", "apagado.txt", ".gitignore");
        RepositorioGitDeTeste.Git(repo.Caminho, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "mais");
        gerenciador = new GerenciadorDeWorktreesGit(new OpcoesDeWorktrees { Raiz = temp.RaizDasWorktrees }, new CatalogoFixo(repo));
        var worktree = await gerenciador.PlanejarAsync(repo, 1, "dev");
        await gerenciador.CriarOuAdotarAsync(worktree);
        if (script is not null)
            File.WriteAllText(Path.Combine(pasta, "dante.validacao.json"), new JsonObject
            {
                ["versao"] = 1, ["prazoMinutos"] = 1, ["memoriaMiB"] = 512, ["tarefas"] = 64,
                ["ambiente"] = new JsonObject { ["BASE"] = worktree.ShaBase },
                ["etapas"] = new JsonArray(
                    new JsonObject { ["nome"] = "testar", ["comando"] = new JsonArray("/usr/bin/bash", "-c", script) },
                    new JsonObject { ["nome"] = "depois", ["comando"] = new JsonArray("/usr/bin/true") })
            }.ToJsonString());
        return (new ValidacaoNoSandbox(new ArquivosDaEsteira(pasta, new RepositoryRegistry(Path.Combine(pasta, "repositories.json"))),
            gerenciador, Path.Combine(pasta, "e"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), espaco: espaco), worktree);
    }
}
