using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dante.Domain.Agentes;

// O que uma versão de agente define (AD-68), já normalizado: listas ordenadas e sem repetição, aliases em minúsculas,
// instruções sem espaços nas pontas e com quebras de linha \n. O hash é o SHA-256 do JSON canônico (chaves em ordem
// fixa, enums pelo nome): duas configurações iguais têm o mesmo hash em qualquer máquina e em qualquer ordem de
// entrada. Nada aqui é credencial; a configuração não tem campo para segredo.
// Formato (AD-70): a delegação (PodeConsultar e LimitesDeDelegacao, #309) só entra no JSON canônico quando a versão a
// define, e então o formato passa a 2. Sem ela, o JSON é byte a byte o do formato 1: as versões gravadas antes da #309
// continuam reproduzindo o próprio hash, e uma versão nova sem delegação tem o mesmo hash que teria antes.
// Formato 3 (AD-116): as concessões de skills, conectores e memória entram no JSON canônico só quando a versão define
// alguma delas, com as três chaves juntas. Sem elas, o JSON continua o do formato 1 ou 2, byte a byte.
public sealed class ConfiguracaoDoAgente
{
    public const int VersaoDoFormato = 1;
    public const int VersaoDoFormatoComDelegacao = 2;
    public const int VersaoDoFormatoComConcessoes = 3;
    public const int MaximoDeSkills = 20;
    public const int MaximoDeConectores = 20;
    public const int MaximoDeFerramentasPorConector = 50;
    public const int TamanhoMaximoDoNomeDeConcessao = 64;
    public const int MaximoDeConsultados = 20;
    public const int TamanhoMaximoDasInstrucoes = 4000;
    public const int TamanhoMaximoDoModelo = 100;
    public const int MaximoDeRepositorios = 20;
    // Concessão de qualquer repositório cadastrado; sem ela, só os aliases listados (lista vazia: só o workspace geral).
    public const string QualquerRepositorio = "*";

