using System.Text.RegularExpressions;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Cli.Transporte;
using Dante.Domain.Grupos;
using Dante.Infrastructure.Contextos;

namespace Dante.Cli.Argumentos;

// Comando reconhecido pela CLI. Gramática fechada: nada além do que está aqui é aceito.
public abstract record ComandoDaCli
{
    private ComandoDaCli() { }

    public sealed record Ajuda(string? Topico = null) : ComandoDaCli;

    public sealed record Versao : ComandoDaCli;

    // Modo null: não informado na linha de comando (vale DANTE_MODO; sem ela, local).
    public sealed record PlanoDaEsteira(PedidoDoPlanoDaEsteiraDto Pedido, bool Json, ModoDeConexao? Modo = null) : ComandoDaCli;

    // Gera o token do cliente remoto no cofre local e imprime só o hash que o host declara (#362).
    public sealed record GerarCredencialRemota : ComandoDaCli;

    // Cadastro administrativo local (#373): só no host, nunca pelo modo remoto. Autor é um apelido da allowlist local e
    // Banco é a confirmação do destino (host:porta/database); nenhum dos dois é credencial.
    public sealed record CadastroAgenteCriar(string Arquivo, string Autor, string Banco, bool Json) : ComandoDaCli;

    public sealed record CadastroGrupoCriar(string Arquivo, string Autor, string Banco, bool Json) : ComandoDaCli;

    public sealed record CadastroGrupoAtivar(string Nome, int NumeroDaVersao, string Hash, string Autor, string Banco, bool Json)
        : ComandoDaCli;

    public sealed record CadastroListar(bool Arquivados, string Banco, bool Json) : ComandoDaCli;

    // Acesso web do dono (#405): só no host, pelo estado local da seção AcessoWeb. O código sai no stdout; nenhum
    // segredo entra por argumento. Revogar recebe o Id público da sessão, ou --todas.
    public sealed record WebCodigoGerar : ComandoDaCli;

    public sealed record WebSessoesListar : ComandoDaCli;

    public sealed record WebSessoesRevogar(string? Id) : ComandoDaCli;

    // Uso inválido. A mensagem cita só nomes de opção e posições, nunca o valor recebido: um segredo colado por engano
    // num argumento não volta para o terminal nem para logs de shell.
    public sealed record Invalido(string Mensagem, string? Topico = null) : ComandoDaCli;
}

// Analisador dos argumentos (#361). Recebe o args[] já separado pelo shell (Bash, zsh, PowerShell, cmd), então aspas e
// espaços funcionam igual nos dois mundos; nada é reinterpretado, expandido ou executado. O @ do alias é opcional,
// porque no PowerShell @nome sem aspas é splatting. Aceita "--opcao valor" e
// "--opcao=valor"; opção repetida, desconhecida ou sem valor é erro. Os valores são validados pelas mesmas regras do
// cadastro (alias do RepositoryRegistry, nome do GrupoDeAgentes) e do provedor (SHA de 40 ou 64 hexadecimais).
public static class AnalisadorDeArgumentos
{
    public const string TopicoEsteiraPlano = "esteira plano";
    public const string TopicoRemoto = "remoto";
    public const string TopicoCadastro = "cadastro";
    public const string TopicoWeb = "web";

    // Opções de credencial recusadas com mensagem própria: credencial vem só da configuração local do host.
    private static readonly string[] OpcoesDeCredencial =
    [
        "--connection-string", "--github-token", "--token", "--secret", "--password", "--senha", "--chave", "--key"
    ];

    private static readonly Regex Sha = new("^(?:[0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex NumeroDaIssue = new("^[1-9][0-9]{0,9}$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public static ComandoDaCli Analisar(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Count == 0) return new ComandoDaCli.Ajuda();
        if (args[0] is "--help" or "-h" or "help" or "ajuda" or "-?" or "/?") return new ComandoDaCli.Ajuda();
        if (args[0] is "--version" or "--versao")
            return args.Count == 1 ? new ComandoDaCli.Versao() : new ComandoDaCli.Invalido($"{args[0]} não recebe argumentos.");

        if (args[0] == "remoto") return AnalisarRemoto(args.Skip(1).ToArray());
        if (args[0] == "cadastro") return AnalisarCadastro(args.Skip(1).ToArray());
        if (args[0] == "web") return AnalisarWeb(args.Skip(1).ToArray());
        if (args[0] != "esteira")
            return new ComandoDaCli.Invalido(args[0].StartsWith('-')
                ? $"opção global desconhecida: {NomeDaOpcao(args[0])}."
                : "comando desconhecido. Comandos disponíveis: esteira plano, cadastro, remoto credencial gerar, web.");
        if (args.Count == 1 || args[1] is "--help" or "-h") return new ComandoDaCli.Ajuda(TopicoEsteiraPlano);
        if (args[1] != "plano")
            return new ComandoDaCli.Invalido("subcomando de esteira desconhecido. Disponível: plano.", TopicoEsteiraPlano);
        return AnalisarPlano(args.Skip(2).ToArray());
    }

