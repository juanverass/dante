using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Execucoes;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

// Cada passo da atualização de uma PR (#423, AD-134), gravado como evento AtualizacaoDaPr da execução: é o que um reinício relê
// para decidir o mesmo passo, o que conta o limite por PR e o que prova, para a publicação, que o merge foi feito, validado e
// (no conflito) revisado pelo D.A.N.T.E. Sem migration: o evento já existe, e o tipo novo é só um valor a mais.
public enum FaseDaAtualizacao
{
    // Começos de um ciclo: o desfecho da integração.
    Integrada,
    EmConflito,
    ConflitoEmMigration,
    Recusada,
    Incerta,
    // Dentro de um ciclo.
    RodadaIniciada,
    RodadaConcluida,
    Validada,
    Revisada,
    Concluida,
    ConclusaoRecusada,
    ConclusaoIncerta,
    // O dono foi chamado; fecha o ciclo e não se repete na mesma situação (head e principal).
    Parada
}

public sealed record PassoRegistradoDaAtualizacao(FaseDaAtualizacao Fase, int PullRequest)
{
    public string? Head { get; init; }
    public string? Principal { get; init; }
    public string? Arvore { get; init; }
    public string? Commit { get; init; }
    public string? Hash { get; init; }
    public SituacaoDaValidacao? Situacao { get; init; }
    public bool? Aprovada { get; init; }
    // No término de uma rodada: falso quando a sessão nem começou (sem vaga, cota, credencial), e a rodada não conta.
    public bool? Iniciada { get; init; }
    public string? Motivo { get; init; }
    public IReadOnlyList<string> Conflitos { get; init; } = [];
    public IReadOnlyList<string> Migrations { get; init; } = [];
    // Quantos conflitos o merge tem e o hash da lista inteira (ordenada): o evento guarda só os caminhos que cabem, e quem precisa
    // da lista completa a recalcula do Git e confere com estes dois. Nulos num passo sem lista.
    public int? TotalDeConflitos { get; init; }
    public string? HashDosConflitos { get; init; }
    public int? TotalDeMigrations { get; init; }
    // Quem começou a rodada (host e boot do processo): o mesmo boot ainda a executa; outro boot do mesmo host morreu (AD-28).
    public string? Origem { get; init; }
    public DateTimeOffset Quando { get; init; }

    public bool Inicio => Fase is FaseDaAtualizacao.Integrada or FaseDaAtualizacao.EmConflito or
        FaseDaAtualizacao.ConflitoEmMigration or FaseDaAtualizacao.Recusada or FaseDaAtualizacao.Incerta;
}

public static class RegistroDaAtualizacaoDaPr
{
    private const int MaximoDoMotivo = 300;

    // O evento sempre cabe no limite do registro (EventoDeOrquestracao.TamanhoMaximoDosDados), medido no JSON serializado (um
    // caminho acentuado vira várias sequências de escape). Os campos de identidade (fase, PR, SHAs, hashes, totais) vão inteiros; os
    // caminhos entram em ordem até caber, e o total e o hash da lista dizem que ela foi cortada e como recalculá-la. Nunca lança por
    // tamanho: quando chega aqui, a integração já pode ter mudado a worktree.
    public static EventoDeOrquestracao Evento(Execucao execucao, PassoRegistradoDaAtualizacao passo, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(execucao);
        ArgumentNullException.ThrowIfNull(passo);
        return EventoDeOrquestracao.DaExecucao(execucao, TipoDeEventoDeOrquestracao.AtualizacaoDaPr, Dados(passo), quando);
    }

