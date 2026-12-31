using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dante.Tests;

// GitHub simulado com estado para as mutações do provedor de código (#350): repositório dono/app (ID 42), Issues com
// labels, eventos e comentários, PRs, refs (ou um repositório bare local como remoto do push) e a emissão e revogação
// de tokens de instalação. Cada token emitido guarda as permissões que o GitHub devolveu; toda escrita confere que o
// token tem a permissão de escrita da rota (senão 403), então um token de leitura nunca escreve. Falhas são injetadas por
// rota: antes da escrita (status sem efeito) ou depois de aplicá-la (a resposta se perde). Nada vai à rede.
internal sealed class GitHubSimulado : HttpMessageHandler
{
    internal const string Api = "https://api.github.com/";
    internal const string Repo = "repos/dono/app";
    internal const long IdDoRepositorio = 42;
    internal const long AppId = 11;
    internal const long Autorizador = 1001;
    internal const string Base = "1111111111111111111111111111111111111111";

    private readonly object trava = new();
    private int tokens;

    public Dictionary<int, IssueSimulada> Issues { get; } = new();
    public List<PrSimulado> Prs { get; } = new();
    // Quantas listas de PR ainda saem vazias, como no atraso de leitura depois da criação.
    public int AtrasarPrs { get; set; }
    public Dictionary<string, string> Refs { get; } = new(StringComparer.Ordinal) { ["main"] = Base };
    // Com um remoto Git local, as refs vêm dele (o push real das publicações).
    public string? RemotoGit { get; set; }
    // Atraso de propagação: as próximas N leituras da ref da branch devolvem este SHA antigo, seja qual for o real.
    public Dictionary<string, (string Sha, int Vezes)> RefsDefasadas { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, string>> PermissoesDoToken { get; } = new(StringComparer.Ordinal);
    public List<(string Metodo, string Caminho, string? Autorizacao, string? Corpo)> Requisicoes { get; } = new();
    public List<string> Revogados { get; } = new();
    public List<JsonObject> Emissoes { get; } = new();
    // Permissões devolvidas na emissão; nulo devolve as pedidas.
    public Func<JsonObject, JsonObject>? PermissoesEmitidas { get; set; }
    public string RepositorioEmitido { get; set; } = "dono/app";
    // Workflows do repositório (#417) e as execuções deles; um disparo cria uma execução no head da branch pedida.
    public HashSet<string> Workflows { get; } = new(StringComparer.Ordinal) { "dante-ci.yml" };
    public List<ExecucaoDeWorkflowSimulada> ExecucoesDeWorkflow { get; } = new();
    // Quantas listas de execuções ainda saem vazias, como no atraso de leitura depois do disparo.
    public int AtrasarExecucoes { get; set; }
    // Roda a cada listagem de execuções, antes da resposta (ex.: a branch que anda durante a consulta).
    public Action? AoListarExecucoes { get; set; }
    // Troca a resposta da listagem de execuções (ex.: uma resposta inconsistente).
    public Func<JsonObject, JsonObject>? AdulterarExecucoes { get; set; }
    // Roda no disparo, antes de o GitHub resolver a branch (ex.: a branch que anda depois da última leitura do D.A.N.T.E.).
    public Action? AoDisparar { get; set; }
    // Altera a PR lida como Issue antes de devolvê-la (#416): proveniência ausente, inválida ou incompleta.
    public Action<JsonObject>? AjustarPrComoIssue { get; set; }
    private readonly List<Falha> falhas = new();

    public IEnumerable<(string Metodo, string Caminho)> Escritas => Requisicoes
        .Where(r => r.Metodo != "GET" && !r.Caminho.StartsWith("app/", StringComparison.Ordinal) && r.Caminho != "installation/token")
        .Select(r => (r.Metodo, r.Caminho));

    internal sealed class IssueSimulada(int numero)
    {
        public int Numero { get; } = numero;
        public long Id { get; set; } = numero * 1001L;
        public string Estado { get; set; } = "open";
        public string Corpo { get; set; } = "## Dependências\n\nNenhuma.";
        public long Autor { get; set; } = 2002;
        public List<string> Labels { get; } = ["esteira:autorizada", "status:ready"];
        public List<(string Corpo, long? App)> Comentarios { get; } = [];
        public JsonArray Eventos { get; set; } = new(
            Evento(3, "labeled", "status:ready", Autorizador), Evento(4, "labeled", "esteira:autorizada", Autorizador));
    }

    internal sealed record ExecucaoDeWorkflowSimulada(long Id, string Workflow, string Head, string Branch, string Evento);

    // Corpo: o texto da PR (a criação pelo POST guarda o enviado, com o marcador da aprovação); nulo nas PRs postas à mão.
    // App: a App que criou a PR (performed_via_github_app), a do D.A.N.T.E. na criação pelo POST; nula se foi uma pessoa.
    internal sealed record PrSimulado(int Numero, long Id, string Branch, string Head, string BaseRef, string Estado,
        string? Corpo = null, long? App = null);

    // #417 (AD-132): chamado com o corpo do POST de criação de PR antes de qualquer efeito (e antes de uma falha simulada), para outra
    // via criar a PR da branch nesse intervalo.
    public Action<JsonNode>? AoPedirPr { get; set; }
    // #497 (AD-163): roda uma vez, logo depois de a PR ser criada (ex.: alguém mexe na Issue antes do encaminhamento).
    public Action<PrSimulado>? AoCriarPr { get; set; }
    // #417 (AD-132): o corpo da resposta da criação de PR, trocado (nulo responde sem corpo).
    public Func<JsonObject, JsonObject?>? AdulterarCriacaoDePr { get; set; }

    private sealed record Falha(string Metodo, string Prefixo, bool DepoisDeAplicar, HttpStatusCode? Status, int Vezes, int Pular)
    {
        public int Restantes { get; set; } = Vezes;
        public int APular { get; set; } = Pular;
    }

    // Falha na próxima requisição (ou nas próximas `vezes`) cujo caminho começa com o prefixo. Status nulo: exceção de
    // rede (a resposta se perde). DepoisDeAplicar: a escrita é feita e só a resposta falha.
    public void Falhar(string metodo, string prefixo, HttpStatusCode? status = null, bool depoisDeAplicar = false, int vezes = 1,
        int pular = 0) =>
        falhas.Add(new Falha(metodo, prefixo, depoisDeAplicar, status, vezes, pular));

    // O provedor voltou: nenhuma falha pendente.
    public void Normalizar()
    {
        lock (trava) falhas.Clear();
    }

    // performed_via_github_app (#371): null, como o GitHub declara quando nenhuma App agiu; com viaApp, a App que agiu
    // em nome do ator (o conector da #370).
    internal static JsonObject Evento(long id, string evento, string label, long ator, string tipo = "User", bool viaApp = false) => new()
    {
        ["id"] = id,
        ["event"] = evento,
        ["actor"] = new JsonObject { ["id"] = ator, ["login"] = $"conta{ator}", ["type"] = tipo },
        ["label"] = new JsonObject { ["name"] = label, ["color"] = "fff" },
        ["created_at"] = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero).AddMinutes(id).ToString("O"),
        ["performed_via_github_app"] = viaApp
            ? new JsonObject { ["id"] = 1144995, ["slug"] = "chatgpt-codex-connector" }
            : null
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        Assert.StartsWith(Api, url);
        var caminho = url[Api.Length..];
        var corpo = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var metodo = request.Method.Method;
        var autorizacao = request.Headers.Authorization?.ToString();
        Falha? falha;
        lock (trava)
        {
            Requisicoes.Add((metodo, caminho, autorizacao, corpo));
            falha = falhas.FirstOrDefault(f => f.Restantes > 0 && f.Metodo == metodo && caminho.StartsWith(f.Prefixo, StringComparison.Ordinal));
            if (falha is { APular: > 0 })
            {
                falha.APular--;
                falha = null;
            }
            if (falha is not null) falha.Restantes--;
        }
        if (metodo == "POST" && caminho == $"{Repo}/pulls") AoPedirPr?.Invoke(JsonNode.Parse(corpo!)!);
        if (falha is { DepoisDeAplicar: false })
            return falha.Status is { } status ? Json(status, new JsonObject { ["message"] = "falha simulada" })
                : throw new HttpRequestException("rede simulada");
        HttpResponseMessage resposta;
        lock (trava) resposta = Responder(metodo, caminho, autorizacao, corpo);
        if (falha is { DepoisDeAplicar: true })
        {
            resposta.Dispose();
            return falha.Status is { } status ? Json(status, new JsonObject { ["message"] = "falha depois de aplicar" })
                : throw new HttpRequestException("resposta perdida depois de aplicar");
        }
        return resposta;
    }

