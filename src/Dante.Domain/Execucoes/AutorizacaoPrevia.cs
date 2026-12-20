using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dante.Domain.Comum;

namespace Dante.Domain.Execucoes;

// Proposta → Ativa | Revogada; Ativa ↔ Pausada; Ativa, Pausada → Revogada (terminal).
public enum EstadoDaAutorizacaoPrevia
{
    Proposta,
    Ativa,
    Pausada,
    Revogada
}

// Grupo que a autorização admite, preso ao hash da versão ativa quando ela foi proposta.
public sealed partial record GrupoAutorizado(string Nome, string HashDaVersao)
{
    public override string ToString() => $"{Nome}:{HashDaVersao}";

    public static GrupoAutorizado Ler(string texto) => Forma().Match(texto ?? "") is { Success: true } m
        ? new GrupoAutorizado(m.Groups[1].Value, m.Groups[2].Value)
        : throw new ArgumentException("Grupo autorizado inválido.", nameof(texto));

    [GeneratedRegex("^([a-z0-9][a-z0-9_-]{0,63}):([0-9a-f]{64})$", RegexOptions.CultureInvariant)]
    private static partial Regex Forma();
}

// Autorização prévia do dono para a esteira de um projeto (#369, AD-97). Não substitui o gateway da AD-72: cada ação continua
// tendo pedido, payload canônico com hash, conferência dos fatos e execução única. Ela responde, no lugar do dono e em nome
// dele, só à pergunta "aprova este pedido?", e só dentro do que ele confirmou por hash:
// * um repositório, a política da esteira com aquele hash e os grupos com aquelas versões;
// * uma lista fechada de ações, sempre sem merge (que não existe no catálogo);
// * no máximo N Issues (ou só as listadas), P ao mesmo tempo, até uma data.
// Mudar qualquer coisa é propor outra. O dono pausa ou revoga a qualquer momento, e o que foi aprovado por ela e ainda não
// começou deixa de executar. O conteúdo e o hash são imutáveis; o banco confere de novo (trigger).
// Pode substituir a autorização em vigor do mesmo projeto (#452, AD-143): ao confirmar, a anterior encerra e o que ela conduzia segue
// sob esta, desde que coberto por inteiro. Refazer lista as Issues que recomeçam do zero em vez de seguir.
//
// A operação permanente (#480, AD-154) é a mesma autorização sem lista, total nem prazo: vale até o dono pausar ou revogar, e a fila é
// o GitHub. Só a capacidade dela muda sem outra confirmação, porque não amplia o que os agentes podem fazer, só quantos trabalham.
public sealed partial class AutorizacaoPrevia : EntidadeBase
{
    // Decidir o artefato no gate do roteiro (AD-69) não é ação do catálogo; aqui ganha nome para ser concedido à parte.
    public const string DecidirArtefato = "dante.decidir_artefato";
    public const int MaximoDeGrupos = 4;
    public const int TetoDeIssues = 100;
    public const int TetoDeParalelismo = 16;
    public static readonly TimeSpan ValidadeMaxima = TimeSpan.FromDays(30);

    // O comentário de revisão fica de fora: leva texto livre, e quem o escreve é o dono.
    public static IReadOnlyList<string> AcoesAutorizaveis { get; } = new[]
    {
        DecidirArtefato, CatalogoDeAcoes.ReivindicarIssue.Nome, CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome,
        CatalogoDeAcoes.PublicarBranch.Nome, CatalogoDeAcoes.AbrirPullRequest.Nome, CatalogoDeAcoes.EncaminharParaRevisao.Nome,
        CatalogoDeAcoes.DispararCi.Nome, CatalogoDeAcoes.AtualizarBranch.Nome
    }.Order(StringComparer.Ordinal).ToArray();

    private readonly List<string> acoes = [];
    private readonly List<string> grupos = [];
    private readonly List<int> issues = [];
    private readonly List<int> refazer = [];

    private AutorizacaoPrevia()
    {
    }

    public AutorizacaoPrevia(string alias, string canalDoDono, long idDoDono, string hashDaPolitica,
        IEnumerable<GrupoAutorizado> grupos, IEnumerable<string> acoes, IEnumerable<int> issues, int paralelismo,
        int maximoDeIssues, DateTimeOffset criadaEm, DateTimeOffset validaAte, Guid? substitui = null, IEnumerable<int>? refazer = null)
        : this(alias, canalDoDono, idDoDono, hashDaPolitica, grupos, acoes, issues, paralelismo, maximoDeIssues, null, criadaEm, validaAte,
            substitui, refazer)
    {
    }