    internal static string Dados(PassoRegistradoDaAtualizacao passo)
    {
        var dados = new JsonObject
        {
            ["fase"] = passo.Fase.ToString(),
            ["pr"] = passo.PullRequest.ToString(CultureInfo.InvariantCulture)
        };
        void Por(string nome, string? valor)
        {
            if (valor is not null) dados[nome] = valor;
        }
        Por("head", passo.Head);
        Por("principal", passo.Principal);
        Por("arvore", passo.Arvore);
        Por("commit", passo.Commit);
        Por("hash", passo.Hash);
        Por("situacao", passo.Situacao?.ToString());
        Por("aprovada", passo.Aprovada is { } aprovada ? (aprovada ? "sim" : "nao") : null);
        Por("iniciada", passo.Iniciada is { } iniciada ? (iniciada ? "sim" : "nao") : null);
        Por("origem", passo.Origem is { Length: <= 200 } origem ? origem : null);
        if (passo.Conflitos.Count > 0 || passo.TotalDeConflitos is not null)
        {
            Por("conflitos_total", (passo.TotalDeConflitos ?? passo.Conflitos.Count).ToString(CultureInfo.InvariantCulture));
            Por("conflitos_hash", passo.HashDosConflitos ?? HashDaLista(passo.Conflitos));
        }
        if (passo.Migrations.Count > 0 || passo.TotalDeMigrations is not null)
            Por("migrations_total", (passo.TotalDeMigrations ?? passo.Migrations.Count).ToString(CultureInfo.InvariantCulture));
        // Texto do D.A.N.T.E. (motivos do Git fechado e da decisão), nunca do agente; redigido e curto.
        if (ProtecaoDeSegredos.Redigir(passo.Motivo) is { Length: > 0 } motivo)
        {
            dados["motivo"] = motivo.Length <= MaximoDoMotivo ? motivo : motivo[..MaximoDoMotivo] + "…";
            // Mesmo curto, um motivo todo de escapes não pode tirar o lugar da identidade do passo.
            if (dados.ToJsonString().Length > EventoDeOrquestracao.TamanhoMaximoDosDados / 2) dados["motivo"] = Ascii(motivo);
        }
        // Migrations primeiro: são elas que explicam a parada.
        Caber(dados, "migrations", passo.Migrations);
        Caber(dados, "conflitos", passo.Conflitos);
        return dados.ToJsonString();
    }

    // Os caminhos em ordem, enquanto o JSON inteiro couber. A propriedade também custa (nome, aspas, colchetes e a vírgula que a
    // separa): ela só entra se couber com ao menos um caminho; senão, a lista fica de fora, e o total e o hash dizem que há
    // caminhos a recalcular. Nada aqui passa do limite, qualquer que seja o espaço que a lista anterior deixou.
    private static void Caber(JsonObject dados, string nome, IReadOnlyList<string> caminhos)
    {
        if (caminhos.Count == 0) return;
        var lista = new JsonArray();
        dados[nome] = lista;
        var tamanho = dados.ToJsonString().Length;
        foreach (var caminho in caminhos)
        {
            // O item serializado sozinho, com a vírgula que o separa.
            var custo = JsonValue.Create(caminho).ToJsonString().Length + (lista.Count > 0 ? 1 : 0);
            if (tamanho + custo > EventoDeOrquestracao.TamanhoMaximoDosDados) break;
            lista.Add(caminho);
            tamanho += custo;
        }
        if (lista.Count == 0) dados.Remove(nome);
    }