    private HttpResponseMessage Responder(string metodo, string caminho, string? autorizacao, string? corpo)
    {
        if (metodo == "POST" && caminho == "app/installations/22/access_tokens") return Emitir(corpo!);
        if (metodo == "DELETE" && caminho == "installation/token")
        {
            Revogados.Add(autorizacao!["Bearer ".Length..]);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        var token = autorizacao?.StartsWith("Bearer ghs_", StringComparison.Ordinal) == true ? autorizacao["Bearer ".Length..] : null;
        if (token is null || !PermissoesDoToken.TryGetValue(token, out var permissoes)) return Json(HttpStatusCode.Unauthorized, new JsonObject());
        if (Revogados.Contains(token)) return Json(HttpStatusCode.Unauthorized, new JsonObject());
        if (!caminho.StartsWith(Repo, StringComparison.Ordinal)) throw new InvalidOperationException($"Rota inesperada: {metodo} {caminho}");
        var resto = caminho[Repo.Length..];
        var (rota, consulta) = resto.IndexOf('?') is var q and >= 0 ? (resto[..q], resto[(q + 1)..]) : (resto, "");

        if (metodo != "GET")
        {
            var exigida = rota.StartsWith("/actions", StringComparison.Ordinal) ? "actions"
                : rota.StartsWith("/pulls", StringComparison.Ordinal) ? "pull_requests"
                : rota.StartsWith("/issues", StringComparison.Ordinal) && rota.EndsWith("/comments", StringComparison.Ordinal) &&
                  Prs.Any(p => rota == $"/issues/{p.Numero}/comments") ? "pull_requests"
                : rota.StartsWith("/issues", StringComparison.Ordinal) ? "issues" : "contents";
            if (permissoes.GetValueOrDefault(exigida) != "write") return Json(HttpStatusCode.Forbidden, new JsonObject { ["message"] = "sem permissão" });
        }

        // Ler execuções de workflow exige a permissão actions (o token de leitura da AD-80 não a tem).
        if (rota.StartsWith("/actions", StringComparison.Ordinal) && !permissoes.ContainsKey("actions"))
            return Json(HttpStatusCode.Forbidden, new JsonObject { ["message"] = "sem permissão" });
        // Ler refs exige a permissão contents (leitura basta).
        if (rota.StartsWith("/git", StringComparison.Ordinal) && !permissoes.ContainsKey("contents"))
            return Json(HttpStatusCode.Forbidden, new JsonObject { ["message"] = "sem permissão" });
        var partes = rota.Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (metodo, partes)
        {
            case ("GET", []):
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["id"] = IdDoRepositorio, ["full_name"] = "dono/app", ["default_branch"] = "main", ["private"] = true
                });
            case ("GET", ["git", "ref", "heads", ..]):
            {
                var branch = string.Join('/', partes.Skip(3).Select(Uri.UnescapeDataString));
                string? defasado = null;
                if (RefsDefasadas.TryGetValue(branch, out var atraso) && atraso.Vezes > 0)
                {
                    RefsDefasadas[branch] = (atraso.Sha, atraso.Vezes - 1);
                    defasado = atraso.Sha;
                }
                return (defasado ?? ShaDaRef(branch)) is { } sha
                    ? Json(HttpStatusCode.OK, new JsonObject
                    {
                        ["ref"] = $"refs/heads/{branch}", ["object"] = new JsonObject { ["type"] = "commit", ["sha"] = sha }
                    })
                    : Json(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Not Found" });
            }
            case ("GET", ["issues"]):
            {
                var pedidas = Uri.UnescapeDataString(consulta.Split('&').First(p => p.StartsWith("labels=", StringComparison.Ordinal))[7..]).Split(',');
                return Json(HttpStatusCode.OK, new JsonArray(Issues.Values.Where(i => i.Estado == "open" && pedidas.All(i.Labels.Contains))
                    .OrderBy(i => i.Numero).Select(i => (JsonNode)IssueJson(i)).ToArray()));
            }
            case ("GET", ["issues", var n]):
                // Como no GitHub, uma PR também é lida por aqui, marcada como PR.
                if (Prs.FirstOrDefault(p => p.Numero == int.Parse(n)) is { } comoIssue)
                {
                    var json = PrJson(comoIssue);
                    json["repository_url"] = "https://api.github.com/repos/dono/app";
                    foreach (var (campo, valor) in PrComoIssueJson(comoIssue)) json[campo] = valor?.DeepClone();
                    json["pull_request"]!["merged_at"] = json["merged_at"]?.DeepClone();
                    return Json(HttpStatusCode.OK, Ajustada(json));
                }
                return Issues.TryGetValue(int.Parse(n), out var issue) ? Json(HttpStatusCode.OK, IssueJson(issue))
                    : Json(HttpStatusCode.NotFound, new JsonObject());
            case ("GET", ["issues", var n, "events"]):
                return Json(HttpStatusCode.OK, Issues[int.Parse(n)].Eventos.DeepClone());
            case ("GET", ["issues", var n, "comments"]):
            {
                var pagina = int.Parse(consulta.Split('&').First(p => p.StartsWith("page=", StringComparison.Ordinal))[5..]);
                var comentarios = Comentarios(int.Parse(n));
                return Json(HttpStatusCode.OK, new JsonArray(comentarios.Skip((pagina - 1) * 100).Take(100).Select((c, i) => (JsonNode)new JsonObject
                {
                    ["id"] = 9000 + i,
                    ["body"] = c.Corpo,
                    ["user"] = new JsonObject { ["id"] = c.App is null ? 5 : 77, ["login"] = c.App is null ? "pessoa" : "dante[bot]", ["type"] = c.App is null ? "User" : "Bot" },
                    ["performed_via_github_app"] = c.App is { } app ? new JsonObject { ["id"] = app, ["slug"] = "dante" } : null
                }).ToArray()));
            }
            case ("POST", ["issues", var n, "labels"]):
            {
                var alvo = Issues[int.Parse(n)];
                foreach (var label in JsonNode.Parse(corpo!)!["labels"]!.AsArray()) if (!alvo.Labels.Contains(label!.GetValue<string>())) alvo.Labels.Add(label.GetValue<string>());
                return Json(HttpStatusCode.OK, Labels(alvo));
            }
            case ("DELETE", ["issues", var n, "labels", var label]):
            {
                var alvo = Issues[int.Parse(n)];
                return alvo.Labels.Remove(Uri.UnescapeDataString(label)) ? Json(HttpStatusCode.OK, Labels(alvo))
                    : Json(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Label does not exist" });
            }
            case ("POST", ["issues", var n, "comments"]):
            {
                Comentarios(int.Parse(n)).Add((JsonNode.Parse(corpo!)!["body"]!.GetValue<string>(), AppId));
                return Json(HttpStatusCode.Created, new JsonObject { ["id"] = 1 });
            }
            case ("GET", ["pulls"]):
            {
                var head = Uri.UnescapeDataString(consulta.Split('&').First(p => p.StartsWith("head=", StringComparison.Ordinal))[5..]);
                if (AtrasarPrs > 0 && AtrasarPrs-- > 0) return Json(HttpStatusCode.OK, new JsonArray());
                return Json(HttpStatusCode.OK, new JsonArray(Prs.Where(p => $"dono:{p.Branch}" == head).Select(p => (JsonNode)PrJson(p)).ToArray()));
            }
            case ("GET", ["pulls", var n, "reviews"]):
            {
                var porPagina = int.Parse(consulta.Split('&').First(p => p.StartsWith("per_page=", StringComparison.Ordinal))[9..]);
                var pagina = int.Parse(consulta.Split('&').First(p => p.StartsWith("page=", StringComparison.Ordinal))[5..]);
                var revisoes = Revisoes.GetValueOrDefault(int.Parse(n)) ?? [];
                return Json(HttpStatusCode.OK, new JsonArray(revisoes.Skip((pagina - 1) * porPagina).Take(porPagina)
                    .Select(r => (JsonNode)r.DeepClone()).ToArray()));
            }
            case ("GET", ["pulls", var n]):
                return Prs.FirstOrDefault(p => p.Numero == int.Parse(n)) is { } pr ? Json(HttpStatusCode.OK, PrJson(pr))
                    : Json(HttpStatusCode.NotFound, new JsonObject());
            case ("POST", ["pulls"]):
            {
                var pedido = JsonNode.Parse(corpo!)!;
                var branch = pedido["head"]!.GetValue<string>();
                if (ShaDaRef(branch) is not { } head || Prs.Any(p => p.Branch == branch && p.Estado == "open"))
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["message"] = "Validation Failed" });
                var numero = 500 + Prs.Count;
                Prs.Add(new PrSimulado(numero, numero * 10L, branch, head, pedido["base"]!.GetValue<string>(), "open",
                    pedido["body"]?.GetValue<string>(), AppId));
                var aoCriar = AoCriarPr;
                AoCriarPr = null;
                aoCriar?.Invoke(Prs[^1]);
                if (AdulterarCriacaoDePr is null) return Json(HttpStatusCode.Created, PrJson(Prs[^1]));
                return AdulterarCriacaoDePr(PrJson(Prs[^1])) is { } trocada ? Json(HttpStatusCode.Created, trocada)
                    : new HttpResponseMessage(HttpStatusCode.Created);
            }
            case ("GET", ["actions", "workflows", var arquivo, "runs"]):
            {
                if (!Workflows.Contains(Uri.UnescapeDataString(arquivo))) return Json(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Not Found" });
                var sha = consulta.Split('&').First(p => p.StartsWith("head_sha=", StringComparison.Ordinal))[9..];
                AoListarExecucoes?.Invoke();
                var execucoes = AtrasarExecucoes > 0 && AtrasarExecucoes-- > 0 ? []
                    : ExecucoesDeWorkflow.Where(e => e.Workflow == Uri.UnescapeDataString(arquivo) && e.Head == sha).ToArray();
                var lista = new JsonObject
                {
                    ["total_count"] = execucoes.Length,
                    ["workflow_runs"] = new JsonArray(execucoes.Select(e => (JsonNode)new JsonObject
                    {
                        ["id"] = e.Id, ["head_sha"] = e.Head, ["head_branch"] = e.Branch, ["event"] = e.Evento, ["status"] = "queued"
                    }).ToArray())
                };
                return Json(HttpStatusCode.OK, AdulterarExecucoes?.Invoke(lista) ?? lista);
            }
            case ("POST", ["actions", "workflows", var arquivo, "dispatches"]):
            {
                var workflow = Uri.UnescapeDataString(arquivo);
                if (!Workflows.Contains(workflow)) return Json(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Not Found" });
                var referencia = JsonNode.Parse(corpo!)!["ref"]!.GetValue<string>();
                AoDisparar?.Invoke();
                if (ShaDaRef(referencia) is not { } head)
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["message"] = "No ref found" });
                ExecucoesDeWorkflow.Add(new(70000 + ExecucoesDeWorkflow.Count, workflow, head, referencia, "workflow_dispatch"));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            default:
                throw new InvalidOperationException($"Rota inesperada: {metodo} {caminho}");
        }
    }

