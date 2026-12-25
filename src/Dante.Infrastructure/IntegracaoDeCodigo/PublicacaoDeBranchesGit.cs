using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.Contextos;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Git fechado da publicação de branches (#350): inspeção local e push, pelo host, de um commit de uma branch dante/… do
// repositório cadastrado. Nenhum agente roda isto, e nenhum agente tem credencial ou agente SSH para fazê-lo.
//
// Isolamento da configuração. Todo comando, menos a leitura da branch local, roda num repositório bare temporário e
// privado (0700, criado sem template) cujos objetos vêm do repositório cadastrado por objects/info/alternates. Assim o
// push não lê a configuração do repositório de trabalho (url.*.insteadOf, http.*, remote.*, hooks), que um processo com
// escrita na worktree poderia ter alterado, nem a do sistema ou a global (GIT_CONFIG_NOSYSTEM, GIT_CONFIG_GLOBAL=/dev/null).
// O ambiente do processo é montado do zero: nada herdado do Worker (nenhum GIT_*, SSH_AUTH_SOCK, GH_TOKEN, proxy com
// credencial) chega ao Git. Só https é permitido como transporte (protocol.allow=never), sem redirect, sem credential
// helper e sem askpass: não há fallback para SSH, agente SSH ou credencial do usuário.
//
// A credencial. O token dedicado (contents:write, só este repositório) vai num cabeçalho de autorização para
// https://github.com/ pelas variáveis GIT_CONFIG_COUNT/KEY/VALUE do processo do push: nunca no argv, num arquivo de
// configuração, numa URL persistida ou em log. Ele é revogado logo depois (TokensDeInstalacaoDoGitHubApp.RevogarAsync).
// Risco residual: enquanto o push roda, um processo do mesmo usuário fora de namespace de PID próprio pode ler
// /proc/<pid>/environ; agentes no sandbox de SO (AD-78) não veem o processo.
//
// O push: `push --porcelain --no-verify <url> <commit>:refs/heads/<branch>`, sem --force, sem refspec com '+', sem
// --mirror, --all, --tags, --delete ou --prune; o commit é o SHA aprovado, nunca o nome da branch local. Numa branch que já
// existe (o avanço da branch da PR, #416), o push leva também o head esperado como valor antigo da ref (ver PreparoDoPush):
// a ref removida, recuada ou movida no intervalo recusa, e a atualização só pode ser o avanço direto a partir dele.
//
// A inspeção, sobre objetos (nenhum comando lê arquivo da worktree): a base é commit local e ancestral do commit, o
// histórico base..commit é linear e limitado, e nenhum commit dele toca caminho fora da contenção (submódulo e
// .gitmodules, link simbólico, componente .git, workflows e actions do GitHub). A publicação recusa com o primeiro
// motivo; nada é escrito no repositório cadastrado nem no checkout.
internal sealed partial class PublicacaoDeBranchesGit(RepositoryRegistry cadastro, TransporteDaPublicacao? transporte = null,
    TimeSpan? limite = null, TimeSpan? limiteDoPush = null, string executavel = "git") : IInspecaoDePublicacao
{
    internal const int MaximoDeCommits = 100;
    internal const int MaximoDeArquivos = 1000;
    private const string OrigemDoGitHub = "https://github.com/";

    private readonly TransporteDaPublicacao transporte = transporte ?? TransporteDaPublicacao.GitHub;
    private readonly TimeSpan limite = limite ?? TimeSpan.FromSeconds(30);
    private readonly TimeSpan limiteDoPush = limiteDoPush ?? TimeSpan.FromMinutes(2);

    public async Task<InspecaoDePublicacaoDto> InspecionarAsync(RepositorioDeCodigo repositorio, string branch,
        string baseDoCommit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repositorio);
        await using var area = await AbrirAsync(repositorio, cancellationToken);
        var commit = await BranchLocalAsync(area, branch, cancellationToken);
        return await InspecionarAsync(area, commit, baseDoCommit, null, cancellationToken);
    }

    // Avanço direto (#416, AD-131): o head esperado é o último commit que o D.A.N.T.E. publicou na branch da PR. Ele tem de
    // existir aqui, descender da base e ser ancestral do commit da branch local; senão o histórico foi reescrito ou divergiu,
    // e nada avança. O intervalo base..commit passa pela mesma inspeção da publicação (linear, limites, contenção).
    //
    // merges (#423, AD-134): os commits de merge que o ledger da execução prova (a integração da branch principal), com os pais
    // registrados. Só eles podem aparecer no histórico, e só na cadeia de primeiros pais; o resto continua linear.
    public async Task<InspecaoDeAtualizacaoDto> InspecionarAtualizacaoAsync(RepositorioDeCodigo repositorio, string branch,
        string baseDoCommit, string headEsperado, IReadOnlyDictionary<string, MergeAutorizadoDto>? merges = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repositorio);
        await using var area = await AbrirAsync(repositorio, cancellationToken);
        var commit = await BranchLocalAsync(area, branch, cancellationToken);
        InspecaoDeAtualizacaoDto Recusa(string motivo) => new(commit, baseDoCommit, headEsperado, 0, 0, motivo);
        if (!Sha1().IsMatch(headEsperado)) return Recusa("o head esperado não é um SHA-1 completo");
        if (commit == headEsperado) return Recusa("a branch local não tem commits além do head da PR");
        var publicacao = await InspecionarAsync(area, commit, baseDoCommit, merges, cancellationToken);
        if (publicacao.Violacao is { } violacao) return Recusa(violacao);
        if (await ConsultarAsync(area, cancellationToken, "cat-file", "-t", headEsperado) != "commit")
            return Recusa("o head da PR não existe no repositório local");
        var (sobreABase, _, _) = await GitAsync(area, cancellationToken, "merge-base", "--is-ancestor", baseDoCommit, headEsperado);
        if (sobreABase != 0) return Recusa("o head da PR não descende da base publicada");
        var (avanco, _, _) = await GitAsync(area, cancellationToken, "merge-base", "--is-ancestor", headEsperado, commit);
        if (avanco != 0)
            return Recusa("a branch local não avança a partir do head da PR (histórico reescrito ou divergente)");
        // Pelos primeiros pais: os commits que a principal trouxe num merge não são desta PR.
        if (!int.TryParse(await ConsultarAsync(area, cancellationToken, "rev-list", "--count", "--first-parent",
                $"{headEsperado}..{commit}"), NumberStyles.None, CultureInfo.InvariantCulture, out var novos) || novos < 1)
            throw new InvalidOperationException("Não foi possível contar os commits novos.");
        return new InspecaoDeAtualizacaoDto(commit, baseDoCommit, headEsperado, novos, publicacao.Arquivos, null);
    }

    // Push do commit aprovado para a branch remota. O resultado vem do --porcelain; quem chama confere o estado relido.
    // esperado (o avanço da branch da PR, #416): o SHA em que a ref remota precisa estar no momento da atualização. Ele só é
    // aceito se for ancestral do commit (avanço direto, conferido aqui antes de existir processo de rede); a branch nova
    // (esperado nulo) continua com o push de sempre.
    internal async Task<ResultadoDoPush> EmpurrarAsync(RepositorioDeCodigo repositorio, string branch, string commit,
        string token, CancellationToken cancellationToken, string? esperado = null)
    {
        ArgumentNullException.ThrowIfNull(repositorio);
        if (!Sha1().IsMatch(commit)) throw new InvalidOperationException("Commit inválido para publicação.");
        if (esperado is not null && (!Sha1().IsMatch(esperado) || esperado == commit))
            throw new InvalidOperationException("Head esperado inválido para o avanço.");
        if (string.IsNullOrEmpty(token) || token.Any(c => c <= ' ' || c > '~'))
            throw new InvalidOperationException("Credencial inválida para publicação.");
        await using var area = await AbrirAsync(repositorio, cancellationToken);
        if (esperado is not null &&
            (await GitAsync(area, cancellationToken, "merge-base", "--is-ancestor", esperado, commit)).Codigo != 0)
            throw new InvalidOperationException("O commit não avança a partir do head esperado.");
        var inicio = PreparoDoPush(area.Repositorio, repositorio, branch, commit, token, esperado);
        var (codigo, saida, erro) = await RodarAsync(inicio, limiteDoPush, cancellationToken);
        if (codigo is null) return new ResultadoDoPush(SituacaoDoPush.Inconclusivo, "O push não terminou no prazo.");
        var linha = saida.Split('\n').FirstOrDefault(l => l.Contains($":refs/heads/{branch}\t", StringComparison.Ordinal));
        return Classificar(linha, codigo.Value, erro);
    }

    // A linha do --porcelain é "<flag>\t<de>:<para>\t<resumo> (<motivo>)". O '!' não basta para dizer que nada mudou: o Git
    // também o usa quando perdeu a confirmação do remoto ("[remote failure] (remote failed to report status)"), e aí o push
    // pode ter sido aplicado. Só é Rejeitado o que tem recusa confirmada: "[rejected]" (o cliente nem enviou a ref) ou
    // "[remote rejected]" (o remoto respondeu recusando). Qualquer outro '!', ou um resumo desconhecido, é Inconclusivo, e o
    // desfecho fica com a releitura (com espera), sem novo push.
    internal static ResultadoDoPush Classificar(string? linha, int codigo, string erro)
    {
        var campos = linha?.Split('\t') ?? [];
        var resumo = campos.Length >= 3 ? campos[2].Trim() : "";
        return linha?.FirstOrDefault() switch
        {
            '*' or ' ' when codigo == 0 => new ResultadoDoPush(SituacaoDoPush.Enviado, null),
            '=' when codigo == 0 => new ResultadoDoPush(SituacaoDoPush.JaAtualizado, null),
            '!' when RecusaConfirmada(resumo) => new ResultadoDoPush(SituacaoDoPush.Rejeitado, Detalhe(resumo)),
            '!' => new ResultadoDoPush(SituacaoDoPush.Inconclusivo, Detalhe(resumo.Length > 0 ? resumo : erro)),
            _ => new ResultadoDoPush(SituacaoDoPush.Inconclusivo, Detalhe(erro))
        };
    }

    private static bool RecusaConfirmada(string resumo) =>
        resumo == "[rejected]" || resumo == "[remote rejected]" ||
        resumo.StartsWith("[rejected] (", StringComparison.Ordinal) ||
        resumo.StartsWith("[remote rejected] (", StringComparison.Ordinal);

    // O processo do push, sem rodar: argv fechado e o ambiente montado do zero (exposto para os testes conferirem que o
    // token só está no valor do cabeçalho).
    //
    // Com esperado, o valor antigo da ref vai na própria atualização (--force-with-lease=<ref>:<sha>): o cliente recusa se o
    // remoto anunciar outro valor (ou nenhum), e o remoto aplica a troca só se a ref ainda estiver nesse valor, na mesma
    // transação. É a única forma do Git de condicionar o push a um valor antigo explícito; aqui ela não força nada: o
    // refspec continua sem '+', não há --force, e EmpurrarAsync só chega aqui com o esperado ancestral do commit, então a
    // única atualização possível é o avanço direto a partir dele.
    internal ProcessStartInfo PreparoDoPush(string repositorioTemporario, RepositorioDeCodigo repositorio, string branch,
        string commit, string token, string? esperado = null)
    {
        var referencia = $"refs/heads/{CodigoDaBranch(branch)}";
        var refspec = $"{commit}:{referencia}";
        string[] condicao = esperado is null ? [] : [$"--force-with-lease={referencia}:{esperado}"];
        var inicio = Processo(repositorioTemporario,
            [.. TransporteFechado(transporte.Protocolo), "-c", "push.recurseSubmodules=no",
                "push", "--porcelain", "--no-verify", .. condicao, transporte.Url(repositorio.NomeCompleto), refspec]);
        Autenticar(inicio, token);
        return inicio;
    }

    private static string[] TransporteFechado(string protocolo) =>
        ["-c", "protocol.allow=never", "-c", $"protocol.{protocolo}.allow=always", "-c", "http.followRedirects=false",
            "-c", "credential.helper=", "-c", "core.askPass="];

    private static void Autenticar(ProcessStartInfo inicio, string token)
    {
        inicio.Environment["GIT_CONFIG_COUNT"] = "1";
        inicio.Environment["GIT_CONFIG_KEY_0"] = $"http.{OrigemDoGitHub}.extraheader";
        inicio.Environment["GIT_CONFIG_VALUE_0"] = "AUTHORIZATION: basic " +
            Convert.ToBase64String(Encoding.ASCII.GetBytes("x-access-token:" + token));
    }

    // ---- base da esteira (#369, AD-97) ----

    internal async Task<bool> TemCommitAsync(RepositorioDeCodigo repositorio, string sha, CancellationToken cancellationToken)
    {
        if (!Sha1().IsMatch(sha)) throw new InvalidOperationException("A base não é um SHA-1 completo.");
        await using var area = await AbrirAsync(repositorio, cancellationToken);
        return await ConsultarAsync(area, cancellationToken, "cat-file", "-t", sha) == "commit";
    }

    // Em dois passos, para a credencial nunca encontrar a configuração do repositório de trabalho: o bare temporário busca o
    // commit na rede, com o token só no ambiente do processo; depois o repositório cadastrado o recebe do bare, sem token e só
    // por caminho local. Grava objetos e refs/dante/base/<sha>; HEAD, branches, index e arquivos ficam como estavam.
    internal async Task BuscarBaseAsync(RepositorioDeCodigo repositorio, string sha, string token,
        CancellationToken cancellationToken)
    {
        if (!Sha1().IsMatch(sha)) throw new InvalidOperationException("A base não é um SHA-1 completo.");
        if (string.IsNullOrEmpty(token) || token.Any(c => c <= ' ' || c > '~'))
            throw new InvalidOperationException("Credencial inválida para buscar a base.");
        await using var area = await AbrirAsync(repositorio, cancellationToken);
        var referencia = $"{sha}:refs/dante/base/{sha}";
        var rede = Processo(area.Repositorio, [.. TransporteFechado(transporte.Protocolo), "fetch", "--quiet", "--no-tags",
            "--no-write-fetch-head", "--no-recurse-submodules", transporte.Url(repositorio.NomeCompleto), referencia]);
        Autenticar(rede, token);
        if ((await RodarAsync(rede, limiteDoPush, cancellationToken)).Codigo != 0)
            throw new InvalidOperationException($"O commit {sha[..12]} não pôde ser buscado no GitHub.");
        var local = Processo(area.GitDirComum, [.. TransporteFechado("file"), "fetch", "--quiet", "--no-tags",
            "--no-write-fetch-head", "--no-recurse-submodules", "file://" + area.Repositorio, referencia]);
        if ((await RodarAsync(local, limiteDoPush, cancellationToken)).Codigo != 0 ||
            await ConsultarAsync(area, cancellationToken, "cat-file", "-t", sha) != "commit")
            throw new InvalidOperationException($"O commit {sha[..12]} não ficou disponível no repositório local.");
    }

    // ---- inspeção ----

    // Pela cadeia de primeiros pais de base..commit: linear, a não ser pelos merges autorizados (cada um com exatamente os pais
    // registrados). Num commit linear, a contenção vale para tudo o que ele muda; num merge, para o que ele muda em relação aos
    // dois pais (o que veio da principal como está não é escrito pelo D.A.N.T.E.). Com merge, os arquivos contados são os que a
    // PR muda sobre a última principal integrada.
    private async Task<InspecaoDePublicacaoDto> InspecionarAsync(Area area, string commit, string baseDoCommit,
        IReadOnlyDictionary<string, MergeAutorizadoDto>? merges, CancellationToken cancellationToken)
    {
        if (!Sha1().IsMatch(baseDoCommit)) return Violacao(commit, baseDoCommit, "a base não é um SHA-1 completo");
        if (await ConsultarAsync(area, cancellationToken, "cat-file", "-t", baseDoCommit) != "commit")
            return Violacao(commit, baseDoCommit, "a base não existe no repositório local; atualize o checkout");
        var (ancestral, _, _) = await GitAsync(area, cancellationToken, "merge-base", "--is-ancestor", baseDoCommit, commit);
        if (ancestral != 0) return Violacao(commit, baseDoCommit, "a base não é ancestral do commit");
        var intervalo = $"{baseDoCommit}..{commit}";
        if (!int.TryParse(await ConsultarAsync(area, cancellationToken, "rev-list", "--count", "--first-parent", intervalo),
                NumberStyles.None, CultureInfo.InvariantCulture, out var commits))
            throw new InvalidOperationException("Não foi possível contar os commits a publicar.");
        if (commits == 0) return Violacao(commit, baseDoCommit, "não há commits além da base");
        if (commits > MaximoDeCommits) return Violacao(commit, baseDoCommit, $"mais de {MaximoDeCommits} commits");
        var comMerge = (await ConsultarAsync(area, cancellationToken, "rev-list", "--merges", "--first-parent", intervalo) ??
            throw new InvalidOperationException("Não foi possível listar os merges a publicar."))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        string? ultimaPrincipal = null;
        var lista = await ConsultarAsync(area, cancellationToken, "rev-list", "--reverse", "--first-parent", intervalo) ??
            throw new InvalidOperationException("Não foi possível listar os commits a publicar.");
        foreach (var cada in lista.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Sha1().IsMatch(cada)) throw new InvalidOperationException("O Git listou um commit inválido.");
            IEnumerable<EntradaDoDiff> entradas;
            if (comMerge.Contains(cada))
            {
                if (merges?.GetValueOrDefault(cada) is not { } autorizado)
                    return Violacao(commit, baseDoCommit, "o histórico tem merge; publique um histórico linear");
                var pais = (await ConsultarAsync(area, cancellationToken, "rev-list", "--parents", "-n", "1", cada))?.Split(' ');
                if (pais is not [_, var primeiro, var segundo] || primeiro != autorizado.PrimeiroPai || segundo != autorizado.Principal)
                    return Violacao(commit, baseDoCommit, $"o merge {cada[..12]} não tem os pais registrados (head e principal)");
                // A árvore exata que foi validada (e revisada, no conflito): outro conteúdo, mesmo com o mesmo hash canônico (o bit
                // executável de um arquivo novo), não sai.
                if (await ConsultarAsync(area, cancellationToken, "rev-parse", "--verify", "--quiet", "--end-of-options",
                        $"{cada}^{{tree}}") != autorizado.Arvore)
                    return Violacao(commit, baseDoCommit, $"o merge {cada[..12]} não tem a árvore validada");
                // O que difere dos dois pais é escrito pelo merge; e tudo o que a resolução mudou sobre o merge automático também,
                // mesmo quando o resultado coincide com um dos pais (remover o workflow que a principal acrescentou deixa o caminho
                // igual ao do primeiro pai, mas a PR passaria a apagá-lo). O que veio da principal como está não é conferido.
                var automatica = await MergeAutomaticoAsync(area, primeiro, segundo, cancellationToken) ??
                    throw new InvalidOperationException("Não foi possível recalcular o merge a publicar.");
                var doSegundo = (await DiffAsync(area, segundo, cada, cancellationToken)).Select(e => e.Caminho)
                    .ToHashSet(StringComparer.Ordinal);
                entradas = (await DiffAsync(area, primeiro, cada, cancellationToken)).Where(e => doSegundo.Contains(e.Caminho))
                    .Concat(await DiffAsync(area, automatica, cada, cancellationToken)).ToArray();
                ultimaPrincipal = segundo;
            }
            else entradas = await DiffAsync(area, cada + "^", cada, cancellationToken);
            if (entradas.Select(Contencao).FirstOrDefault(v => v is not null) is { } violacao)
                return Violacao(commit, baseDoCommit, $"{violacao} (commit {cada[..12]})");
        }

        var arquivos = (await DiffAsync(area, ultimaPrincipal ?? baseDoCommit, commit, cancellationToken)).Count;
        // A PR sem diferença sobre a última principal integrada (outra PR já trouxe a mesma alteração) também não avança: o pedido
        // e o comando exigem ao menos um arquivo, e uma PR vazia é decisão do dono, nunca de um push.
        if (arquivos == 0)
            return Violacao(commit, baseDoCommit, ultimaPrincipal is null ? "o commit não altera nada em relação à base"
                : "a PR não tem mais diferença em relação à branch principal integrada");
        if (arquivos > MaximoDeArquivos) return Violacao(commit, baseDoCommit, $"mais de {MaximoDeArquivos} arquivos");
        return new InspecaoDePublicacaoDto(commit, baseDoCommit, commits, arquivos, null);
    }

    // A árvore do merge automático dos dois pais, só com objetos (merge-tree, sem atributos da árvore nem do usuário, e a área
    // não tem driver configurado): com conflito, ela tem os marcadores. Nula se o Git não a calculou.
    private async Task<string?> MergeAutomaticoAsync(Area area, string primeiro, string segundo, CancellationToken cancellationToken)
    {
        var (codigo, saida, _) = await GitAsync(area, cancellationToken, "merge-tree", "--write-tree", "--name-only",
            "--no-messages", "-z", primeiro, segundo);
        var arvore = saida.Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return codigo is 0 or 1 && arvore is not null && Sha1().IsMatch(arvore) ? arvore : null;
    }

    private static InspecaoDePublicacaoDto Violacao(string commit, string baseDoCommit, string motivo) =>
        new(commit, baseDoCommit, 0, 0, motivo);

    internal sealed record EntradaDoDiff(string ModoAntigo, string ModoNovo, string Caminho);

    // diff entre dois objetos (nunca a worktree), sem conversão nem programa externo. Formato -z:
    // :<modo antigo> <modo novo> <sha antigo> <sha novo> <status>\0<caminho>\0
    private async Task<IReadOnlyList<EntradaDoDiff>> DiffAsync(Area area, string de, string para,
        CancellationToken cancellationToken)
    {
        var (codigo, saida, _) = await GitAsync(area, cancellationToken, "diff", "--raw", "-z", "--no-abbrev",
            "--no-renames", "--no-ext-diff", "--no-textconv", de, para);
        if (codigo != 0) throw new InvalidOperationException("Não foi possível comparar os commits a publicar.");
        var partes = saida.Split('\0');
        var entradas = new List<EntradaDoDiff>();
        for (var i = 0; i + 1 < partes.Length; i += 2)
        {
            var cabecalho = partes[i].TrimStart('\n');
            if (cabecalho.Length == 0) continue;
            var campos = cabecalho.TrimStart(':').Split(' ');
            if (campos.Length != 5) throw new InvalidOperationException("O Git devolveu uma comparação inesperada.");
            entradas.Add(new EntradaDoDiff(campos[0], campos[1], partes[i + 1]));
        }
        return entradas;
    }

    // Contenção de caminhos: o que uma publicação do D.A.N.T.E. nunca altera. Nulo quando a entrada pode ser publicada.
    internal static string? Contencao(EntradaDoDiff entrada)
    {
        var caminho = entrada.Caminho;
        var exibido = Exibir(caminho);
        if (caminho.Length == 0 || caminho.StartsWith('/') || caminho.Any(char.IsControl))
            return $"caminho inválido {exibido}";
        var componentes = caminho.Split('/');
        if (componentes.Any(c => c is "" or "." or ".." || c.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            return $"caminho fora da contenção {exibido}";
        if (entrada.ModoAntigo == "160000" || entrada.ModoNovo == "160000" ||
            caminho.Equals(".gitmodules", StringComparison.OrdinalIgnoreCase))
            return $"submódulo em {exibido}";
        if (entrada.ModoNovo == "120000") return $"link simbólico em {exibido}";
        if (caminho.StartsWith(".github/workflows/", StringComparison.OrdinalIgnoreCase) ||
            caminho.StartsWith(".github/actions/", StringComparison.OrdinalIgnoreCase))
            return $"workflow do GitHub Actions em {exibido}";
        return null;
    }

    private static string Exibir(string caminho)
    {
        var limpo = new string(caminho.Select(c => char.IsControl(c) ? '?' : c).ToArray());
        return limpo.Length <= 120 ? limpo : limpo[..120] + "…";
    }

    // ---- área temporária ----

    internal sealed class Area(string diretorio, string repositorio, string gitDirComum) : IAsyncDisposable
    {
        public string Repositorio { get; } = repositorio;
        public string GitDirComum { get; } = gitDirComum;

        public ValueTask DisposeAsync()
        {
            try { Directory.Delete(diretorio, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return ValueTask.CompletedTask;
        }
    }

    // O repositório cadastrado (mesmo nome no provedor), o diretório Git comum dele e o bare temporário com alternates.
    private async Task<Area> AbrirAsync(RepositorioDeCodigo repositorio, CancellationToken cancellationToken)
    {
        if (cadastro.Get(repositorio.Alias) is not { GitHub: { } nome } cadastrado ||
            !string.Equals(nome, repositorio.NomeCompleto, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("O repositório não está cadastrado no D.A.N.T.E. com este nome no GitHub.");
        if (!Directory.Exists(cadastrado.Path)) throw new InvalidOperationException("O checkout cadastrado não existe.");

        var consulta = Processo(null, ["rev-parse", "--path-format=absolute", "--git-common-dir"], cadastrado.Path);
        var (codigo, saida, _) = await RodarAsync(consulta, limite, cancellationToken);
        var comum = saida.Trim();
        if (codigo != 0 || !Path.IsPathRooted(comum) || !Directory.Exists(Path.Combine(comum, "objects")))
            throw new InvalidOperationException("O diretório Git do repositório cadastrado não pôde ser lido.");

        var diretorio = Directory.CreateTempSubdirectory("dante-publicacao-").FullName;
        var area = new Area(diretorio, Path.Combine(diretorio, "repo.git"), comum);
        try
        {
            var (iniciado, _, _) = await RodarAsync(Processo(null, ["init", "--bare", "--quiet", "--template=", area.Repositorio],
                diretorio), limite, cancellationToken);
            if (iniciado != 0) throw new InvalidOperationException("Não foi possível preparar a área de publicação.");
            var info = Path.Combine(area.Repositorio, "objects", "info");
            Directory.CreateDirectory(info);
            await File.WriteAllTextAsync(Path.Combine(info, "alternates"), Path.Combine(comum, "objects") + "\n",
                cancellationToken);
            return area;
        }
        catch
        {
            await area.DisposeAsync();
            throw;
        }
    }

    // O commit da branch local, lido no diretório Git comum do repositório cadastrado (as branches das worktrees vivem nele).
    private async Task<string> BranchLocalAsync(Area area, string branch, CancellationToken cancellationToken)
    {
        var consulta = Processo(area.GitDirComum,
            ["rev-parse", "--verify", "--quiet", "--end-of-options", $"refs/heads/{CodigoDaBranch(branch)}^{{commit}}"]);
        var (codigo, saida, _) = await RodarAsync(consulta, limite, cancellationToken);
        var commit = saida.Trim();
        return codigo == 0 && Sha1().IsMatch(commit)
            ? commit
            : throw new InvalidOperationException($"A branch {branch} não existe no repositório local.");
    }

    private static string CodigoDaBranch(string branch) =>
        BranchDoDante().IsMatch(branch) && !branch.Contains("..", StringComparison.Ordinal) &&
        !branch.Contains("//", StringComparison.Ordinal) && !branch.EndsWith('/') && !branch.EndsWith('.') &&
        !branch.EndsWith(".lock", StringComparison.Ordinal) && !branch.Contains("/.", StringComparison.Ordinal)
            ? branch
            : throw new InvalidOperationException("A publicação só usa branches dante/<nome>.");

    // ---- processos ----

    private async Task<string?> ConsultarAsync(Area area, CancellationToken cancellationToken, params string[] argumentos)
    {
        var (codigo, saida, _) = await GitAsync(area, cancellationToken, argumentos);
        return codigo == 0 ? saida.Trim() : null;
    }

    private async Task<(int? Codigo, string Saida, string Erro)> GitAsync(Area area, CancellationToken cancellationToken,
        params string[] argumentos) => await RodarAsync(Processo(area.Repositorio, argumentos), limite, cancellationToken);

    // Conjunto fechado: qualquer outro comando é erro de programação, recusado antes de existir processo.
    internal static bool Permitido(IReadOnlyList<string> argumentos)
    {
        var inicio = 0;
        while (inicio + 1 < argumentos.Count && argumentos[inicio] == "-c")
        {
            var opcao = argumentos[inicio + 1];
            if (!OpcoesPermitidas.Contains(opcao) && !ProtocoloPermitido().IsMatch(opcao)) return false;
            inicio += 2;
        }
        var comando = argumentos.Skip(inicio).ToArray();
        return comando switch
        {
            ["rev-parse", "--path-format=absolute", "--git-common-dir"] => true,
            // A branch dante/… local, ou a árvore de um merge (#423).
            ["rev-parse", "--verify", "--quiet", "--end-of-options", var referencia] =>
                referencia.StartsWith("refs/heads/dante/", StringComparison.Ordinal) && referencia.EndsWith("^{commit}", StringComparison.Ordinal) ||
                referencia.EndsWith("^{tree}", StringComparison.Ordinal) && Sha1().IsMatch(referencia[..^"^{tree}".Length]),
            ["init", "--bare", "--quiet", "--template=", _] => true,
            ["cat-file", "-t", var oid] => Sha1().IsMatch(oid),
            ["merge-base", "--is-ancestor", var a, var b] => Sha1().IsMatch(a) && Sha1().IsMatch(b),
            ["rev-list", "--count", var r] => Intervalo().IsMatch(r),
            ["rev-list", "--count", "--merges", var r] => Intervalo().IsMatch(r),
            ["rev-list", "--reverse", var r] => Intervalo().IsMatch(r),
            // Pela cadeia de primeiros pais (#423): os merges autorizados e os pais de um commit.
            ["rev-list", "--count", "--first-parent", var r] => Intervalo().IsMatch(r),
            ["rev-list", "--merges", "--first-parent", var r] => Intervalo().IsMatch(r),
            ["rev-list", "--reverse", "--first-parent", var r] => Intervalo().IsMatch(r),
            ["rev-list", "--parents", "-n", "1", var oid] => Sha1().IsMatch(oid),
            // O merge automático dos pais de um merge, só com objetos (#423).
            ["merge-tree", "--write-tree", "--name-only", "--no-messages", "-z", var a, var b] => Sha1().IsMatch(a) && Sha1().IsMatch(b),
            ["diff", "--raw", "-z", "--no-abbrev", "--no-renames", "--no-ext-diff", "--no-textconv", var de, var para] =>
                Pai().IsMatch(de) && Sha1().IsMatch(para),
            ["fetch", "--quiet", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules", _, var refspec] =>
                RefspecDaBase().Match(refspec) is { Success: true } base_ && base_.Groups[1].Value == base_.Groups[2].Value,
            ["push", "--porcelain", "--no-verify", _, var refspec] =>
                Refspec().IsMatch(refspec) && !refspec.StartsWith('+'),
            // O avanço (#416): o valor antigo exigido é um SHA completo, da mesma ref do refspec.
            ["push", "--porcelain", "--no-verify", var condicao, _, var refspec] =>
                Refspec().IsMatch(refspec) && !refspec.StartsWith('+') &&
                CondicaoDoAvanco().Match(condicao) is { Success: true } lease &&
                refspec == $"{refspec[..40]}:{lease.Groups[1].Value}" && lease.Groups[2].Value != refspec[..40],
            _ => false
        };
    }

    private static readonly HashSet<string> OpcoesPermitidas = new(StringComparer.Ordinal)
    {
        "core.fsmonitor=false", "core.hooksPath=/dev/null", "gc.auto=0", "maintenance.auto=false", "core.quotepath=off",
        "core.attributesFile=/dev/null",
        "protocol.allow=never", "http.followRedirects=false", "credential.helper=", "core.askPass=", "push.recurseSubmodules=no"
    };

    // gitDir nulo: o comando roda em `cwd` (consulta do diretório comum, init); senão, GIT_DIR fixo.
    private ProcessStartInfo Processo(string? gitDir, string[] argumentos, string? cwd = null)
    {
        // O merge automático (#423) não lê atributos de lugar nenhum: nem da árvore, nem do sistema, nem do usuário.
        var semAtributos = argumentos is ["merge-tree", ..];
        var completos = (string[])["-c", "core.fsmonitor=false", "-c", "core.hooksPath=/dev/null", "-c", "gc.auto=0",
            "-c", "maintenance.auto=false", "-c", "core.quotepath=off",
            .. (semAtributos ? (string[])["-c", "core.attributesFile=/dev/null"] : []), .. argumentos];
        if (!Permitido(completos)) throw new InvalidOperationException("Comando Git fora do conjunto da publicação.");
        var inicio = new ProcessStartInfo(executavel)
        {
            WorkingDirectory = cwd ?? gitDir ?? Path.GetTempPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argumento in completos) inicio.ArgumentList.Add(argumento);
        // Ambiente do zero: nada do Worker (GIT_*, SSH_AUTH_SOCK, tokens, proxies com credencial) chega ao Git.
        var caminho = Environment.GetEnvironmentVariable("PATH");
        inicio.Environment.Clear();
        if (caminho is not null) inicio.Environment["PATH"] = caminho;
        foreach (var certificado in new[] { "SSL_CERT_FILE", "SSL_CERT_DIR" })
            if (Environment.GetEnvironmentVariable(certificado) is { Length: > 0 } valor) inicio.Environment[certificado] = valor;
        inicio.Environment["HOME"] = Path.GetTempPath();
        inicio.Environment["LC_ALL"] = "C";
        inicio.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        inicio.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        inicio.Environment["GIT_TERMINAL_PROMPT"] = "0";
        inicio.Environment["GIT_NO_LAZY_FETCH"] = "1";
        if (semAtributos)
        {
            // A árvore vazia como fonte de atributos e nenhum do sistema: um .gitattributes de qualquer lado não muda o merge.
            inicio.Environment["GIT_ATTR_NOSYSTEM"] = "1";
            inicio.Environment["GIT_ATTR_SOURCE"] = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";
        }
        if (gitDir is not null) inicio.Environment["GIT_DIR"] = gitDir;
        return inicio;
    }

    // Código de saída nulo: o processo passou do prazo e foi encerrado.
    private static async Task<(int? Codigo, string Saida, string Erro)> RodarAsync(ProcessStartInfo inicio, TimeSpan prazoMaximo,
        CancellationToken cancellationToken)
    {
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        prazo.CancelAfter(prazoMaximo);
        Process? processo = null;
        try
        {
            processo = Process.Start(inicio) ?? throw new InvalidOperationException("Não foi possível executar o Git.");
            var saida = processo.StandardOutput.ReadToEndAsync(prazo.Token);
            var erro = processo.StandardError.ReadToEndAsync(prazo.Token);
            await processo.WaitForExitAsync(prazo.Token);
            return (processo.ExitCode, await saida, (await erro).Trim());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "", "");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or DirectoryNotFoundException)
        {
            throw new InvalidOperationException("Não foi possível executar o Git.");
        }
        finally
        {
            try { if (processo is { HasExited: false }) processo.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            processo?.Dispose();
        }
    }

    // Só a primeira linha, curta e sem nada que pareça credencial (o Git não imprime o cabeçalho, mas o texto vai ao
    // ledger e ao usuário).
    private static string Detalhe(string erro)
    {
        var linha = erro.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        linha = Dante.Application.SegurancaDoBrain.ProtecaoDeSegredos.Redigir(linha) ?? "";
        return linha.Length <= 200 ? linha : linha[..200];
    }

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha1();

    [GeneratedRegex("^protocol\\.(https|file)\\.allow=always$", RegexOptions.CultureInvariant)]
    private static partial Regex ProtocoloPermitido();

    [GeneratedRegex("^[0-9a-f]{40}\\^?$", RegexOptions.CultureInvariant)]
    private static partial Regex Pai();

    [GeneratedRegex("^[0-9a-f]{40}\\.\\.[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex Intervalo();

    [GeneratedRegex("^[0-9a-f]{40}:refs/heads/dante/[A-Za-z0-9][A-Za-z0-9._/-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Refspec();

    [GeneratedRegex("^--force-with-lease=(refs/heads/dante/[A-Za-z0-9][A-Za-z0-9._/-]*):([0-9a-f]{40})$", RegexOptions.CultureInvariant)]
    private static partial Regex CondicaoDoAvanco();

    [GeneratedRegex("^([0-9a-f]{40}):refs/dante/base/([0-9a-f]{40})$", RegexOptions.CultureInvariant)]
    private static partial Regex RefspecDaBase();

    [GeneratedRegex("^dante/[A-Za-z0-9][A-Za-z0-9._/-]{0,193}$", RegexOptions.CultureInvariant)]
    private static partial Regex BranchDoDante();
}

internal enum SituacaoDoPush
{
    Enviado,
    JaAtualizado,
    Rejeitado,
    Inconclusivo
}

internal sealed record ResultadoDoPush(SituacaoDoPush Situacao, string? Detalhe);

// Para onde o push vai e por qual transporte. Produção: só https://github.com/<dono>/<repo>.git. Os testes apontam para
// um repositório bare local (file), sem rede.
internal sealed record TransporteDaPublicacao(string Protocolo, Func<string, string> Url)
{
    internal static readonly TransporteDaPublicacao GitHub = new("https", nome => $"https://github.com/{nome}.git");
}
