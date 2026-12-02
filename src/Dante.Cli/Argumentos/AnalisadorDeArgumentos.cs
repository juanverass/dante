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
        if (args[0] != "esteira")
            return new ComandoDaCli.Invalido(args[0].StartsWith('-')
                ? $"opção global desconhecida: {NomeDaOpcao(args[0])}."
                : "comando desconhecido. Comandos disponíveis: esteira plano, remoto credencial gerar.");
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