    private List<(string Corpo, long? App)> Comentarios(int numero)
    {
        if (Issues.TryGetValue(numero, out var issue)) return issue.Comentarios;
        if (!Prs.Any(p => p.Numero == numero)) throw new InvalidOperationException($"Item inexistente {numero}");
        if (!ComentariosDePr.TryGetValue(numero, out var lista)) ComentariosDePr[numero] = lista = [];
        return lista;
    }

    public Dictionary<int, List<(string Corpo, long? App)>> ComentariosDePr { get; } = new();

    // #240 (AD-165): as revisões de cada PR, na ordem em que foram enviadas.
    public Dictionary<int, List<JsonObject>> Revisoes { get; } = new();

    // #240 (AD-165): com a opção, o head da PR aberta é o da branch no remoto, como no GitHub depois de um push na branch da PR.
    public bool HeadSegueABranch { get; set; }

    // Uma pessoa envia uma revisão na PR, no head que ela tem agora.
    public void Revisar(int pullRequest, string estado, string corpo, long autor = Autorizador)
    {
        var pr = Prs.Single(p => p.Numero == pullRequest);
        if (!Revisoes.TryGetValue(pullRequest, out var lista)) Revisoes[pullRequest] = lista = [];
        lista.Add(new JsonObject
        {
            ["id"] = 880000 + Revisoes.Values.Sum(l => l.Count),
            ["state"] = estado,
            ["user"] = new JsonObject { ["id"] = autor, ["login"] = $"conta{autor}", ["type"] = "User" },
            ["performed_via_github_app"] = null,
            ["commit_id"] = HeadDa(pr),
            ["submitted_at"] = DateTimeOffset.UtcNow.AddSeconds(1).ToString("O"),
            ["body"] = corpo
        });
    }