    private static string Ascii(string texto)
    {
        var limpo = new string(texto.Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
        return limpo.Length <= MaximoDoMotivo ? limpo : limpo[..MaximoDoMotivo];
    }

    // SHA-256 da lista ordenada (ordinal), separada por NUL: a mesma lista calculada de novo dá o mesmo hash.
    public static string HashDaLista(IEnumerable<string> caminhos)
    {
        ArgumentNullException.ThrowIfNull(caminhos);
        var texto = string.Join('\0', caminhos.Order(StringComparer.Ordinal));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(texto)));
    }

    // O que a atualização da PR espera do dono agora: o motivo da última parada, enquanto nenhum ciclo novo começou depois dela.
    // É o aviso que fica à vista na consulta da esteira, depois de a chamada que parou já ter respondido; nulo sem pendência.
    public static string? Pendencia(IReadOnlyList<PassoRegistradoDaAtualizacao> passos)
    {
        ArgumentNullException.ThrowIfNull(passos);
        return passos.LastOrDefault() is { Fase: FaseDaAtualizacao.Parada } parada ? parada.Motivo ?? "pendência" : null;
    }

    // Os passos registrados para a PR, em ordem. Um evento ilegível não conta.
    public static IReadOnlyList<PassoRegistradoDaAtualizacao> Ler(IEnumerable<EventoDeOrquestracao> eventos, int pullRequest)
    {
        ArgumentNullException.ThrowIfNull(eventos);
        var passos = new List<PassoRegistradoDaAtualizacao>();
        foreach (var evento in eventos.Where(e => e.Tipo == TipoDeEventoDeOrquestracao.AtualizacaoDaPr && e.Dados is not null)
                     .OrderBy(e => e.Sequencia))
        {
            JsonObject? dados;
            try
            {
                dados = JsonNode.Parse(evento.Dados!) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }
            string? Texto(string nome) => dados?[nome] is JsonValue valor && valor.TryGetValue<string>(out var texto) ? texto : null;
            if (dados is null || !Enum.TryParse<FaseDaAtualizacao>(Texto("fase"), out var fase) ||
                Texto("pr") != pullRequest.ToString(CultureInfo.InvariantCulture)) continue;
            passos.Add(new PassoRegistradoDaAtualizacao(fase, pullRequest)
            {
                Head = Texto("head"),
                Principal = Texto("principal"),
                Arvore = Texto("arvore"),
                Commit = Texto("commit"),
                Hash = Texto("hash"),
                Situacao = Enum.TryParse<SituacaoDaValidacao>(Texto("situacao"), out var situacao) ? situacao : null,
                Aprovada = Texto("aprovada") switch { "sim" => true, "nao" => false, _ => null },
                Iniciada = Texto("iniciada") switch { "sim" => true, "nao" => false, _ => null },
                Motivo = Texto("motivo"),
                Conflitos = Lista(dados["conflitos"]),
                Migrations = Lista(dados["migrations"]),
                TotalDeConflitos = Inteiro(Texto("conflitos_total")),
                HashDosConflitos = Texto("conflitos_hash"),
                TotalDeMigrations = Inteiro(Texto("migrations_total")),
                Origem = Texto("origem"),
                Quando = evento.OcorridoEm
            });
        }
        return passos;
    }

    private static int? Inteiro(string? texto) =>
        int.TryParse(texto, NumberStyles.None, CultureInfo.InvariantCulture, out var valor) ? valor : null;

    private static IReadOnlyList<string> Lista(JsonNode? no) => no is JsonArray lista
        ? lista.Select(i => i is JsonValue v && v.TryGetValue<string>(out var t) ? t : null).OfType<string>().ToArray()
        : [];
}

// O último ciclo de atualização da PR: do desfecho da integração até a parada (ou até agora). Commit: o merge gravado (pela
// integração sem conflito, ou pela conclusão do conflito).
public sealed record CicloDaAtualizacao(PassoRegistradoDaAtualizacao Inicio, IReadOnlyList<PassoRegistradoDaAtualizacao> Passos)
{
    public string Head => Inicio.Head!;
    public string Principal => Inicio.Principal!;
    public string? Arvore => Inicio.Arvore;
    // Os caminhos que couberam no evento; a lista completa se recalcula do Git (Completa diz se estes já são todos).
    public IReadOnlyList<string> Conflitos => Inicio.Conflitos;

    public bool ConflitosCompletos => (Inicio.TotalDeConflitos ?? Inicio.Conflitos.Count) == Inicio.Conflitos.Count;

    public int TotalDeMigrations => Inicio.TotalDeMigrations ?? Inicio.Migrations.Count;

    public bool Parado => Passos.Any(p => p.Fase == FaseDaAtualizacao.Parada);