    private static readonly Regex FormatoDoAlias = new("^@[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant);
    // Skills e conectores: minúsculas, dígitos e hífen, começando por letra. Ferramenta de conector: minúsculas, dígitos e
    // sublinhado, como os nomes de ferramenta MCP. Hash de skill: SHA-256 em hex minúsculo. Nada é normalizado: o que
    // não estiver exatamente nessa forma é recusado.
    private static readonly Regex FormatoDoNome = new(@"^[a-z][a-z0-9-]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex FormatoDaFerramenta = new(@"^[a-z][a-z0-9_]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex FormatoDoHash = new(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    public ConfiguracaoDoAgente(AgentKind driver, AgentPermissionProfile perfilPadrao, AgentPermissionProfile perfilMaximo,
        bool podeEscrever, string? modelo = null, string? esforco = null, string? instrucoes = null,
        IEnumerable<CapacidadeDoAgente>? capacidades = null, IEnumerable<FerramentaDoDante>? ferramentas = null,
        IEnumerable<string>? repositorios = null, LimitesDoAgente? limites = null,
        IEnumerable<string>? podeConsultar = null, LimitesDeDelegacao? limitesDeDelegacao = null,
        IEnumerable<SkillConcedida>? skills = null, IEnumerable<ConectorConcedido>? conectores = null,
        EscopoDeMemoria memoria = EscopoDeMemoria.Nenhuma)
    {
        if (!Enum.IsDefined(driver)) throw new ArgumentOutOfRangeException(nameof(driver), "Driver inválido.");
        if (!Enum.IsDefined(perfilPadrao)) throw new ArgumentOutOfRangeException(nameof(perfilPadrao), "Perfil inválido.");
        if (!Enum.IsDefined(perfilMaximo)) throw new ArgumentOutOfRangeException(nameof(perfilMaximo), "Perfil inválido.");
        if (Amplitude(perfilPadrao) > Amplitude(perfilMaximo))
            throw new ArgumentException("O perfil padrão não pode passar do perfil máximo.", nameof(perfilPadrao));
        // Sem escrita, só leitura: o máximo (e portanto o padrão) é plan.
        if (!podeEscrever && perfilMaximo != AgentPermissionProfile.Plan)
            throw new ArgumentException("Agente sem escrita só pode ter perfil máximo plan.", nameof(perfilMaximo));
        Driver = driver;
        PerfilPadrao = perfilPadrao;
        PerfilMaximo = perfilMaximo;
        PodeEscrever = podeEscrever;
        Modelo = Nome(modelo, nameof(modelo));
        Esforco = Nome(esforco, nameof(esforco));
        Instrucoes = NormalizarInstrucoes(instrucoes);
        Capacidades = Ordenadas(capacidades, nameof(capacidades));
        if (Capacidades.Contains(CapacidadeDoAgente.Implementar) && !podeEscrever)
            throw new ArgumentException("A capacidade implementar exige um agente com escrita.", nameof(capacidades));
        Ferramentas = Ordenadas(ferramentas, nameof(ferramentas));
        Repositorios = NormalizarRepositorios(repositorios);
        Limites = limites ?? LimitesDoAgente.Nenhum;
        Limites.Validar();
        PodeConsultar = NormalizarConsultados(podeConsultar);
        // Delegar é usar o dante_coordenacao: sem a concessão, nenhum destinatário vale.
        if (PodeConsultar.Count > 0 && !Ferramentas.Contains(FerramentaDoDante.Coordenacao))
            throw new ArgumentException("Consultar outros agentes exige a ferramenta coordenacao.", nameof(podeConsultar));
        limitesDeDelegacao?.Validar();
        LimitesDeDelegacao = limitesDeDelegacao;
        Skills = NormalizarSkills(skills);
        Conectores = NormalizarConectores(conectores);
        if (!Enum.IsDefined(memoria)) throw new ArgumentOutOfRangeException(nameof(memoria), "Escopo de memória inválido.");
        // A memória é o Brain: sem a concessão brain, o escopo é sempre Nenhuma.
        if (memoria != EscopoDeMemoria.Nenhuma && !Ferramentas.Contains(FerramentaDoDante.Brain))
            throw new ArgumentException("Escopo de memória exige a ferramenta brain.", nameof(memoria));
        Memoria = memoria;
    }

    public AgentKind Driver { get; }
    public string? Modelo { get; }
    public string? Esforco { get; }
    public string? Instrucoes { get; }
    public IReadOnlyList<CapacidadeDoAgente> Capacidades { get; }
    public AgentPermissionProfile PerfilPadrao { get; }
    public AgentPermissionProfile PerfilMaximo { get; }
    public bool PodeEscrever { get; }
    public IReadOnlyList<FerramentaDoDante> Ferramentas { get; }
    public IReadOnlyList<string> Repositorios { get; }
    public LimitesDoAgente Limites { get; }
    // Handles de agentes registrados que esta versão pode acionar por delegação (AD-70); vazio = nenhum.
    public IReadOnlyList<string> PodeConsultar { get; }
    // Nulo = sem limites próprios: vale o teto global (LimitesDeDelegacao.Teto).
    public LimitesDeDelegacao? LimitesDeDelegacao { get; }
    // Concessões da AD-116. Os conectores valem na sessão de leitura isolada pelo dante_conectores (#420, AD-124); skills e
    // memória continuam só guardadas e exibidas.
    public IReadOnlyList<SkillConcedida> Skills { get; }
    public IReadOnlyList<ConectorConcedido> Conectores { get; }
    public EscopoDeMemoria Memoria { get; }

    public LimitesDeDelegacao LimitesEfetivosDeDelegacao => LimitesDeDelegacao ?? LimitesDeDelegacao.Teto;

    public bool DefineDelegacao => PodeConsultar.Count > 0 || LimitesDeDelegacao is not null;

    public bool DefineConcessoes => Skills.Count > 0 || Conectores.Count > 0 || Memoria != EscopoDeMemoria.Nenhuma;

    public int Formato => DefineConcessoes ? VersaoDoFormatoComConcessoes
        : DefineDelegacao ? VersaoDoFormatoComDelegacao : VersaoDoFormato;

    public bool PodeDelegarPara(string handle) =>
        Ferramentas.Contains(FerramentaDoDante.Coordenacao) && PodeConsultar.Contains(handle);

    public bool QualquerRepositorioPermitido => Repositorios.Contains(QualquerRepositorio);

    // Quanto um perfil permite: plan só lê, manual escreve pedindo aprovação, auto escreve decidindo sozinho.
    public static int Amplitude(AgentPermissionProfile perfil) => perfil switch
    {
        AgentPermissionProfile.Plan => 0,
        AgentPermissionProfile.Manual => 1,
        AgentPermissionProfile.Auto => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(perfil), "Perfil inválido.")
    };

    // Uma sessão pode restringir o perfil da versão, nunca passar do máximo.
    public bool PermitePerfil(AgentPermissionProfile perfil) =>
        Enum.IsDefined(perfil) && Amplitude(perfil) <= Amplitude(PerfilMaximo);

    public bool PermiteRepositorio(string alias) =>
        QualquerRepositorioPermitido || Repositorios.Contains(alias.ToLowerInvariant());

    public bool PermiteFerramenta(FerramentaDoDante ferramenta) => Ferramentas.Contains(ferramenta);

    public string JsonCanonico()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartArray("capacidades");
            foreach (var capacidade in Capacidades) json.WriteStringValue(capacidade.ToString());
            json.WriteEndArray();
            // Só no formato 3: as chaves das concessões, em ordem alfabética junto das demais.
            if (DefineConcessoes)
            {
                json.WriteStartArray("conectores");
                foreach (var conector in Conectores)
                {
                    json.WriteStartObject();
                    json.WriteStartArray("ferramentas");
                    foreach (var ferramenta in conector.Ferramentas) json.WriteStringValue(ferramenta);
                    json.WriteEndArray();
                    json.WriteString("nome", conector.Nome);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            // Só no formato 2 (ver o comentário da classe): sem delegação, o JSON é o do formato 1.
            if (DefineDelegacao)
            {
                json.WriteStartObject("delegacao");
                json.WriteStartObject("limites");
                if (LimitesDeDelegacao is { } limites)
                {
                    json.WriteNumber("delegacoesPorExecucao", limites.DelegacoesPorExecucao);
                    json.WriteNumber("minutosDeDuracao", limites.MinutosDeDuracao);
                    json.WriteNumber("minutosParaIniciar", limites.MinutosParaIniciar);
                    json.WriteNumber("paralelismo", limites.Paralelismo);
                    json.WriteNumber("profundidadeMaxima", limites.ProfundidadeMaxima);
                }
                json.WriteEndObject();
                json.WriteStartArray("podeConsultar");
                foreach (var handle in PodeConsultar) json.WriteStringValue(handle);
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteString("driver", Driver.ToString());
            json.WriteString("esforco", Esforco);
            json.WriteStartArray("ferramentas");
            foreach (var ferramenta in Ferramentas) json.WriteStringValue(ferramenta.ToString());
            json.WriteEndArray();
            json.WriteString("formato", Formato.ToString(System.Globalization.CultureInfo.InvariantCulture));
            json.WriteString("instrucoes", Instrucoes);
            json.WriteStartObject("limites");
            Numero(json, "execucoesSimultaneas", Limites.ExecucoesSimultaneas);
            Numero(json, "minutosPorEtapa", Limites.MinutosPorEtapa);
            Numero(json, "tokensPorExecucao", Limites.TokensPorExecucao);
            Numero(json, "turnosPorEtapa", Limites.TurnosPorEtapa);
            json.WriteEndObject();
            if (DefineConcessoes) json.WriteString("memoria", Memoria.ToString());
            json.WriteString("modelo", Modelo);
            json.WriteString("perfilMaximo", PerfilMaximo.ToString());
            json.WriteString("perfilPadrao", PerfilPadrao.ToString());
            json.WriteBoolean("podeEscrever", PodeEscrever);
            json.WriteStartArray("repositorios");
            foreach (var repositorio in Repositorios) json.WriteStringValue(repositorio);
            json.WriteEndArray();
            if (DefineConcessoes)
            {
                json.WriteStartArray("skills");
                foreach (var skill in Skills)
                {
                    json.WriteStartObject();
                    json.WriteString("hash", skill.Hash);
                    json.WriteString("nome", skill.Nome);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public string Hash() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonCanonico())));

    private static void Numero(Utf8JsonWriter json, string nome, long? valor)
    {
        if (valor is { } numero) json.WriteNumber(nome, numero);
        else json.WriteNull(nome);
    }

    // Só a forma: quem confirma que o modelo e o esforço existem é o catálogo do driver, ao salvar e ao iniciar.
    private static string? Nome(string? valor, string parametro)
    {
        if (string.IsNullOrWhiteSpace(valor)) return null;
        if (valor.Length > TamanhoMaximoDoModelo || valor.Any(char.IsWhiteSpace) || valor[0] == '-')
            throw new ArgumentException("Nome inválido.", parametro);
        return valor;
    }

    private static string? NormalizarInstrucoes(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor)) return null;
        var texto = valor.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (texto.Length > TamanhoMaximoDasInstrucoes)
            throw new ArgumentException($"Instruções passam de {TamanhoMaximoDasInstrucoes} caracteres.", nameof(valor));
        return texto;
    }

    private static IReadOnlyList<T> Ordenadas<T>(IEnumerable<T>? valores, string parametro) where T : struct, Enum
    {
        var lista = (valores ?? []).Distinct().ToArray();
        if (lista.Any(valor => !Enum.IsDefined(valor))) throw new ArgumentOutOfRangeException(parametro, "Valor inválido.");
        Array.Sort(lista);
        // Somente leitura de verdade: um consumidor não converte de volta para array e altera a versão congelada.
        return Array.AsReadOnly(lista);
    }

    // Handles de agentes registrados (mesmo formato do cadastro, reservados recusados), ordenados e sem repetição.
    private static IReadOnlyList<string> NormalizarConsultados(IEnumerable<string>? valores)
    {
        var lista = (valores ?? []).Select(valor => valor?.Trim().ToLowerInvariant() ?? "")
            .Distinct(StringComparer.Ordinal).ToArray();
        foreach (var handle in lista)
            if (!Agente.HandleValido(handle))
                throw new ArgumentException($"Agente consultado inválido: {handle}.", nameof(valores));
        if (lista.Length > MaximoDeConsultados)
            throw new ArgumentException($"No máximo {MaximoDeConsultados} agentes consultados.", nameof(valores));
        Array.Sort(lista, StringComparer.Ordinal);
        return Array.AsReadOnly(lista);
    }

    // Concessão repetida, vazia ou malformada é recusada (AD-116), em vez de deduplicada: um cadastro ambíguo não vira
    // silenciosamente outra concessão. Ordem canônica por nome.
    private static IReadOnlyList<SkillConcedida> NormalizarSkills(IEnumerable<SkillConcedida>? valores)
    {
        var lista = (valores ?? []).ToArray();
        if (lista.Length > MaximoDeSkills)
            throw new ArgumentException($"No máximo {MaximoDeSkills} skills.", nameof(valores));
        foreach (var skill in lista)
        {
            if (skill is null) throw new ArgumentException("Skill vazia.", nameof(valores));
            NomeDeConcessao(skill.Nome, "Skill");
            if (skill.Hash is null || !FormatoDoHash.IsMatch(skill.Hash))
                throw new ArgumentException($"Hash da skill {skill.Nome} inválido: use o SHA-256 em hex minúsculo.",
                    nameof(valores));
        }
        Repetido(lista.Select(skill => skill.Nome), "Skill");
        return Array.AsReadOnly(lista.Select(skill => new SkillConcedida(skill.Nome, skill.Hash))
            .OrderBy(skill => skill.Nome, StringComparer.Ordinal).ToArray());
    }

    private static IReadOnlyList<ConectorConcedido> NormalizarConectores(IEnumerable<ConectorConcedido>? valores)
    {
        var lista = (valores ?? []).ToArray();
        if (lista.Length > MaximoDeConectores)
            throw new ArgumentException($"No máximo {MaximoDeConectores} conectores.", nameof(valores));
        var normalizados = new List<ConectorConcedido>(lista.Length);
        foreach (var conector in lista)
        {
            if (conector is null) throw new ArgumentException("Conector vazio.", nameof(valores));
            NomeDeConcessao(conector.Nome, "Conector");
            // Os servidores do próprio D.A.N.T.E. são concedidos por Ferramentas, nunca como conector.
            if (conector.Nome.StartsWith("dante", StringComparison.Ordinal))
                throw new ArgumentException($"Conector {conector.Nome} reservado: use as ferramentas do D.A.N.T.E.",
                    nameof(valores));
            var ferramentas = (conector.Ferramentas ?? []).ToArray();
            if (ferramentas.Length == 0)
                throw new ArgumentException($"Conector {conector.Nome} sem ferramentas.", nameof(valores));
            if (ferramentas.Length > MaximoDeFerramentasPorConector)
                throw new ArgumentException(
                    $"No máximo {MaximoDeFerramentasPorConector} ferramentas no conector {conector.Nome}.", nameof(valores));
            foreach (var ferramenta in ferramentas)
                if (ferramenta is null || ferramenta.Length > TamanhoMaximoDoNomeDeConcessao ||
                    !FormatoDaFerramenta.IsMatch(ferramenta))
                    throw new ArgumentException($"Ferramenta inválida no conector {conector.Nome}.", nameof(valores));
            Repetido(ferramentas, $"Ferramenta do conector {conector.Nome}");
            Array.Sort(ferramentas, StringComparer.Ordinal);
            normalizados.Add(new ConectorConcedido(conector.Nome, Array.AsReadOnly(ferramentas)));
        }
        Repetido(normalizados.Select(conector => conector.Nome), "Conector");
        return Array.AsReadOnly(normalizados.OrderBy(conector => conector.Nome, StringComparer.Ordinal).ToArray());
    }

    private static void NomeDeConcessao(string? nome, string tipo)
    {
        if (string.IsNullOrEmpty(nome)) throw new ArgumentException($"{tipo} sem nome.", nameof(nome));
        if (nome.Length > TamanhoMaximoDoNomeDeConcessao || !FormatoDoNome.IsMatch(nome))
            throw new ArgumentException($"{tipo} com nome inválido: use minúsculas, dígitos e hífen.", nameof(nome));
    }

    private static void Repetido(IEnumerable<string> nomes, string tipo)
    {
        var repetido = nomes.GroupBy(nome => nome, StringComparer.Ordinal).FirstOrDefault(grupo => grupo.Count() > 1);
        if (repetido is not null) throw new ArgumentException($"Concessão repetida ({tipo}): {repetido.Key}.", nameof(nomes));
    }

    private static IReadOnlyList<string> NormalizarRepositorios(IEnumerable<string>? valores)
    {
        var lista = (valores ?? []).Select(valor => valor?.Trim().ToLowerInvariant() ?? "")
            .Distinct(StringComparer.Ordinal).ToArray();
        if (lista.Any(valor => valor != QualquerRepositorio && !FormatoDoAlias.IsMatch(valor)))
            throw new ArgumentException("Repositório inválido: use @alias ou *.", nameof(valores));
        if (lista.Contains(QualquerRepositorio)) return Array.AsReadOnly(new[] { QualquerRepositorio });
        if (lista.Length > MaximoDeRepositorios)
            throw new ArgumentException($"No máximo {MaximoDeRepositorios} repositórios.", nameof(valores));
        Array.Sort(lista, StringComparer.Ordinal);
        return Array.AsReadOnly(lista);
    }
}