    public string HeadDa(PrSimulado pr) => HeadSegueABranch && pr.Estado == "open" && ShaDaRef(pr.Branch) is { } sha ? sha : pr.Head;

    private string? ShaDaRef(string branch)
    {
        if (RemotoGit is null) return Refs.GetValueOrDefault(branch);
        if (branch == "main" && Refs.TryGetValue("main", out var principal)) return principal;
        var inicio = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "--git-dir", RemotoGit, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}" }) inicio.ArgumentList.Add(a);
        using var processo = Process.Start(inicio)!;
        var saida = processo.StandardOutput.ReadToEnd().Trim();
        processo.WaitForExit();
        return processo.ExitCode == 0 ? saida : null;
    }

    private HttpResponseMessage Emitir(string corpo)
    {
        var pedido = JsonNode.Parse(corpo)!.AsObject();
        Emissoes.Add(pedido);
        var permissoes = PermissoesEmitidas?.Invoke(pedido["permissions"]!.AsObject()) ?? pedido["permissions"]!.DeepClone().AsObject();
        var token = $"ghs_tokenSimulado{Interlocked.Increment(ref tokens):D6}xxxxxxxx";
        PermissoesDoToken[token] = permissoes.ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
        return Json(HttpStatusCode.Created, new JsonObject
        {
            ["token"] = token,
            ["expires_at"] = DateTimeOffset.UtcNow.AddHours(1).ToString("O"),
            ["permissions"] = permissoes,
            ["repository_selection"] = "selected",
            ["repositories"] = new JsonArray(new JsonObject { ["id"] = IdDoRepositorio, ["full_name"] = RepositorioEmitido })
        });
    }

    private static JsonArray Labels(IssueSimulada issue) =>
        new(issue.Labels.Select(l => (JsonNode)new JsonObject { ["name"] = l, ["color"] = "fff" }).ToArray());

    private static JsonObject IssueJson(IssueSimulada issue) => new()
    {
        ["id"] = issue.Id,
        ["number"] = issue.Numero,
        ["title"] = $"Tarefa {issue.Numero}",
        ["body"] = issue.Corpo,
        ["state"] = issue.Estado,
        ["state_reason"] = issue.Estado == "closed" ? "completed" : null,
        ["labels"] = Labels(issue),
        ["user"] = new JsonObject { ["id"] = issue.Autor, ["login"] = "autor", ["type"] = "User" },
        ["updated_at"] = "2026-11-30T10:00:00Z",
        ["html_url"] = $"https://github.com/dono/app/issues/{issue.Numero}",
        ["repository_url"] = "https://api.github.com/repos/dono/app",
        ["pull_request"] = null
    };

    private JsonObject Ajustada(JsonObject comoIssue)
    {
        AjustarPrComoIssue?.Invoke(comoIssue);
        return comoIssue;
    }

    // A PR lida pela API de Issues: o GitHub declara nela a App que a criou.
    private static JsonObject PrComoIssueJson(PrSimulado pr) => new()
    {
        ["id"] = pr.Id + 1,
        ["number"] = pr.Numero,
        ["state"] = pr.Estado == "merged" ? "closed" : pr.Estado,
        ["body"] = pr.Corpo,
        ["user"] = pr.App is null
            ? new JsonObject { ["id"] = 5, ["login"] = "pessoa", ["type"] = "User" }
            : new JsonObject { ["id"] = 77, ["login"] = "dante[bot]", ["type"] = "Bot" },
        ["performed_via_github_app"] = pr.App is { } app ? new JsonObject { ["id"] = app, ["slug"] = "dante" } : null,
        ["pull_request"] = new JsonObject { ["url"] = $"https://api.github.com/repos/dono/app/pulls/{pr.Numero}" }
    };

    private JsonObject PrJson(PrSimulado pr) => new()
    {
        ["id"] = pr.Id,
        ["number"] = pr.Numero,
        ["state"] = pr.Estado == "merged" ? "closed" : pr.Estado,
        ["merged_at"] = pr.Estado == "merged" ? "2026-11-29T10:00:00Z" : null,
        ["draft"] = false,
        ["title"] = "PR",
        ["body"] = pr.Corpo,
        ["labels"] = new JsonArray(),
        ["user"] = new JsonObject { ["id"] = 77, ["login"] = "dante[bot]", ["type"] = "Bot" },
        ["updated_at"] = "2026-11-30T10:00:00Z",
        ["html_url"] = $"https://github.com/dono/app/pull/{pr.Numero}",
        ["head"] = new JsonObject
        {
            ["sha"] = HeadDa(pr), ["ref"] = pr.Branch, ["repo"] = new JsonObject { ["id"] = IdDoRepositorio, ["full_name"] = "dono/app" }
        },
        ["base"] = new JsonObject
        {
            ["sha"] = Base, ["ref"] = pr.BaseRef, ["repo"] = new JsonObject { ["id"] = IdDoRepositorio, ["full_name"] = "dono/app" }
        }
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode corpo) =>
        new(status) { Content = new StringContent(corpo.ToJsonString(), Encoding.UTF8, "application/json") };
}
