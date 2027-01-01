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

// Quem pede e onde, lido do ledger para a autorização por projeto (#419, AD-112), nunca dito pelo agente: o projeto da demanda da
// execução, o agente solicitante na versão do pedido e a equipe da execução raiz na versão congelada nela. Nulos quando não há.
// SolicitanteNaEquipe: o agente solicitante é participante daquela versão da equipe. Sem isso, a equipe não o cobre.
public sealed record FatosDoPedido(Guid? IdProjeto, GrupoAutorizado? Agente, GrupoAutorizado? Equipe, bool SolicitanteNaEquipe = false);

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
//
// A autorização por projeto (#419, AD-112) é a mesma entidade num formato novo ("4" no conteúdo): o alvo é um projeto operacional, sem
// repositório nem política da esteira; quem pede é um agente, admitido pela equipe da execução ou por ele mesmo, sempre preso ao hash da
// versão; as ações são do catálogo sem repositório alvo; o limite é de usos (aprovações dadas) no total e nas últimas 24 horas, com
// prazo de até 30 dias. Ação de texto livre só é aprovada quando o texto é o de um modelo cujo hash está no conteúdo.
// A escrita em planilha (#430, AD-130) ainda pode ficar presa a limites de planilha, intervalo e quantidade de células, só no conteúdo.
public sealed partial class AutorizacaoPrevia : EntidadeBase
{
    // Decidir o artefato no gate do roteiro (AD-69) não é ação do catálogo; aqui ganha nome para ser concedido à parte.
    public const string DecidirArtefato = "dante.decidir_artefato";
    public const int MaximoDeGrupos = 4;
    public const int TetoDeIssues = 100;
    public const int TetoDeParalelismo = 16;
    public static readonly TimeSpan ValidadeMaxima = TimeSpan.FromDays(30);
    public const int MaximoDeAgentes = 16;
    public const int MaximoDeModelos = 20;
    public const int TetoDeUsos = 10_000;
    // Janela do limite diário: as últimas 24 horas, sem depender de fuso nem de virada de dia.
    public static readonly TimeSpan JanelaDoLimiteDiario = TimeSpan.FromHours(24);
    // Parâmetro que leva o hash do modelo de uma ação de texto livre.
    public const string ParametroDoModelo = "modelo_hash";
    public const string FormatoPorProjeto = "4";

    // O comentário de revisão fica de fora: leva texto livre, e quem o escreve é o dono.
    public static IReadOnlyList<string> AcoesAutorizaveis { get; } = new[]
    {
        DecidirArtefato, CatalogoDeAcoes.ReivindicarIssue.Nome, CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome,
        CatalogoDeAcoes.PublicarBranch.Nome, CatalogoDeAcoes.AbrirPullRequest.Nome, CatalogoDeAcoes.EncaminharParaRevisao.Nome,
        CatalogoDeAcoes.DispararCi.Nome, CatalogoDeAcoes.AtualizarBranch.Nome
    }.Order(StringComparer.Ordinal).ToArray();

    // Formato por projeto: as ações protegidas do catálogo sem repositório alvo. As do provedor de código seguem a esteira, presas a uma
    // Issue; ação de texto longo só entra se o payload diz o modelo de onde o texto veio. Os textos de dentro de um JSON são conferidos um
    // a um contra os modelos aprovados.
    public static IReadOnlyList<string> AcoesAutorizaveisPorProjeto { get; } = CatalogoDeAcoes.Protegidas
        .Where(a => !a.ExigeRepositorio && (!ExigeModeloDeclarado(a) || a.Parametros.Any(p => p.Nome == ParametroDoModelo)))
        .Select(a => a.Nome).Order(StringComparer.Ordinal).ToArray();

    private readonly List<string> acoes = [];
    private readonly List<string> agentes = [];
    private readonly List<string> modelos = [];
    private readonly List<string> grupos = [];
    private readonly List<int> issues = [];
    private readonly List<int> refazer = [];
    // Lidos do conteúdo canônico (a única fonte deles: não há coluna), uma vez por instância.
    private IReadOnlyList<LimiteDePlanilha>? planilhas;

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