    // Operação permanente do projeto: demandas em andamento e sessões de agente são limites separados. Uma demanda que espera o CI ocupa
    // a primeira e nenhuma da segunda.
    public static AutorizacaoPrevia Permanente(string alias, string canalDoDono, long idDoDono, string hashDaPolitica,
        IEnumerable<GrupoAutorizado> grupos, IEnumerable<string> acoes, int demandas, int sessoes, DateTimeOffset criadaEm,
        Guid? substitui = null) =>
        new(alias, canalDoDono, idDoDono, hashDaPolitica, grupos, acoes, [], demandas, null, sessoes, criadaEm, null, substitui, null);

    private AutorizacaoPrevia(string alias, string canalDoDono, long idDoDono, string hashDaPolitica,
        IEnumerable<GrupoAutorizado> grupos, IEnumerable<string> acoes, IEnumerable<int> issues, int paralelismo,
        int? maximoDeIssues, int? sessoes, DateTimeOffset criadaEm, DateTimeOffset? validaAte, Guid? substitui, IEnumerable<int>? refazer)
    {
        if (alias is null || !AliasValido().IsMatch(alias)) throw new ArgumentException("Alias inválido na autorização.", nameof(alias));
        if (string.IsNullOrWhiteSpace(canalDoDono) || canalDoDono.Length > Execucao.TamanhoMaximoDoCanal)
            throw new ArgumentException("Canal do dono inválido.", nameof(canalDoDono));
        if (hashDaPolitica is null || !HashValido().IsMatch(hashDaPolitica))
            throw new ArgumentException("Hash da política inválido.", nameof(hashDaPolitica));
        this.grupos.AddRange((grupos ?? throw new ArgumentNullException(nameof(grupos))).Select(g => GrupoAutorizado.Ler(g.ToString()).ToString()));
        if (this.grupos.Count is 0 or > MaximoDeGrupos || this.grupos.Select(g => g.Split(':')[0]).Distinct().Count() != this.grupos.Count)
            throw new ArgumentException($"A autorização precisa de 1 a {MaximoDeGrupos} grupos distintos.", nameof(grupos));
        this.acoes.AddRange((acoes ?? throw new ArgumentNullException(nameof(acoes))).Distinct().Order(StringComparer.Ordinal));
        if (this.acoes.Count == 0 || this.acoes.Except(AcoesAutorizaveis).Any())
            throw new ArgumentException("A autorização tem ação fora da lista permitida: " + string.Join(", ", AcoesAutorizaveis) + ".",
                nameof(acoes));
        this.issues.AddRange((issues ?? throw new ArgumentNullException(nameof(issues))).Distinct().Order());
        if (maximoDeIssues is < 1 or > TetoDeIssues)
            throw new ArgumentException($"A autorização cobre de 1 a {TetoDeIssues} Issues.", nameof(maximoDeIssues));
        if (this.issues.Any(i => i < 1) || this.issues.Count > maximoDeIssues)
            throw new ArgumentException("Issues listadas inválidas ou além do máximo da autorização.", nameof(issues));
        this.refazer.AddRange((refazer ?? []).Distinct().Order());
        if (substitui == Guid.Empty) throw new ArgumentException("Autorização substituída inválida.", nameof(substitui));
        if (this.refazer.Count > 0 && substitui is null)
            throw new ArgumentException("Só uma autorização que substitui outra refaz Issues dela.", nameof(refazer));
        if (this.refazer.Any(i => i < 1) || this.refazer.Count > maximoDeIssues || (this.issues.Count > 0 && this.refazer.Except(this.issues).Any()))
            throw new ArgumentException("As Issues a refazer precisam estar entre as autorizadas.", nameof(refazer));
        Substitui = substitui;
        ConferirCapacidade(paralelismo, sessoes);
        if (validaAte <= criadaEm || validaAte - criadaEm > ValidadeMaxima)
            throw new ArgumentException($"A autorização vale no máximo {ValidadeMaxima.Days} dias.", nameof(validaAte));
        Alias = alias;
        CanalDoDono = canalDoDono;
        IdDoDono = idDoDono;
        HashDaPolitica = hashDaPolitica;
        Paralelismo = paralelismo;
        MaximoDeIssues = maximoDeIssues;
        Sessoes = sessoes;
        // O banco guarda microssegundos; o instante gravado precisa ser o do hash.
        CriadaEm = Truncar(criadaEm);
        ValidaAte = validaAte is { } prazo ? Truncar(prazo) : null;
        Conteudo = Canonico();
        Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Conteudo)));
    }

    public string Alias { get; private set; } = "";
    public string CanalDoDono { get; private set; } = "";
    public long IdDoDono { get; private set; }
    public string HashDaPolitica { get; private set; } = "";
    public IReadOnlyList<string> Grupos => grupos;
    public IReadOnlyList<string> Acoes => acoes;
    // Vazia: qualquer Issue elegível pela política, até o máximo.
    public IReadOnlyList<int> Issues => issues;
    // A autorização em vigor que esta substitui ao ser confirmada; nula na maioria.
    public Guid? Substitui { get; private set; }
    // Issues da substituída que não seguem: entram de novo na seleção, com execução e worktree novas.
    public IReadOnlyList<int> Refazer => refazer;
    // Demandas em andamento ao mesmo tempo, com ou sem agente trabalhando nelas.
    public int Paralelismo { get; private set; }
    // Nulo só na operação permanente, como o prazo.
    public int? MaximoDeIssues { get; private set; }
    // Sessões de agente que o projeto ocupa ao mesmo tempo; nulo nas autorizações com prazo, em que só as vagas da conta limitam.
    public int? Sessoes { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }
    public DateTimeOffset? ValidaAte { get; private set; }
    public bool EhPermanente => ValidaAte is null;
    public string Conteudo { get; private set; } = "";
    public string Hash { get; private set; } = "";
    public EstadoDaAutorizacaoPrevia Estado { get; private set; } = EstadoDaAutorizacaoPrevia.Proposta;
    public DateTimeOffset? ConfirmadaEm { get; private set; }
    public DateTimeOffset? EncerradaEm { get; private set; }
    public string? Motivo { get; private set; }

    public IReadOnlyList<GrupoAutorizado> GruposAutorizados => grupos.Select(GrupoAutorizado.Ler).ToArray();

    public bool Vigente(DateTimeOffset quando) => Estado == EstadoDaAutorizacaoPrevia.Ativa && !Venceu(quando);

    public bool Venceu(DateTimeOffset quando) => ValidaAte is { } prazo && quando >= prazo;

    public bool Cobre(string acao, string? alias, DateTimeOffset quando) => Vigente(quando) && alias == Alias && acoes.Contains(acao);

    public bool AdmiteIssue(int issue) => issues.Count == 0 || issues.Contains(issue);

    // O que falta nesta para uma Issue que a substituída conduzia seguir sob ela; nulo quando está toda coberta.
    public string? FaltaParaReceber(IssueDaEsteira issue, AutorizacaoPrevia anterior, GrupoAutorizado grupo)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(anterior);
        ArgumentNullException.ThrowIfNull(grupo);
        // Mudar a configuração de um projeto não espera a fila: o que está em curso termina com o grupo e a política em que nasceu, e só
        // as ações passam a ser as desta.
        if (EhPermanente) return null;
        if (!AdmiteIssue(issue.Issue)) return $"a Issue #{issue.Issue} não está na lista";
        if (HashDaPolitica != anterior.HashDaPolitica) return $"a política do projeto é outra, e a Issue #{issue.Issue} segue pela anterior";
        if (!grupos.Contains(grupo.ToString())) return $"o grupo {grupo.Nome}, na versão da Issue #{issue.Issue}, não está autorizado";
        var acao = "";
        foreach (var concedida in anterior.acoes)
            if (acao.Length == 0 && !acoes.Contains(concedida)) acao = concedida;
        return acao.Length == 0 ? null : $"a ação {acao}, concedida à Issue #{issue.Issue}, não está autorizada";
    }

    public void Confirmar(string canal, long idDoDecisor, string? hashConfirmado, DateTimeOffset quando)
    {
        Exigir(EstadoDaAutorizacaoPrevia.Ativa, EstadoDaAutorizacaoPrevia.Proposta);
        ConferirDono(canal, idDoDecisor);
        if (Venceu(quando)) throw new InvalidOperationException("A autorização proposta já venceu; proponha outra.");
        if (!PedidoDeAprovacao.ConfereHash(Hash, hashConfirmado))
            throw new InvalidOperationException("O hash confirmado não é o da autorização proposta (ao menos 12 caracteres).");
        Estado = EstadoDaAutorizacaoPrevia.Ativa;
        ConfirmadaEm = quando;
    }

    public void Pausar(string canal, long idDoDecisor, string? motivo)
    {
        Exigir(EstadoDaAutorizacaoPrevia.Pausada, EstadoDaAutorizacaoPrevia.Ativa);
        ConferirDono(canal, idDoDecisor);
        Estado = EstadoDaAutorizacaoPrevia.Pausada;
        Motivo = Execucao.TextoOpcional(motivo);
    }

    public void Retomar(string canal, long idDoDecisor, DateTimeOffset quando)
    {
        Exigir(EstadoDaAutorizacaoPrevia.Ativa, EstadoDaAutorizacaoPrevia.Pausada);
        ConferirDono(canal, idDoDecisor);
        if (Venceu(quando)) throw new InvalidOperationException("A autorização venceu; proponha outra.");
        Estado = EstadoDaAutorizacaoPrevia.Ativa;
        Motivo = null;
    }

    public void Revogar(string canal, long idDoDecisor, string? motivo, DateTimeOffset quando)
    {
        Exigir(EstadoDaAutorizacaoPrevia.Revogada, EstadoDaAutorizacaoPrevia.Proposta, EstadoDaAutorizacaoPrevia.Ativa,
            EstadoDaAutorizacaoPrevia.Pausada);
        ConferirDono(canal, idDoDecisor);
        Estado = EstadoDaAutorizacaoPrevia.Revogada;
        Motivo = Execucao.TextoOpcional(motivo);
        EncerradaEm = quando;
    }

    // Vale para os próximos despachos. Menos do que já está em curso é aceito: nada é cancelado, e nada novo começa até caber.
    public void AlterarCapacidade(string canal, long idDoDecisor, int demandas, int sessoes)
    {
        ConferirDono(canal, idDoDecisor);
        if (!EhPermanente) throw new InvalidOperationException("Só a capacidade de uma operação permanente muda sem outra autorização.");
        if (Estado is not (EstadoDaAutorizacaoPrevia.Ativa or EstadoDaAutorizacaoPrevia.Pausada))
            throw new InvalidOperationException("A operação não está em vigor.");
        ConferirCapacidade(demandas, sessoes);
        (Paralelismo, Sessoes) = (demandas, sessoes);
    }

    private static void ConferirCapacidade(int paralelismo, int? sessoes)
    {
        if (paralelismo is < 1 or > TetoDeParalelismo)
            throw new ArgumentException($"O paralelismo da autorização vai de 1 a {TetoDeParalelismo}.", nameof(paralelismo));
        if (sessoes is < 1 or > TetoDeParalelismo)
            throw new ArgumentException($"As sessões simultâneas do projeto vão de 1 a {TetoDeParalelismo}.", nameof(sessoes));
    }

    private void Exigir(EstadoDaAutorizacaoPrevia para, params EstadoDaAutorizacaoPrevia[] de)
    {
        if (!de.Contains(Estado)) throw new TransicaoInvalidaException("autorização prévia", Estado.ToString(), para.ToString());
    }

    private void ConferirDono(string canal, long id)
    {
        if (canal != CanalDoDono || id != IdDoDono) throw new InvalidOperationException("Só o dono decide a autorização prévia.");
    }

    // Chaves em ordem ordinal e instantes em UTC: o mesmo conteúdo tem sempre o mesmo texto e o mesmo hash.
    private string Canonico()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            Lista(json, "acoes", acoes);
            json.WriteString("alias", Alias);
            json.WriteString("canal", CanalDoDono);
            json.WriteString("criadaEm", Instante(CriadaEm));
            json.WriteNumber("dono", IdDoDono);
            // O formato 1 não muda: as autorizações já confirmadas continuam com o mesmo texto e o mesmo hash.
            json.WriteString("formato", EhPermanente ? "3" : Substitui is null ? "1" : "2");
            Lista(json, "grupos", grupos);
            json.WriteStartArray("issues");
            foreach (var issue in issues) json.WriteNumberValue(issue);
            json.WriteEndArray();
            if (MaximoDeIssues is { } maximo) json.WriteNumber("maximoDeIssues", maximo);
            json.WriteNumber("paralelismo", Paralelismo);
            json.WriteString("politica", HashDaPolitica);
            // Capacidade do formato 3: a da confirmação. A vigente fica nas colunas, e cada mudança, nos eventos da autorização.
            if (Sessoes is { } simultaneas) json.WriteNumber("sessoes", simultaneas);
            if (Substitui is { } anterior)
            {
                json.WriteStartArray("refazer");
                foreach (var issue in refazer) json.WriteNumberValue(issue);
                json.WriteEndArray();
                json.WriteString("substitui", anterior.ToString("D"));
            }
            if (ValidaAte is { } prazo) json.WriteString("validaAte", Instante(prazo));
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void Lista(Utf8JsonWriter json, string nome, IEnumerable<string> valores)
    {
        json.WriteStartArray(nome);
        foreach (var valor in valores) json.WriteStringValue(valor);
        json.WriteEndArray();
    }

    private static string Instante(DateTimeOffset valor) =>
        valor.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset Truncar(DateTimeOffset valor) =>
        new(valor.UtcTicks - valor.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);

    [GeneratedRegex("^@[a-z0-9_]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex AliasValido();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex HashValido();
}