    public string? Commit => Inicio.Fase == FaseDaAtualizacao.Integrada ? Inicio.Commit
        : Passos.LastOrDefault(p => p.Fase == FaseDaAtualizacao.Concluida)?.Commit;

    // A árvore Git do merge gravado: a da integração sem conflito, ou a que a conclusão gravou (a revisada e validada).
    public string? ArvoreDoCommit => Inicio.Fase == FaseDaAtualizacao.Integrada ? Inicio.Arvore
        : Passos.LastOrDefault(p => p.Fase == FaseDaAtualizacao.Concluida)?.Arvore;

    // A rodada começou (a única: a que caiu no meio também conta). Uma que nem chegou a abrir sessão (término com Iniciada falso)
    // não conta, e a próxima tentativa é a mesma rodada.
    public bool RodadaFeita => RodadaIniciada is not null;

    // O último começo cuja sessão não foi dada como não iniciada.
    public PassoRegistradoDaAtualizacao? RodadaIniciada
    {
        get
        {
            for (var i = Passos.Count - 1; i >= 0; i--)
            {
                if (Passos[i].Fase != FaseDaAtualizacao.RodadaIniciada) continue;
                var termino = Passos.Skip(i + 1).FirstOrDefault(p => p.Fase == FaseDaAtualizacao.RodadaConcluida);
                if (termino is not { Iniciada: false }) return Passos[i];
            }
            return null;
        }
    }

    // O término registrado da rodada que conta (com o motivo, se falhou); nulo enquanto ela corre ou se o processo morreu nela.
    public PassoRegistradoDaAtualizacao? RodadaConcluida => RodadaIniciada is { } inicio
        ? Passos.SkipWhile(p => !ReferenceEquals(p, inicio)).Skip(1).FirstOrDefault(p => p.Fase == FaseDaAtualizacao.RodadaConcluida)
        : null;

    // A rodada terminou com falha registrada: o motivo, do host.
    public string? FalhaDaRodada => RodadaConcluida is { Motivo: { } motivo } ? motivo : null;

    public PassoRegistradoDaAtualizacao? UltimaValidacao => Passos.LastOrDefault(p => p.Fase == FaseDaAtualizacao.Validada);

    public PassoRegistradoDaAtualizacao? UltimaRevisao => Passos.LastOrDefault(p => p.Fase == FaseDaAtualizacao.Revisada);

    public (EtapaDaAtualizacao Etapa, string? Motivo) Etapa()
    {
        if (Passos.LastOrDefault(p => p.Fase is FaseDaAtualizacao.Concluida or FaseDaAtualizacao.ConclusaoRecusada or
                FaseDaAtualizacao.ConclusaoIncerta) is { } conclusao)
            return conclusao.Fase switch
            {
                FaseDaAtualizacao.Concluida => (EtapaDaAtualizacao.Concluida, null),
                FaseDaAtualizacao.ConclusaoRecusada => (EtapaDaAtualizacao.Recusada, conclusao.Motivo),
                _ => (EtapaDaAtualizacao.Incerta, conclusao.Motivo)
            };
        return Inicio.Fase switch
        {
            FaseDaAtualizacao.Integrada => (EtapaDaAtualizacao.Integrada, null),
            FaseDaAtualizacao.EmConflito => (EtapaDaAtualizacao.EmConflito, null),
            FaseDaAtualizacao.ConflitoEmMigration => (EtapaDaAtualizacao.ConflitoEmMigration, null),
            FaseDaAtualizacao.Recusada => (EtapaDaAtualizacao.Recusada, Inicio.Motivo),
            _ => (EtapaDaAtualizacao.Incerta, Inicio.Motivo)
        };
    }

