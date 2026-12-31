using System.Globalization;
using System.Text.Json;
using Dante.Application.Supervisao;

namespace Dante.Cli.Painel;

// Recusa que o Worker respondeu, com o texto dele; diferente de não haver resposta.
public sealed class RecusaDoWorkerException(string mensagem) : IOException(mensagem);

// Linhas de cada seção, montadas só com consultas da supervisão local. Campo ausente vira vazio: o painel mostra o que o Worker
// respondeu e não deduz estado.
public sealed class DadosDoPainel(Func<string[], CancellationToken, Task<RespostaDaSupervisao>> enviar)
{
    public async Task<(IReadOnlyList<LinhaDoPainel> Linhas, string Contas)> LerAsync(SecaoDoPainel secao, CancellationToken cancellationToken)
    {
        var esteira = await ConsultarAsync(cancellationToken, "esteira");
        var contas = string.Join(" · ", Lista(esteira, "contas").Select(c => $"{Texto(c, "conta")} {Texto(c, "sessoesAtivas")}/" +
            Texto(c, "sessoesSimultaneas") + (Texto(c, "saturadaAte") is { Length: > 0 } ate ? $" (limite até {Hora(ate)})" : "") +
            (Texto(c, "avisoDaCredencial") is { Length: > 0 } aviso ? $" ({aviso})" : "")));
        if (Texto(esteira, "habilitada") != "True") contas += (contas.Length == 0 ? "" : " · ") + "esteira desligada";
        return (secao switch
        {
            SecaoDoPainel.Projetos => await ProjetosAsync(esteira, cancellationToken),
            SecaoDoPainel.Grupos => Lista(await ConsultarAsync(cancellationToken, "grupos")).Select(g => new LinhaDoPainel(Texto(g, "nome"),
                [Texto(g, "nome"), Texto(g, "estado"), Texto(g, "versaoAtiva") is { Length: > 0 } ativa ? "v" + ativa : "—", "v" + Texto(g, "versaoAtual"),
                    string.Join(", ", Lista(g, "participantes").Select(p => $"{Texto(p, "papel")}={Texto(p, "handle")}" +
                        (Texto(p, "podeEscrever") == "True" ? "*" : ""))), string.Join(", ", Lista(g, "repositorios").Select(Valor))],
                g, Destaque: Texto(g, "versaoAtiva") != Texto(g, "versaoAtual"))).ToArray(),
            SecaoDoPainel.Agentes => Lista(await ConsultarAsync(cancellationToken, "agentes")).Select(a => new LinhaDoPainel(Texto(a, "handle"),
                [Texto(a, "handle"), Texto(a, "estado"), Texto(a, "driver"), Texto(a, "modelo") is { Length: > 0 } m ? m : "padrão", "v" + Texto(a, "versao"),
                    Texto(a, "podeEscrever") == "True" ? "sim" : "não", string.Join(", ", Lista(a, "capacidades").Select(Valor))], a)).ToArray(),
            SecaoDoPainel.Execucoes => await ExecucoesAsync(esteira, cancellationToken),
            _ => await AprovacoesAsync(cancellationToken)
        }, contas);
    }

    // As últimas 24 h da operação numa linha (#478, AD-153), do relatório que o Worker lê no ledger. Sem resposta ou com recusa, nada:
    // o resumo nunca derruba o painel.
    public async Task<string> ResumoAsync(CancellationToken cancellationToken)
    {
        try
        {
            var resposta = await enviar(["esteira-relatorio"], cancellationToken);
            if (resposta is not { Codigo: 0, Dados: { ValueKind: JsonValueKind.Object } r }) return "";
            var total = r.TryGetProperty("total", out var t) ? t : default;
            return Saida.RelatorioDaEsteiraTexto.Resumo(Inteiro(total, "entregues"), Inteiro(total, "paradas"), Numero(r, "ociosoComTrabalho"),
                Numero(r, "horasIndisponiveis"), Texto(r, "medidoDesde").Length > 0);
        }
        catch (Exception falha) when (falha is IOException or JsonException or InvalidOperationException or FormatException)
        {
            return "";
        }
    }

    private static int Inteiro(JsonElement dados, string campo) =>
        dados.ValueKind == JsonValueKind.Object && dados.TryGetProperty(campo, out var v) && v.TryGetInt32(out var n) ? n : 0;

    private static double Numero(JsonElement dados, string campo) =>
        dados.ValueKind == JsonValueKind.Object && dados.TryGetProperty(campo, out var v) && v.TryGetDouble(out var n) ? n : 0;