    private static ComandoDaCli AnalisarPlano(IReadOnlyList<string> args)
    {
        var valores = new Dictionary<string, string>(StringComparer.Ordinal);
        var json = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (arg is "-h") return new ComandoDaCli.Ajuda(TopicoEsteiraPlano);
                return Invalido($"argumento inesperado na posição {i + 3}; use as opções nomeadas.");
            }
            var nome = NomeDaOpcao(arg);
            var igual = arg.IndexOf('=');
            string? embutido = igual >= 0 ? arg[(igual + 1)..] : null;

            if (OpcoesDeCredencial.Contains(nome, StringComparer.OrdinalIgnoreCase))
                return Invalido($"{nome} não é aceita: credenciais nunca entram por argumento. A CLI usa a configuração " +
                    "local do host (veja dante esteira plano --help).");
            switch (nome)
            {
                case "--help":
                    return new ComandoDaCli.Ajuda(TopicoEsteiraPlano);
                case "--json":
                    if (embutido is not null) return Invalido("--json não recebe valor.");
                    if (json) return Invalido("--json informada mais de uma vez.");
                    json = true;
                    continue;
                case "--repo" or "--grupo" or "--issue" or "--sha" or "--modo":
                    if (valores.ContainsKey(nome)) return Invalido($"{nome} informada mais de uma vez.");
                    string? valor = embutido;
                    if (valor is null)
                    {
                        if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                            return Invalido($"{nome} exige um valor.");
                        valor = args[++i];
                    }
                    valores[nome] = valor;
                    continue;
                default:
                    return Invalido($"opção desconhecida: {nome}.");
            }
        }

        if (!valores.TryGetValue("--repo", out var repo)) return Invalido("--repo é obrigatória (alias do cadastro, como dante).");
        if (!valores.TryGetValue("--grupo", out var grupo)) return Invalido("--grupo é obrigatória (grupo Roteiro, como engenharia).");

        // O @ é opcional: no PowerShell, @nome sem aspas é splatting, então "dante" e '@dante' valem o mesmo.
        string alias;
        try
        {
            alias = RepositoryRegistry.NormalizeAlias(repo.StartsWith('@') ? repo : "@" + repo);
        }
        catch (ArgumentException)
        {
            return Invalido("--repo inválida: use o alias do cadastro, letras, números ou _, começando por letra " +
                "(como dante ou '@dante').");
        }

        try
        {
            GrupoDeAgentes.ValidarNome(grupo);
        }
        catch (ArgumentException)
        {
            return Invalido("--grupo inválida: de 2 a 31 caracteres minúsculos (letras, números e -), começando por " +
                "letra, e não reservado.");
        }

        int? numero = null;
        if (valores.TryGetValue("--issue", out var issue))
        {
            var texto = issue.StartsWith('#') ? issue[1..] : issue;
            if (!NumeroDaIssue.IsMatch(texto) || !int.TryParse(texto, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var lido))
                return Invalido("--issue inválida: use o número positivo da Issue (como 359).");
            numero = lido;
        }

        string? sha = null;
        if (valores.TryGetValue("--sha", out var shaInformado))
        {
            sha = shaInformado.Trim().ToLowerInvariant();
            if (!Sha.IsMatch(sha)) return Invalido("--sha inválida: use o SHA completo (40 ou 64 hexadecimais).");
        }

        ModoDeConexao? modo = null;
        if (valores.TryGetValue("--modo", out var modoInformado))
        {
            modo = LerModo(modoInformado);
            if (modo is null) return Invalido("--modo inválida: use local ou remoto.");
        }

        return new ComandoDaCli.PlanoDaEsteira(new PedidoDoPlanoDaEsteiraDto(alias, grupo, numero, sha), json, modo);
    }

    // Valor de --modo ou de DANTE_MODO. Só os dois nomes exatos; qualquer outro é inválido, nunca "local por padrão".
    public static ModoDeConexao? LerModo(string valor) => valor switch
    {
        "local" => ModoDeConexao.Local,
        "remoto" => ModoDeConexao.Remoto,
        _ => null
    };

    // dante remoto credencial gerar. Gramática fechada, sem opções: a origem vem do ambiente (ConfiguracaoDoModoRemoto).
    private static ComandoDaCli AnalisarRemoto(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || args[0] is "--help" or "-h") return new ComandoDaCli.Ajuda(TopicoRemoto);
        if (args[0] != "credencial" || args.Count < 2 || args[1] != "gerar")
            return new ComandoDaCli.Invalido("subcomando de remoto desconhecido. Disponível: credencial gerar.", TopicoRemoto);
        if (args.Count == 3 && args[2] is "--help" or "-h") return new ComandoDaCli.Ajuda(TopicoRemoto);
        if (args.Count > 2)
            return new ComandoDaCli.Invalido("remoto credencial gerar não recebe argumentos: o token nunca entra nem sai " +
                "pela linha de comando.", TopicoRemoto);
        return new ComandoDaCli.GerarCredencialRemota();
    }

    // dante cadastro (#373). Quatro operações fechadas: agente criar, grupo criar, grupo ativar <nome> e listar. Sem
    // editar, desativar, arquivar ou forçar. Nenhuma aceita --modo: o cadastro só existe no host, e a conexão vem só do
    // ambiente do processo. Os valores não são validados aqui além da forma: as regras são do domínio.
    private static ComandoDaCli AnalisarCadastro(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || args[0] is "--help" or "-h") return new ComandoDaCli.Ajuda(TopicoCadastro);
        string operacao;
        int inicio;
        string? nome = null;
        switch (args[0])
        {
            case "listar":
                (operacao, inicio) = ("listar", 1);
                break;
            case "agente" when args.Count > 1 && args[1] == "criar":
                (operacao, inicio) = ("agente criar", 2);
                break;
            case "grupo" when args.Count > 1 && args[1] == "criar":
                (operacao, inicio) = ("grupo criar", 2);
                break;
            case "grupo" when args.Count > 1 && args[1] == "ativar":
                if (args.Count < 3 || args[2].StartsWith('-'))
                    return args.Count >= 3 && args[2] is "--help" or "-h"
                        ? new ComandoDaCli.Ajuda(TopicoCadastro)
                        : InvalidoNoCadastro("grupo ativar exige o nome do grupo: dante cadastro grupo ativar <nome> ...");
                (operacao, inicio, nome) = ("grupo ativar", 3, args[2]);
                break;
            default:
                return InvalidoNoCadastro("operação de cadastro desconhecida. Disponíveis: agente criar, grupo criar, " +
                    "grupo ativar <nome>, listar.");
        }

        var permitidas = operacao switch
        {
            "listar" => new[] { "--banco" },
            "grupo ativar" => ["--versao", "--hash", "--autor", "--banco"],
            _ => ["--arquivo", "--autor", "--banco"]
        };
        var valores = new Dictionary<string, string>(StringComparer.Ordinal);
        var json = false;
        var arquivados = false;
        for (var i = inicio; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (arg is "-h") return new ComandoDaCli.Ajuda(TopicoCadastro);
                return InvalidoNoCadastro($"argumento inesperado na posição {i + 2}; use as opções nomeadas.");
            }
            var opcao = NomeDaOpcao(arg);
            var igual = arg.IndexOf('=');
            string? embutido = igual >= 0 ? arg[(igual + 1)..] : null;

            if (OpcoesDeCredencial.Contains(opcao, StringComparer.OrdinalIgnoreCase))
                return InvalidoNoCadastro($"{opcao} não é aceita: credenciais nunca entram por argumento. A conexão vem " +
                    "só de ConnectionStrings__Dante no ambiente (veja dante cadastro --help).");
            if (opcao == "--modo")
                return InvalidoNoCadastro("o cadastro só existe no modo local, no próprio host; --modo não é aceita.");
            if (opcao == "--help") return new ComandoDaCli.Ajuda(TopicoCadastro);
            if (opcao is "--json" or "--arquivados")
            {
                if (opcao == "--arquivados" && operacao != "listar")
                    return InvalidoNoCadastro("--arquivados só vale em cadastro listar.");
                if (embutido is not null) return InvalidoNoCadastro($"{opcao} não recebe valor.");
                ref var flag = ref opcao == "--json" ? ref json : ref arquivados;
                if (flag) return InvalidoNoCadastro($"{opcao} informada mais de uma vez.");
                flag = true;
                continue;
            }
            if (!permitidas.Contains(opcao))
                return InvalidoNoCadastro($"opção desconhecida em cadastro {operacao}: {opcao}.");
            if (valores.ContainsKey(opcao)) return InvalidoNoCadastro($"{opcao} informada mais de uma vez.");
            var valor = embutido;
            if (valor is null)
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return InvalidoNoCadastro($"{opcao} exige um valor.");
                valor = args[++i];
            }
            if (valor.Length == 0) return InvalidoNoCadastro($"{opcao} exige um valor.");
            valores[opcao] = valor;
        }

        foreach (var obrigatoria in permitidas)
            if (!valores.ContainsKey(obrigatoria))
                return InvalidoNoCadastro($"{obrigatoria} é obrigatória em cadastro {operacao}.");

        var banco = valores["--banco"];
        switch (operacao)
        {
            case "listar":
                return new ComandoDaCli.CadastroListar(arquivados, banco, json);
            case "agente criar":
                return new ComandoDaCli.CadastroAgenteCriar(valores["--arquivo"], valores["--autor"], banco, json);
            case "grupo criar":
                return new ComandoDaCli.CadastroGrupoCriar(valores["--arquivo"], valores["--autor"], banco, json);
            default:
                if (!NumeroDaIssue.IsMatch(valores["--versao"]) || !int.TryParse(valores["--versao"],
                        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var versao))
                    return InvalidoNoCadastro("--versao inválida: use o número positivo da versão (como 1).");
                return new ComandoDaCli.CadastroGrupoAtivar(nome!, versao, valores["--hash"], valores["--autor"], banco, json);
        }
    }

    // dante web (#405): codigo gerar, sessoes listar, sessoes revogar <id> | --todas. Gramática fechada, sem outras opções.
    private static ComandoDaCli AnalisarWeb(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || args.Any(a => a is "--help" or "-h")) return new ComandoDaCli.Ajuda(TopicoWeb);
        switch (args)
        {
            case ["codigo", "gerar"]:
                return new ComandoDaCli.WebCodigoGerar();
            case ["sessoes", "listar"]:
                return new ComandoDaCli.WebSessoesListar();
            case ["sessoes", "revogar", "--todas"]:
                return new ComandoDaCli.WebSessoesRevogar(null);
            case ["sessoes", "revogar", var id] when IdDaSessao.IsMatch(id):
                return new ComandoDaCli.WebSessoesRevogar(id);
            case ["sessoes", "revogar", ..]:
                return new ComandoDaCli.Invalido("sessoes revogar exige o Id da sessão (16 hexadecimais, como mostra " +
                    "sessoes listar) ou --todas.", TopicoWeb);
            case ["codigo" or "sessoes", ..] when args.Count > 2 || args.Count == 1:
                return new ComandoDaCli.Invalido("argumentos inesperados; nada entra por argumento além do Id da sessão.",
                    TopicoWeb);
            default:
                return new ComandoDaCli.Invalido("subcomando de web desconhecido. Disponíveis: codigo gerar, sessoes " +
                    "listar, sessoes revogar.", TopicoWeb);
        }
    }

    private static readonly Regex IdDaSessao = new("^[0-9a-f]{16}$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static ComandoDaCli.Invalido InvalidoNoCadastro(string mensagem) => new(mensagem, TopicoCadastro);

    // Só o nome antes de "=", e só se tiver forma de opção; qualquer outra coisa não é ecoada.
    private static string NomeDaOpcao(string arg)
    {
        var igual = arg.IndexOf('=');
        var nome = igual >= 0 ? arg[..igual] : arg;
        return Regex.IsMatch(nome, "^--?[A-Za-z][A-Za-z0-9-]{0,40}$", RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100)) ? nome : "(opção malformada)";
    }

    private static ComandoDaCli.Invalido Invalido(string mensagem) => new(mensagem, TopicoEsteiraPlano);
}
