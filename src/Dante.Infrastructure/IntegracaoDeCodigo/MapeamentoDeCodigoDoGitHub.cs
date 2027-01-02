using System.Globalization;
using System.Text.Json;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.IntegracaoDeCodigo;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Tradução das respostas da API REST do GitHub para os contratos neutros de código (#346). Toda resposta é dado não
// confiável: campo ausente, de outro tipo, ID não positivo, SHA abreviado, URL fora da página oficial do item, item de
// outro repositório ou estado desconhecido viram FalhaNoProvedorDeCodigoException(Inconsistente), nunca um valor
// aproximado. Título passa pela SanitizacaoDeTextoDeCi (AD-76) e vira uma linha curta; o corpo da Issue é devolvido
// como dado, só para a Application extrair dependências.
//
//   Issue: state open → Aberto; closed + state_reason completed → Concluido; closed + qualquer outro → FechadoSemConclusao
//   Item que é PR (campo pull_request): open → Aberto; closed + merged_at → Concluido; closed sem merge → FechadoSemConclusao
//   PR (pulls/{n}): open → Aberto; closed + merged_at → Mesclado; closed → Fechado
internal static class MapeamentoDeCodigoDoGitHub
{
    private const string HostDaApi = "api.github.com";

    // repos/{dono}/{repo}: o mesmo repositório (nome e, se já conhecido, ID) e a branch padrão.
    internal static (RepositorioDeCodigo Confirmado, string BranchPadrao) Repositorio(RepositorioDeCodigo esperado,
        JsonElement repo) => Traduzir(() =>
        (MesmoRepositorio(esperado, repo), RepositorioNoProvedorDto.ExigirBranch(Texto(repo, "default_branch"))));

    // git/ref/heads/{branch}: a ref exata, apontando para um commit, com SHA completo.
    internal static string ShaDaBranch(string branch, JsonElement referencia)
    {
        try
        {
            if (Texto(referencia, "ref") != $"refs/heads/{branch}")
                throw Inconsistente("O GitHub devolveu outra referência que não a branch padrão.");
            var objeto = Objeto(referencia, "object");
            if (Texto(objeto, "type") != "commit") throw Inconsistente("A branch padrão não aponta para um commit.");
            return Texto(objeto, "sha");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            throw Inconsistente("O GitHub devolveu uma referência de branch inválida.");
        }
    }

    // Issue (ou PR pela rota de Issues). O repositório vem do repository_url da API, que tem de ser o do pedido.
    internal static IssueDeCodigoDto Issue(RepositorioDeCodigo confirmado, JsonElement item) => Traduzir(() =>
    {
        var urlDoRepositorio = Texto(item, "repository_url");
        if (!Uri.TryCreate(urlDoRepositorio, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || !string.Equals(url.Host, HostDaApi, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(url.AbsolutePath, $"/repos/{confirmado.NomeCompleto}", StringComparison.OrdinalIgnoreCase))
            throw Inconsistente("O GitHub devolveu Issue de outro repositório; o resultado foi descartado.");

        var pr = Campo(item, "pull_request") is { ValueKind: JsonValueKind.Object } detalhe ? detalhe : (JsonElement?)null;
        var aberta = Texto(item, "state") switch
        {
            "open" => true,
            "closed" => false,
            _ => throw Inconsistente("O GitHub devolveu um estado de Issue desconhecido.")
        };
        var estado = aberta ? EstadoDoItemDeCodigo.Aberto
            : pr is { } doPr ? (TextoOpcional(doPr, "merged_at") is not null ? EstadoDoItemDeCodigo.Concluido : EstadoDoItemDeCodigo.FechadoSemConclusao)
            : TextoOpcional(item, "state_reason") == "completed" ? EstadoDoItemDeCodigo.Concluido
            : EstadoDoItemDeCodigo.FechadoSemConclusao;
        var corpo = Campo(item, "body") switch
        {
            null or { ValueKind: JsonValueKind.Null } => string.Empty,
            { ValueKind: JsonValueKind.String } texto => texto.GetString()!,
            _ => throw Inconsistente("O GitHub devolveu um corpo de Issue que não é texto.")
        };
        if (corpo.Length > IssueDeCodigoDto.TamanhoMaximoDoCorpo)
            throw Inconsistente("O GitHub devolveu um corpo de Issue maior que o limite de leitura.");

        var numero = Int(item, "number");
        return new IssueDeCodigoDto(confirmado, numero, Long(item, "id"), pr is not null, estado, Titulo(item), corpo,
            Labels(item), Usuario(Campo(item, "user")), Data(item, "updated_at"), Url(item));
    });

    // Evento de Issue: só labeled e unlabeled interessam; os demais voltam nulos e são ignorados.
    // Proveniência (#371, AD-91) por performed_via_github_app: objeto com ID é a GitHub App que agiu em nome do ator;
    // null declarado é ação sem GitHub App; chave ausente é indeterminada (nunca lida como ação direta). Outro formato,
    // ou App sem ID, torna a resposta inconsistente.
    internal static EventoDeLabelDto? EventoDeLabel(JsonElement evento) => Traduzir(() =>
    {
        var tipo = Texto(evento, "event");
        if (tipo is not ("labeled" or "unlabeled")) return null;
        var (proveniencia, app) = Campo(evento, "performed_via_github_app") switch
        {
            null => (ProvenienciaDoEvento.Indeterminada, (long?)null),
            { ValueKind: JsonValueKind.Null } => (ProvenienciaDoEvento.Direta, null),
            { ValueKind: JsonValueKind.Object } via => (ProvenienciaDoEvento.ViaGitHubApp, Long(via, "id")),
            _ => throw Inconsistente("O GitHub devolveu a App de um evento em formato inesperado.")
        };
        return new EventoDeLabelDto(Long(evento, "id"), Texto(Objeto(evento, "label"), "name"), tipo == "labeled",
            Usuario(Campo(evento, "actor")), Data(evento, "created_at"), proveniencia, app);
    });

    // PR lido pela rota de PRs. O repositório de destino (base) tem de ser exatamente o consultado, por nome e ID.
    internal static PullRequestDeCodigoDto PullRequest(RepositorioDeCodigo esperado, int numero, JsonElement pr) => Traduzir(() =>
    {
        if (Int(pr, "number") != numero) throw Inconsistente("O GitHub devolveu outro PR que não o pedido.");
        var baseDoPr = Objeto(pr, "base");
        var destino = MesmoRepositorio(esperado, Objeto(baseDoPr, "repo"));
        var head = Objeto(pr, "head");
        var deFork = Campo(head, "repo") switch
        {
            null or { ValueKind: JsonValueKind.Null } => true,
            { ValueKind: JsonValueKind.Object } repoDoHead => Long(repoDoHead, "id") != destino.IdNoProvedor,
            _ => throw Inconsistente("O GitHub devolveu o repositório do head em formato inesperado.")
        };
        var estado = Texto(pr, "state") switch
        {
            "open" => EstadoDoPullRequestDeCodigo.Aberto,
            "closed" when TextoOpcional(pr, "merged_at") is not null => EstadoDoPullRequestDeCodigo.Mesclado,
            "closed" => EstadoDoPullRequestDeCodigo.Fechado,
            _ => throw Inconsistente("O GitHub devolveu um estado de PR desconhecido.")
        };
        var rascunho = Campo(pr, "draft") is { ValueKind: JsonValueKind.True };
        return new PullRequestDeCodigoDto(destino, numero, Long(pr, "id"), estado, rascunho, Texto(head, "sha"),
            Texto(head, "ref"), deFork, Texto(baseDoPr, "sha"), Texto(baseDoPr, "ref"), Titulo(pr), Labels(pr),
            Usuario(Campo(pr, "user")), Data(pr, "updated_at"), Url(pr));
    });

    // Número de um item de lista (PRs de uma branch, #350), antes do mapeamento completo.
    internal static int Numero(JsonElement item) => Traduzir(() => Int(item, "number"));

    // Revisão de PR (#240, AD-165). O estado fora dos conhecidos, um corpo que não é texto ou maior que o limite tornam a resposta
    // inconsistente. performed_via_github_app com objeto é uma App agindo em nome do autor; ausente ou nulo, não.
    internal static RevisaoDePullRequestDto Revisao(JsonElement revisao) => Traduzir(() =>
    {
        var estado = Texto(revisao, "state") switch
        {
            "APPROVED" => EstadoDaRevisaoDePullRequest.Aprovada,
            "CHANGES_REQUESTED" => EstadoDaRevisaoDePullRequest.PedeAlteracoes,
            "COMMENTED" => EstadoDaRevisaoDePullRequest.Comentario,
            "DISMISSED" => EstadoDaRevisaoDePullRequest.Descartada,
            "PENDING" => EstadoDaRevisaoDePullRequest.Pendente,
            _ => throw Inconsistente("O GitHub devolveu um estado de revisão desconhecido.")
        };
        var corpo = TextoOpcional(revisao, "body") ?? string.Empty;
        if (corpo.Length > RevisaoDePullRequestDto.TamanhoMaximoDoCorpo)
            throw Inconsistente("O GitHub devolveu o texto de uma revisão maior que o limite de leitura.");
        var viaApp = Campo(revisao, "performed_via_github_app") is { ValueKind: JsonValueKind.Object };
        var enviada = TextoOpcional(revisao, "submitted_at") is null ? (DateTimeOffset?)null : Data(revisao, "submitted_at");
        return new RevisaoDePullRequestDto(Long(revisao, "id"), estado, Usuario(Campo(revisao, "user")), viaApp,
            TextoOpcional(revisao, "commit_id")?.ToLowerInvariant(), enviada, corpo);
    });

    // Comentário de Issue ou PR (#350): o corpo e a App que o criou (nula se foi uma pessoa). Só o comentário da própria
    // App conta como efeito de uma mutação; texto de terceiros com o marcador não engana a idempotência.
    internal static (string Corpo, long? IdDaApp) Comentario(JsonElement comentario) => Traduzir(() =>
    {
        var corpo = TextoOpcional(comentario, "body") ?? "";
        long? app = Campo(comentario, "performed_via_github_app") is { ValueKind: JsonValueKind.Object } via
            ? Long(via, "id") : null;
        return (corpo, app);
    });

    // A PR criada, como o POST a devolve (#416): número e ID, a ligação direta entre a nossa escrita e a PR relida.
    internal static (int Numero, long Id) PullRequestCriada(JsonElement pr) => Traduzir(() => (Int(pr, "number"), Long(pr, "id")));

    // A PR lida como Issue (#416): o número, se é mesmo PR, o corpo e a proveniência declarada pelo GitHub. Só ela prova a
    // autoria; o marcador no corpo, editável por qualquer um, não basta sozinho. A proveniência é ViaGitHubApp (com o ID)
    // quando o GitHub declara a App com ID válido; Direta só quando declara explicitamente que nenhuma App agiu e o autor é
    // uma conta de pessoa; qualquer outra forma (campo ausente, inválido, autor ausente ou de outro tipo) é Indeterminada,
    // que não prova nem a nossa autoria nem a de outro.
    internal static (int Numero, bool EhPullRequest, string Corpo, ProvenienciaDoEvento Proveniencia, long? IdDaApp)
        ProvenienciaDaPullRequest(JsonElement issue) => Traduzir(() =>
        {
            var (proveniencia, app) = Campo(issue, "performed_via_github_app") switch
            {
                { ValueKind: JsonValueKind.Object } via when IdValido(via) is { } id => (ProvenienciaDoEvento.ViaGitHubApp, (long?)id),
                { ValueKind: JsonValueKind.Null } when AutorEhPessoa(issue) => (ProvenienciaDoEvento.Direta, null),
                _ => (ProvenienciaDoEvento.Indeterminada, null)
            };
            return (Int(issue, "number"), Campo(issue, "pull_request") is { ValueKind: JsonValueKind.Object },
                TextoOpcional(issue, "body") ?? "", proveniencia, app);
        });

    private static long? IdValido(JsonElement objeto) =>
        Campo(objeto, "id") is { ValueKind: JsonValueKind.Number } valor && valor.TryGetInt64(out var id) && id > 0 ? id : null;

    private static bool AutorEhPessoa(JsonElement item) =>
        Campo(item, "user") is { ValueKind: JsonValueKind.Object } autor && IdValido(autor) is not null
        && Campo(autor, "type") is { ValueKind: JsonValueKind.String } tipo && tipo.GetString() == "User";

    // Repositório devolvido tem de ser o pedido: mesmo nome e, quando já conhecido, mesmo ID.
    private static RepositorioDeCodigo MesmoRepositorio(RepositorioDeCodigo esperado, JsonElement repo)
    {
        var id = Long(repo, "id");
        if (!string.Equals(Texto(repo, "full_name"), esperado.NomeCompleto, StringComparison.OrdinalIgnoreCase)
            || esperado.IdNoProvedor is { } conhecido && conhecido != id)
            throw Inconsistente("O GitHub devolveu dado de outro repositório; o resultado foi descartado.");
        return esperado.Confirmado(id);
    }

    private static IReadOnlyList<string> Labels(JsonElement item)
    {
        if (Campo(item, "labels") is not { ValueKind: JsonValueKind.Array } labels)
            throw Inconsistente("O GitHub devolveu um item sem a lista de labels.");
        if (labels.GetArrayLength() > 100) throw Inconsistente("O GitHub devolveu labels demais num item.");
        return labels.EnumerateArray().Select(l => Texto(l, "name")).ToArray();
    }

    // Autor ou ator: nulo é conta apagada. Só o tipo "User" é conta humana; App, bot e organização nunca autorizam.
    private static UsuarioDeCodigoDto? Usuario(JsonElement? usuario) => usuario switch
    {
        null or { ValueKind: JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.Object } conta => new UsuarioDeCodigoDto(Long(conta, "id"), Texto(conta, "login"),
            Texto(conta, "type") == "User"),
        _ => throw Inconsistente("O GitHub devolveu um usuário em formato inesperado.")
    };

    // Título escrito por quem abriu o item: sem sequências de terminal nem invisíveis, linha de credencial aparente
    // redigida, uma linha só e no máximo 256 caracteres (sem partir um par substituto).
    private static string Titulo(JsonElement item)
    {
        var bruto = Texto(item, "title");
        if (bruto.Length > 1024) throw Inconsistente("O GitHub devolveu um título maior que o limite.");
        var limpo = string.Join(' ', SanitizacaoDeTextoDeCi.Sanitizar(bruto, 8192).Texto
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (limpo.Length > IssueDeCodigoDto.TamanhoMaximoDoTitulo)
        {
            var corte = IssueDeCodigoDto.TamanhoMaximoDoTitulo;
            if (char.IsHighSurrogate(limpo[corte - 1])) corte--;
            limpo = limpo[..corte].TrimEnd();
        }

        return limpo.Length == 0 ? "(sem título)" : limpo;
    }

    private static Uri Url(JsonElement item) =>
        Uri.TryCreate(Texto(item, "html_url"), UriKind.Absolute, out var url)
            ? url
            : throw Inconsistente("O GitHub devolveu um link inválido.");

    private static T Traduzir<T>(Func<T> traduzir)
    {
        try
        {
            return traduzir();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            throw Inconsistente("O GitHub devolveu dados que não formam um item válido.");
        }
    }

    internal static long Long(JsonElement elemento, string nome) =>
        Campo(elemento, nome) is { ValueKind: JsonValueKind.Number } valor && valor.TryGetInt64(out var numero) && numero > 0
            ? numero
            : throw Inconsistente("Resposta do GitHub sem um identificador numérico válido.");

    private static int Int(JsonElement elemento, string nome) =>
        Long(elemento, nome) is var valor and <= int.MaxValue
            ? (int)valor
            : throw Inconsistente("Resposta do GitHub com número fora da faixa.");

    private static string Texto(JsonElement elemento, string nome) =>
        TextoOpcional(elemento, nome) ?? throw Inconsistente("Resposta do GitHub sem um campo de texto obrigatório.");

    private static string? TextoOpcional(JsonElement elemento, string nome) => Campo(elemento, nome) switch
    {
        null or { ValueKind: JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.String } texto => texto.GetString(),
        _ => throw Inconsistente("Resposta do GitHub com campo de texto em formato inesperado.")
    };

    private static JsonElement Objeto(JsonElement elemento, string nome) =>
        Campo(elemento, nome) is { ValueKind: JsonValueKind.Object } valor
            ? valor
            : throw Inconsistente("Resposta do GitHub sem um objeto obrigatório.");

    private static JsonElement? Campo(JsonElement elemento, string nome) =>
        elemento.ValueKind == JsonValueKind.Object && elemento.TryGetProperty(nome, out var valor) ? valor : null;

    private static DateTimeOffset Data(JsonElement elemento, string nome) =>
        DateTimeOffset.TryParse(Texto(elemento, nome), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var data)
            ? data
            : throw Inconsistente("Resposta do GitHub com data inválida.");

    internal static FalhaNoProvedorDeCodigoException Inconsistente(string mensagem) =>
        new(MotivoDaFalhaDeCodigo.Inconsistente, mensagem);
}