    private async Task<IReadOnlyList<LinhaDoPainel>> ProjetosAsync(JsonElement esteira, CancellationToken cancellationToken)
    {
        var autorizacoes = Lista(esteira, "autorizacoes").ToDictionary(a => Texto(a, "alias"));
        var selecoes = Lista(esteira, "projetos").ToDictionary(p => Texto(p, "alias"), p => Texto(p, "motivo"));
        var linhas = new List<LinhaDoPainel>();
        foreach (var projeto in Lista(await ConsultarAsync(cancellationToken, "projetos")))
        {
            var alias = Texto(projeto, "alias");
            if (!autorizacoes.TryGetValue(alias, out var a))
            {
                var falta = Texto(projeto, "politicaIndisponivel") is { Length: > 0 } p ? p
                    : Texto(projeto, "validacao") == "True" ? "pronto para autorizar" : "sem validação de build e testes";
                linhas.Add(new(alias, [alias, "—", "", "", "", falta], projeto));
                continue;
            }
            var issues = Lista(a, "issuesAssumidas").ToArray();
            var paradas = issues.Where(EsperaVoce).ToArray();
            linhas.Add(new(alias, [alias, Texto(a, "estado"), $"{issues.Count(i => Texto(i, "estado") == "EmAndamento")}/{Texto(a, "paralelismo")}",
                Texto(a, "maximoDeIssues") is { Length: > 0 } maximo ? $"{issues.Length}/{maximo}" : "sem limite",
                Texto(a, "validaAte") is { Length: > 0 } prazo ? Dia(prazo) : "permanente",
                Situacao(paradas, selecoes.GetValueOrDefault(alias, ""))], a, Destaque: paradas.Length > 0));
        }
        return linhas;
    }

    private static bool EsperaVoce(JsonElement issue) => Texto(issue, "estado") == "AguardandoPessoa" || PendenciaDaPr(issue) is not null;

    private static string Motivo(JsonElement issue) =>
        PendenciaDaPr(issue) is { } pendencia ? $"atualização da PR: {pendencia}" : Texto(issue, "motivo");

    private static string? PendenciaDaPr(JsonElement issue) => Texto(issue, "pendenciaDaPr") is { Length: > 0 } pendencia ? pendencia : null;

    // Uma Issue parada não para as outras: a situação do projeto continua à vista. O motivo de cada parada está em Execuções.
    private static string Situacao(IReadOnlyCollection<JsonElement> paradas, string selecao)
    {
        if (paradas.Count == 0) return selecao;
        var esperam = $"{(paradas.Count == 1 ? "1 espera" : $"{paradas.Count} esperam")} você: {string.Join(", ", paradas.Select(i => "#" + Texto(i, "issue")))}";
        return selecao.Length == 0 ? esperam : $"{esperam} · {selecao}";
    }

    private async Task<IReadOnlyList<LinhaDoPainel>> ExecucoesAsync(JsonElement esteira, CancellationToken cancellationToken)
    {
        var daEsteira = Lista(esteira, "autorizacoes").SelectMany(a => Lista(a, "emRevisaoHerdadas").Concat(Lista(a, "issuesAssumidas"))
                .Select(i => (Alias: Texto(a, "alias"), Issue: i)))
            .Where(p => Texto(p.Issue, "execucao").Length > 0).GroupBy(p => Texto(p.Issue, "execucao")).ToDictionary(g => g.Key, g => g.Last());
        var linhas = new List<LinhaDoPainel>();
        foreach (var e in Lista(await ConsultarAsync(cancellationToken, "execucoes")))
        {
            var codigo = Texto(e, "codigo");
            var assumida = daEsteira.TryGetValue(codigo, out var par);
            var parada = assumida && EsperaVoce(par.Issue);
            linhas.Add(new(codigo, [codigo, Texto(e, "estado"), assumida ? $"{par.Alias}#{Texto(par.Issue, "issue")}" : "",
                Texto(e, "etapaAtual") is { Length: > 0 } etapa ? $"{etapa}/{Texto(e, "totalDeEtapas")}" : "",
                assumida && Texto(par.Issue, "pullRequest") is { Length: > 0 } pr ? "#" + pr : "",
                assumida ? Andamento(par.Issue, parada) : Texto(e, "espera")], e, parada));
        }
        // Issues da esteira cuja execução já terminou (PR aberta, encaminhada ou esperando você) não aparecem entre as ativas. A entregue
        // aparece enquanto o host lê o CI da PR dela (#497, AD-163): o sinal só informa, a revisão e o merge são seus. A entregue cuja
        // atualização parou (#423, AD-134) também espera você, com o motivo da parada.
        foreach (var (codigo, par) in daEsteira.Where(p => linhas.All(l => l.Chave != p.Key) &&
                     (Texto(p.Value.Issue, "estado") is "EmAndamento" or "AguardandoPessoa" || PendenciaDaPr(p.Value.Issue) is not null ||
                      (Texto(p.Value.Issue, "estado") == "Entregue" && SinalDoCi(p.Value.Issue).Length > 0))))
        {
            var parada = EsperaVoce(par.Issue);
            linhas.Add(new(codigo, [codigo, Texto(par.Issue, "estadoDaExecucao"), $"{par.Alias}#{Texto(par.Issue, "issue")}", "",
                Texto(par.Issue, "pullRequest") is { Length: > 0 } pr ? "#" + pr : "", Andamento(par.Issue, parada)],
                par.Issue, parada));
        }
        return linhas;
    }