    // Nulo sem nenhuma integração registrada. Um começo sem head ou principal legíveis não abre ciclo.
    public static CicloDaAtualizacao? Ultimo(IReadOnlyList<PassoRegistradoDaAtualizacao> passos)
    {
        ArgumentNullException.ThrowIfNull(passos);
        var inicio = -1;
        for (var i = passos.Count - 1; i >= 0; i--)
            if (passos[i].Inicio && passos[i].Head is not null && passos[i].Principal is not null)
            {
                inicio = i;
                break;
            }
        return inicio < 0 ? null : new CicloDaAtualizacao(passos[inicio], passos.Skip(inicio + 1).ToArray());
    }

    // Todos os ciclos, cada um até o começo do seguinte.
    public static IReadOnlyList<CicloDaAtualizacao> Todos(IReadOnlyList<PassoRegistradoDaAtualizacao> passos)
    {
        ArgumentNullException.ThrowIfNull(passos);
        var ciclos = new List<CicloDaAtualizacao>();
        for (var i = 0; i < passos.Count; i++)
        {
            if (!passos[i].Inicio || passos[i].Head is null || passos[i].Principal is null) continue;
            var fim = i + 1;
            while (fim < passos.Count && !passos[fim].Inicio) fim++;
            ciclos.Add(new CicloDaAtualizacao(passos[i], passos.Skip(i + 1).Take(fim - i - 1).ToArray()));
        }
        return ciclos;
    }
}

// Merge que o D.A.N.T.E. fez na worktree e que pode ir para a branch da PR: o primeiro pai é o head publicado, o segundo a
// principal, e o conteúdo (Hash, contra o head, e Arvore, a árvore Git exata do commit) foi o validado e, se houve conflito, o
// revisado.
public sealed record MergeProvado(string Commit, string Head, string Principal, string Hash, string Arvore);

public static class ProvaDaIntegracao
{
    // Os merges provados pelos passos registrados de uma PR. Sem conflito: a integração gravou o commit com a sua árvore, e a
    // validação aprovada depois dela foi sobre esse commit e essa árvore. Com conflito: a conclusão gravou o commit com o hash e a
    // árvore que uma revisão aprovou e uma validação aprovou, ambas depois da integração e antes da conclusão. Nenhum outro
    // registro prova merge; a publicação confere a árvore do commit antes do push.
    public static IReadOnlyList<MergeProvado> Provados(IReadOnlyList<PassoRegistradoDaAtualizacao> passos)
    {
        var provados = new List<MergeProvado>();
        foreach (var ciclo in CicloDaAtualizacao.Todos(passos))
        {
            if (ciclo.Inicio is { Fase: FaseDaAtualizacao.Integrada, Commit: { } commit, Arvore: { } arvore } &&
                ciclo.Passos.LastOrDefault(p => p is { Fase: FaseDaAtualizacao.Validada, Situacao: SituacaoDaValidacao.Aprovada } &&
                                                p.Commit == commit && p.Arvore == arvore) is { Hash: { } hash })
                provados.Add(new(commit, ciclo.Head, ciclo.Principal, hash, arvore));
            else if (ciclo.Inicio.Fase == FaseDaAtualizacao.EmConflito &&
                     ciclo.Passos.Select((p, i) => (p, i)).LastOrDefault(x => x.p.Fase == FaseDaAtualizacao.Concluida) is
                         { p: { Commit: { } resolvido, Hash: { } revisado, Arvore: { } gravada } } conclusao)
            {
                var antes = ciclo.Passos.Take(conclusao.i).ToArray();
                if (antes.LastOrDefault(p => p.Fase == FaseDaAtualizacao.Revisada) is { Aprovada: true } revisao &&
                    revisao.Hash == revisado && revisao.Arvore == gravada &&
                    antes.LastOrDefault(p => p.Fase == FaseDaAtualizacao.Validada) is
                        { Situacao: SituacaoDaValidacao.Aprovada } validacao && validacao.Hash == revisado && validacao.Arvore == gravada)
                    provados.Add(new(resolvido, ciclo.Head, ciclo.Principal, revisado, gravada));
            }
        }
        return provados;
    }
}