    // Autorização por projeto (#419, AD-112): equipes e agentes com o hash da versão, ações sem repositório, modelos aprovados das de texto
    // livre, usos no total e por dia e um prazo de até 30 dias. O que não está aqui fica pendente para o dono.
    // Limites de planilha (#430, AD-130): só com planilha.escrever; com eles, a escrita só é aprovada dentro de um deles.
    public static AutorizacaoPrevia DoProjeto(Guid idProjeto, string canalDoDono, long idDoDono, IEnumerable<GrupoAutorizado> equipes,
        IEnumerable<GrupoAutorizado> agentes, IEnumerable<string> acoes, IEnumerable<string>? modelos, int maximoDeUsos,
        int maximoDeUsosPorDia, DateTimeOffset criadaEm, DateTimeOffset validaAte, IEnumerable<LimiteDePlanilha>? planilhas = null)
    {
        if (idProjeto == Guid.Empty) throw new ArgumentException("Projeto inválido na autorização.", nameof(idProjeto));
        if (string.IsNullOrWhiteSpace(canalDoDono) || canalDoDono.Length > Execucao.TamanhoMaximoDoCanal)
            throw new ArgumentException("Canal do dono inválido.", nameof(canalDoDono));
        var autorizacao = new AutorizacaoPrevia { IdProjeto = idProjeto, CanalDoDono = canalDoDono, IdDoDono = idDoDono };
        autorizacao.grupos.AddRange(Participantes(equipes, nameof(equipes)));
        autorizacao.agentes.AddRange(Participantes(agentes, nameof(agentes)));
        if (autorizacao.grupos.Count > MaximoDeGrupos || autorizacao.agentes.Count > MaximoDeAgentes ||
            autorizacao.grupos.Count + autorizacao.agentes.Count == 0)
            throw new ArgumentException($"A autorização do projeto admite de 1 a {MaximoDeGrupos} equipes e até {MaximoDeAgentes} agentes, " +
                "ao menos um dos dois.", nameof(equipes));
        autorizacao.acoes.AddRange((acoes ?? throw new ArgumentNullException(nameof(acoes))).Distinct().Order(StringComparer.Ordinal));
        if (autorizacao.acoes.Count == 0 || autorizacao.acoes.Except(AcoesAutorizaveisPorProjeto).Any())
            throw new ArgumentException("A autorização do projeto tem ação fora da lista permitida: " +
                string.Join(", ", AcoesAutorizaveisPorProjeto) + ".", nameof(acoes));
        autorizacao.modelos.AddRange((modelos ?? []).Distinct().Order(StringComparer.Ordinal));
        if (autorizacao.modelos.Count > MaximoDeModelos || autorizacao.modelos.Any(m => m is null || !HashValido().IsMatch(m)))
            throw new ArgumentException($"Os modelos aprovados são até {MaximoDeModelos} hashes SHA-256.", nameof(modelos));
        // Texto longo exige modelo; JSON admite modelos para os textos de dentro dele, e sem eles só aprova JSON sem texto.
        var definicoes = autorizacao.acoes.Select(a => CatalogoDeAcoes.Obter(a)!).ToArray();
        if ((definicoes.Any(ExigeModeloDeclarado) && autorizacao.modelos.Count == 0) ||
            (!definicoes.Any(TextoLivre) && autorizacao.modelos.Count > 0))
            throw new ArgumentException("Ação de texto longo exige ao menos um modelo aprovado, e só ação de texto livre leva modelos.",
                nameof(modelos));
        if (maximoDeUsos is < 1 or > TetoDeUsos)
            throw new ArgumentException($"O máximo de usos vai de 1 a {TetoDeUsos}.", nameof(maximoDeUsos));
        if (maximoDeUsosPorDia < 1 || maximoDeUsosPorDia > maximoDeUsos)
            throw new ArgumentException("O máximo de usos por dia vai de 1 ao máximo total.", nameof(maximoDeUsosPorDia));
        if (validaAte <= criadaEm || validaAte - criadaEm > ValidadeMaxima)
            throw new ArgumentException($"A autorização vale no máximo {ValidadeMaxima.Days} dias.", nameof(validaAte));
        var limites = (planilhas ?? []).Select(l => l ?? throw new ArgumentNullException(nameof(planilhas)))
            .OrderBy(l => l.Alias, StringComparer.Ordinal).ThenBy(l => l.Intervalo, StringComparer.Ordinal).ToArray();
        if (limites.Length > LimiteDePlanilha.MaximoPorAutorizacao ||
            limites.Select(l => (l.Alias, l.Intervalo)).Distinct().Count() != limites.Length)
            throw new ArgumentException($"Até {LimiteDePlanilha.MaximoPorAutorizacao} limites de planilha, sem repetir planilha e intervalo.",
                nameof(planilhas));
        if (limites.GroupBy(l => l.Alias, StringComparer.Ordinal).Any(g => g.Select(l => l.IdDaPlanilha).Distinct(StringComparer.Ordinal).Count() > 1))
            throw new ArgumentException("Um alias de planilha nos limites é sempre a mesma planilha (o mesmo ID).", nameof(planilhas));
        if (limites.Length > 0 && !autorizacao.acoes.Contains(CatalogoDeAcoes.EscreverPlanilha.Nome))
            throw new ArgumentException("Limites de planilha só valem com a ação planilha.escrever.", nameof(planilhas));
        autorizacao.planilhas = limites;
        autorizacao.MaximoDeUsos = maximoDeUsos;
        autorizacao.MaximoDeUsosPorDia = maximoDeUsosPorDia;
        autorizacao.CriadaEm = Truncar(criadaEm);
        autorizacao.ValidaAte = Truncar(validaAte);
        autorizacao.Conteudo = autorizacao.Canonico();
        autorizacao.Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(autorizacao.Conteudo)));
        return autorizacao;
    }

    private static IEnumerable<string> Participantes(IEnumerable<GrupoAutorizado> participantes, string parametro)
    {
        var lista = (participantes ?? throw new ArgumentNullException(parametro)).Select(p => GrupoAutorizado.Ler(p.ToString()).ToString())
            .Order(StringComparer.Ordinal).ToArray();
        if (lista.Select(p => p.Split(':')[0]).Distinct().Count() != lista.Length)
            throw new ArgumentException("Cada equipe ou agente entra uma vez, numa versão.", parametro);
        return lista;
    }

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

    // Nulos só na autorização por projeto, que não tem repositório, política da esteira nem paralelismo.
    public string? Alias { get; private set; }
    public string CanalDoDono { get; private set; } = "";
    public long IdDoDono { get; private set; }
    public string? HashDaPolitica { get; private set; }
    // Na autorização por projeto, as equipes admitidas; nas outras, os grupos da esteira.
    public IReadOnlyList<string> Grupos => grupos;
    // Formato por projeto (#419, AD-112): o projeto operacional, os agentes admitidos por si mesmos ("handle:hash"), os modelos aprovados
    // das ações de texto livre e os limites de uso. Vazios ou nulos nos outros formatos.
    public Guid? IdProjeto { get; private set; }
    public IReadOnlyList<string> Agentes => agentes;
    public IReadOnlyList<string> Modelos => modelos;
    public int? MaximoDeUsos { get; private set; }
    public int? MaximoDeUsosPorDia { get; private set; }
    // Limites de planilha, intervalo e células da escrita em planilha (#430, AD-130); vazio quando não há. Vêm do conteúdo canônico, preso
    // ao hash e imutável no banco: não têm coluna, e uma autorização gravada sem eles continua sem eles.
    public IReadOnlyList<LimiteDePlanilha> Planilhas => planilhas ??= LerPlanilhas(Conteudo);
    public bool PorProjeto => IdProjeto is not null;
    public IReadOnlyList<string> Acoes => acoes;
    // Vazia: qualquer Issue elegível pela política, até o máximo.
    public IReadOnlyList<int> Issues => issues;
    // A autorização em vigor que esta substitui ao ser confirmada; nula na maioria.
    public Guid? Substitui { get; private set; }
    // Issues da substituída que não seguem: entram de novo na seleção, com execução e worktree novas.
    public IReadOnlyList<int> Refazer => refazer;
    // Demandas em andamento ao mesmo tempo, com ou sem agente trabalhando nelas. Nulo só na autorização por projeto.
    public int? Paralelismo { get; private set; }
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

    // Na autorização por projeto, a vigência vai da criação ao vencimento, e o uso só depois da confirmação: criação ≤ confirmação ≤ uso
    // < vencimento. Sem isso, confirmar ou usar antes da criação estenderia a cobertura além do prazo máximo.
    public bool Vigente(DateTimeOffset quando) =>
        Estado == EstadoDaAutorizacaoPrevia.Ativa && !Venceu(quando) && !AntesDoInicio(quando) &&
        (!PorProjeto || (ConfirmadaEm is { } confirmada && quando >= confirmada));

    public bool AntesDoInicio(DateTimeOffset quando) => PorProjeto && quando < CriadaEm;

    public bool Venceu(DateTimeOffset quando) => ValidaAte is { } prazo && quando >= prazo;

    // Na autorização por projeto, o alvo é sempre nulo: as ações dela não têm repositório.
    public bool Cobre(string acao, string? alias, DateTimeOffset quando) => Vigente(quando) && alias == Alias && acoes.Contains(acao);

    // Texto livre é o que o agente escreve: um parâmetro de texto longo ou qualquer texto de dentro de um JSON, valor ou chave, em qualquer
    // nível. Número, booleano e nulo não levam texto.
    public static bool TextoLivre(DefinicaoDeAcao acao) =>
        acao.Parametros.Any(p => p.Tipo is TipoDeParametroDaAcao.TextoLongo or TipoDeParametroDaAcao.Json);

    public static bool ExigeModeloDeclarado(DefinicaoDeAcao acao) => acao.Parametros.Any(p => p.Tipo == TipoDeParametroDaAcao.TextoLongo);

    public static IReadOnlyList<string> ParametrosDeTextoLivre(DefinicaoDeAcao acao) =>
        acao.Parametros.Where(p => p.Tipo == TipoDeParametroDaAcao.TextoLongo).Select(p => p.Nome).Order(StringComparer.Ordinal).ToArray();

    public static IReadOnlyList<string> ParametrosJson(DefinicaoDeAcao acao) =>
        acao.Parametros.Where(p => p.Tipo == TipoDeParametroDaAcao.Json).Select(p => p.Nome).Order(StringComparer.Ordinal).ToArray();

    // Hash de um modelo aprovado: o SHA-256 dos bytes UTF-8 do texto exato, na forma canônica do payload (NFC, \n, sem pontas). O hash
    // declarado no pedido não prova nada sozinho; a prova é o próprio texto ter esse hash.
    public static string HashDoModelo(string texto) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(texto ?? throw new ArgumentNullException(nameof(texto)))));

    // Cada parâmetro de texto livre do pedido é, byte a byte, o texto do modelo declarado, e esse modelo está no conteúdo confirmado. Trocar
    // o texto mantendo um hash permitido não passa; o banco confere o mesmo (trigger).
    // Num JSON, cada texto (valor ou chave, isolado ou aninhado) precisa ser, byte a byte, um modelo aprovado: sem modelo para ele, o
    // pedido fica com o dono.
    private bool TextoDeModeloAprovado(DefinicaoDeAcao acao, string payload)
    {
        if (ExigeModeloDeclarado(acao))
        {
            if (PayloadDaAcao.Parametro(payload, ParametroDoModelo) is not { } modelo || !modelos.Contains(modelo)) return false;
            foreach (var nome in ParametrosDeTextoLivre(acao))
                if (PayloadDaAcao.Parametro(payload, nome) is not { } texto || HashDoModelo(texto) != modelo) return false;
        }
        foreach (var nome in ParametrosJson(acao))
        {
            if (PayloadDaAcao.Parametro(payload, nome) is not { } json) return false;
            try
            {
                using var documento = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = InspecaoDeCredenciais.ProfundidadeMaxima });
                if (!TextosAprovados(documento.RootElement)) return false;
            }
            catch (JsonException)
            {
                return false;
            }
        }
        return true;
    }

    private bool TextosAprovados(JsonElement elemento)
    {
        switch (elemento.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var propriedade in elemento.EnumerateObject())
                    if (!modelos.Contains(HashDoModelo(propriedade.Name)) || !TextosAprovados(propriedade.Value)) return false;
                return true;
            case JsonValueKind.Array:
                foreach (var item in elemento.EnumerateArray())
                    if (!TextosAprovados(item)) return false;
                return true;
            case JsonValueKind.String:
                return modelos.Contains(HashDoModelo(elemento.GetString()!));
            default:
                return true;
        }
    }

    // O que impede esta autorização por projeto de aprovar o pedido agora; nulo quando ela o cobre por inteiro. Os fatos vêm do ledger, e
    // os usos, contados com esta linha travada. Fora daqui, o pedido fica pendente para o dono.
    public string? FaltaParaAprovar(AprovacaoDeAcao pedido, FatosDoPedido fatos, int usos, int usosNaJanela, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(pedido);
        ArgumentNullException.ThrowIfNull(fatos);
        if (!PorProjeto) return "a autorização não é de um projeto operacional";
        if (pedido.CanalDoDono != CanalDoDono || pedido.IdDoDono != IdDoDono) return "o pedido é de outro dono";
        if (!Vigente(quando)) return "a autorização não está em vigor";
        if (fatos.IdProjeto != IdProjeto) return "a execução não é de uma demanda deste projeto";
        if (!Cobre(pedido.Acao, pedido.Alvo, quando)) return $"a ação {pedido.Acao} não está autorizada";
        if (pedido.IdVersaoDoSolicitante is null) return "o pedido não é de um agente";
        // O solicitante é sempre o agente do ledger, na versão do pedido. A equipe só o cobre se ele participa da versão dela congelada na
        // execução raiz: outro agente na mesma execução não herda a cobertura.
        if (fatos.Agente is not { } agente || agente.HashDaVersao != pedido.HashDaVersaoDoSolicitante ||
            (!agentes.Contains(agente.ToString()) &&
             !(fatos.SolicitanteNaEquipe && fatos.Equipe is { } equipe && grupos.Contains(equipe.ToString()))))
            return "a equipe ou o agente, nesta versão, não está autorizado";
        if (CatalogoDeAcoes.Obter(pedido.Acao) is { } definicao && TextoLivre(definicao) && !TextoDeModeloAprovado(definicao, pedido.Payload))
            return "o texto não é o de um modelo aprovado";
        if (pedido.Acao == CatalogoDeAcoes.EscreverPlanilha.Nome && Planilhas.Count > 0 && !DentroDosLimites(pedido.Payload, null))
            return "a planilha, o intervalo ou a quantidade de células não está nos limites da autorização";
        if (usos >= MaximoDeUsos) return $"a autorização já foi usada {usos} vez(es), o máximo dela";
        if (usosNaJanela >= MaximoDeUsosPorDia) return $"a autorização já foi usada {usosNaJanela} vez(es) nas últimas 24 horas, o máximo por dia";
        return null;
    }

    // Cobertura explícita da escrita em planilha (#430, AD-130): a autorização declara limites e a escrita cabe num deles. É o que a execução
    // automática exige para deixar a autorização responder e para executar o que ela aprovou; sem limites, o pedido fica com o dono. Não muda
    // FaltaParaAprovar: sem limites, a autorização continua cobrindo planilha.escrever como na #419 (AD-112).
    // A planilha é a do ID estável que o pedido viu (o do instantâneo), e precisa ser a do limite: o payload só carrega o alias, e o alias
    // removido e reutilizado para outra planilha não herda o limite da anterior.
    public bool CobreEscritaEmPlanilha(string payload, string idDaPlanilha)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrEmpty(idDaPlanilha);
        return Planilhas.Count > 0 && DentroDosLimites(payload, idDaPlanilha);
    }

    // A escrita cabe num limite: a planilha e o intervalo pedidos, e os valores formam exatamente o retângulo do intervalo (tantas linhas
    // quanto as dele, cada uma com a largura dele). Valores em outra forma não cabem em nenhum limite. Sem o ID (a regra do domínio, que só
    // tem o payload), confere o alias; com ele, também o ID do limite.
    private bool DentroDosLimites(string payload, string? idDaPlanilha)
    {
        var alias = PayloadDaAcao.Parametro(payload, "alias");
        var intervalo = PayloadDaAcao.Parametro(payload, "intervalo");
        if (LimiteDePlanilha.DimensoesDoIntervalo(intervalo) is not { } dimensoes ||
            !FormaORetangulo(PayloadDaAcao.Parametro(payload, "valores"), dimensoes.Linhas, dimensoes.Colunas))
            return false;
        foreach (var limite in Planilhas)
            if (idDaPlanilha is null ? limite.CobrePeloAlias(alias, intervalo) : limite.Cobre(alias, idDaPlanilha, intervalo)) return true;
        return false;
    }

    private static bool FormaORetangulo(string? valores, long linhas, long colunas)
    {
        if (valores is null) return false;
        try
        {
            using var documento = JsonDocument.Parse(valores, new JsonDocumentOptions { MaxDepth = InspecaoDeCredenciais.ProfundidadeMaxima });
            if (documento.RootElement.ValueKind != JsonValueKind.Array || documento.RootElement.GetArrayLength() != linhas) return false;
            foreach (var linha in documento.RootElement.EnumerateArray())
                if (linha.ValueKind != JsonValueKind.Array || linha.GetArrayLength() != colunas) return false;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IReadOnlyList<LimiteDePlanilha> LerPlanilhas(string conteudo)
    {
        if (string.IsNullOrEmpty(conteudo)) return [];
        using var documento = JsonDocument.Parse(conteudo);
        if (!documento.RootElement.TryGetProperty("planilhas", out var lista)) return [];
        return lista.EnumerateArray().Select(l => new LimiteDePlanilha(l.GetProperty("alias").GetString()!,
            l.GetProperty("idDaPlanilha").GetString()!, l.GetProperty("intervalo").GetString()!, l.GetProperty("maximoDeCelulas").GetInt32())).ToArray();
    }

    public bool AdmiteIssue(int issue) => issues.Count == 0 || issues.Contains(issue);

    // O que falta nesta para uma Issue que a substituída conduzia seguir sob ela; nulo quando está toda coberta.
    public string? FaltaParaReceber(IssueDaEsteira issue, AutorizacaoPrevia anterior, GrupoAutorizado grupo)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(anterior);
        ArgumentNullException.ThrowIfNull(grupo);
        // Mudar a configuração de um projeto não espera a fila: o que está em curso termina com o grupo e a política em que nasceu, e só
        // as ações passam a ser as desta.
        if (PorProjeto || anterior.PorProjeto) return "a autorização por projeto não conduz Issues da esteira";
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
        if (AntesDoInicio(quando)) throw new InvalidOperationException("A autorização proposta ainda não começou a valer.");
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
        if (AntesDoInicio(quando) || (PorProjeto && quando < ConfirmadaEm))
            throw new InvalidOperationException("A autorização ainda não começou a valer.");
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
            if (IdProjeto is { } projeto) CanonicoDoProjeto(json, projeto);
            else CanonicoDoRepositorio(json);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private void CanonicoDoRepositorio(Utf8JsonWriter json)
    {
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
        json.WriteNumber("paralelismo", Paralelismo!.Value);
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
    }

    // Formato 4 (#419, AD-112): os números 2 e 3 já eram da troca e da operação permanente.
    private void CanonicoDoProjeto(Utf8JsonWriter json, Guid projeto)
    {
        Lista(json, "acoes", acoes);
        Lista(json, "agentes", agentes);
        json.WriteString("canal", CanalDoDono);
        json.WriteString("criadaEm", Instante(CriadaEm));
        json.WriteNumber("dono", IdDoDono);
        json.WriteString("formato", FormatoPorProjeto);
        Lista(json, "grupos", grupos);
        json.WriteNumber("maximoDeUsos", MaximoDeUsos!.Value);
        json.WriteNumber("maximoDeUsosPorDia", MaximoDeUsosPorDia!.Value);
        Lista(json, "modelos", modelos);
        // Sem limites de planilha, a chave não existe: o conteúdo e o hash das autorizações sem eles não mudam.
        if (Planilhas.Count > 0)
        {
            json.WriteStartArray("planilhas");
            foreach (var limite in Planilhas)
            {
                json.WriteStartObject();
                json.WriteString("alias", limite.Alias);
                json.WriteString("idDaPlanilha", limite.IdDaPlanilha);
                json.WriteString("intervalo", limite.Intervalo);
                json.WriteNumber("maximoDeCelulas", limite.MaximoDeCelulas);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        json.WriteString("projeto", projeto.ToString("D"));
        json.WriteString("validaAte", Instante(ValidaAte!.Value));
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