    // O motivo da Issue e, quando lido, o sinal do CI da PR dela.
    internal static string Andamento(JsonElement issue, bool parada)
    {
        var motivo = Texto(issue, "estado") == "Entregue" && PendenciaDaPr(issue) is null ? "em revisão humana"
            : (parada ? "espera você: " : "") + Motivo(issue);
        return SinalDoCi(issue) is { Length: > 0 } ci ? (motivo.Length == 0 ? ci : $"{motivo} · {ci}") : motivo;
    }

    private static string SinalDoCi(JsonElement issue) =>
        issue.ValueKind == JsonValueKind.Object && issue.TryGetProperty("ci", out var ci) ? Texto(ci, "descricao") : "";

    private async Task<IReadOnlyList<LinhaDoPainel>> AprovacoesAsync(CancellationToken cancellationToken)
    {
        var linhas = new List<LinhaDoPainel>();
        foreach (var e in Lista(await ConsultarAsync(cancellationToken, "execucoes")).Where(e => Texto(e, "estado") == "AguardandoAprovacao"))
        {
            var codigo = Texto(e, "codigo");
            var estado = await ConsultarAsync(cancellationToken, "estado", codigo);
            if (!estado.TryGetProperty("pedidoPendente", out var pedido) || pedido.ValueKind != JsonValueKind.Object) continue;
            linhas.Add(new("resultado:" + codigo, ["Resultado", codigo, "Decidir o resultado revisado", Texto(estado, "aliasDoRepositorio"),
                Curto(Texto(pedido, "hashDoArtefato"))], estado, true));
        }
        foreach (var a in Lista(await ConsultarAsync(cancellationToken, "acoes")).Where(a => Texto(a, "estado") is "Pendente" or "Aprovada"))
            linhas.Add(new("acao:" + Texto(a, "id"), [Texto(a, "estado") == "Pendente" ? "Ação" : "Executar", Texto(a, "codigoDaExecucao"),
                Texto(a, "descricao"), Texto(a, "alvo"), Curto(Texto(a, "hash"))], a, true));
        return linhas;
    }

    private async Task<JsonElement> ConsultarAsync(CancellationToken cancellationToken, params string[] comando)
    {
        var resposta = await enviar(comando, cancellationToken);
        return resposta.Codigo == 0 && resposta.Dados is { } dados ? dados
            : throw new RecusaDoWorkerException(resposta.Erro ?? "O Worker recusou a consulta.");
    }

    internal static IEnumerable<JsonElement> Lista(JsonElement dados, string? campo = null)
    {
        if (campo is not null && (dados.ValueKind != JsonValueKind.Object || !dados.TryGetProperty(campo, out dados))) return [];
        return dados.ValueKind == JsonValueKind.Array ? dados.EnumerateArray() : [];
    }

    internal static string Texto(JsonElement dados, string campo) =>
        dados.ValueKind == JsonValueKind.Object && dados.TryGetProperty(campo, out var valor) ? Valor(valor) : "";

    private static string Valor(JsonElement valor) => valor.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : valor.ToString();

    private static string Curto(string hash) => hash.Length > 12 ? hash[..12] : hash;

    private static string Dia(string instante) => Instante(instante, "dd/MM HH:mm");
    private static string Hora(string instante) => Instante(instante, "HH:mm");

    private static string Instante(string texto, string formato) =>
        DateTimeOffset.TryParse(texto, CultureInfo.InvariantCulture, DateTimeStyles.None, out var em)
            ? em.ToLocalTime().ToString(formato, CultureInfo.InvariantCulture) : "";
}
