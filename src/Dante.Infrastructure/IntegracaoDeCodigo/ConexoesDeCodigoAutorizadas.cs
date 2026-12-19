using System.Globalization;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.Contextos;
using Microsoft.Extensions.Configuration;

namespace Dante.Infrastructure.IntegracaoDeCodigo;

// Conexões do provedor de código autorizadas pelo dono do host (#346): cada uma é uma instalação de GitHub App dedicada
// (Epic #334 D4), com a chave privada num binding do host (AD-10) e a lista fechada de aliases que ela pode ler.
//
//   IntegracaoDeCodigo__Conexoes__<id>__AppId        = 123456
//   IntegracaoDeCodigo__Conexoes__<id>__Instalacao   = 7890123
//   IntegracaoDeCodigo__Conexoes__<id>__ChavePrivada = secret://host/DANTE_GITHUB_APP_<NOME>
//   IntegracaoDeCodigo__Conexoes__<id>__Repositorios = @alias1,@alias2
//   IntegracaoDeCodigo__Conexoes__<id>__Escrita      = reivindicar_issue,publicar_branch,abrir_pull_request,comentar_revisao,
//                                                      encaminhar_para_revisao,disparar_ci,atualizar_branch
//
// Escrita (#350) é opcional e fechada: sem ela, a conexão só lê, e toda mutação responde NaoConfigurado sem rede.
// Cada operação listada libera só aquela mutação, sempre por um token dedicado com as permissões exatas dela; nome
// desconhecido ou repetido é recusado na composição.
//
// Sem seção, nenhuma conexão existe e toda leitura responde NaoConfigurado sem rede. Configuração malformada é recusada
// na composição, nunca aproximada. A chave só é lida do ambiente na hora da chamada, depois de todas as conferências; o
// nome da variável sempre começa com DANTE_GITHUB_APP_, prefixo que nenhum agente recebe. Não há fallback para gh,
// GITHUB_TOKEN, GH_TOKEN ou qualquer outra credencial do host.
internal sealed class ConexoesDeCodigoAutorizadas
{
    internal const string Secao = "IntegracaoDeCodigo:Conexoes";

    private readonly IReadOnlyDictionary<string, ConexaoDeAppDoGitHub> conexoes;
    private readonly Func<string, string?> lerVariavelDoHost;

    internal ConexoesDeCodigoAutorizadas(IEnumerable<ConexaoDeAppDoGitHub> conexoes, Func<string, string?>? lerVariavelDoHost = null)
    {
        var porId = new Dictionary<string, ConexaoDeAppDoGitHub>(StringComparer.Ordinal);
        foreach (var conexao in conexoes)
        {
            if (conexao.Aliases.Count == 0)
                throw new ArgumentException($"A conexão de código {conexao.Definicao.Id} não libera nenhum repositório.");
            if (!porId.TryAdd(conexao.Definicao.Id, conexao))
                throw new ArgumentException($"Conexão de código duplicada: {conexao.Definicao.Id}.");
        }

        this.conexoes = porId;
        this.lerVariavelDoHost = lerVariavelDoHost ?? Environment.GetEnvironmentVariable;
    }

    internal static ConexoesDeCodigoAutorizadas DaConfiguracao(IConfiguration configuracao) =>
        new(configuracao.GetSection(Secao).GetChildren().Select(secao => new ConexaoDeAppDoGitHub(
            new ConexaoDeCodigo(secao.Key, secao["ChavePrivada"] ?? string.Empty),
            Positivo(secao["AppId"], secao.Key, "AppId"),
            Positivo(secao["Instalacao"], secao.Key, "Instalacao"),
            (secao["Repositorios"] ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(RepositoryRegistry.NormalizeAlias).ToHashSet(StringComparer.Ordinal),
            Escrita(secao["Escrita"], secao.Key))).ToArray());

    internal static readonly IReadOnlyDictionary<string, OperacaoDeEscritaDeCodigo> NomesDasOperacoes =
        new Dictionary<string, OperacaoDeEscritaDeCodigo>(StringComparer.Ordinal)
        {
            ["reivindicar_issue"] = OperacaoDeEscritaDeCodigo.ReivindicarIssue,
            ["publicar_branch"] = OperacaoDeEscritaDeCodigo.PublicarBranch,
            ["abrir_pull_request"] = OperacaoDeEscritaDeCodigo.AbrirPullRequest,
            ["comentar_revisao"] = OperacaoDeEscritaDeCodigo.ComentarRevisao,
            ["encaminhar_para_revisao"] = OperacaoDeEscritaDeCodigo.EncaminharParaRevisao,
            // O token desta pede actions: write (#417, AD-132); a instalação da App precisa da permissão Actions.
            ["disparar_ci"] = OperacaoDeEscritaDeCodigo.DispararCi,
            ["atualizar_branch"] = OperacaoDeEscritaDeCodigo.AtualizarBranch
        };

    private static IReadOnlySet<OperacaoDeEscritaDeCodigo> Escrita(string? valor, string conexao)
    {
        var operacoes = new HashSet<OperacaoDeEscritaDeCodigo>();
        foreach (var nome in (valor ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!NomesDasOperacoes.TryGetValue(nome, out var operacao) || !operacoes.Add(operacao))
                throw new ArgumentException($"A conexão de código {conexao} tem operação de escrita desconhecida ou repetida.");
        return operacoes;
    }

    // A conexão existe, é exatamente a configurada e libera este alias. Não lê a chave.
    internal ConexaoDeAppDoGitHub ExigirAutorizada(RepositorioDeCodigo repositorio)
    {
        if (!conexoes.TryGetValue(repositorio.Conexao.Id, out var configurada))
            throw Falha(MotivoDaFalhaDeCodigo.NaoConfigurado, "A conexão do GitHub não está configurada no host.");
        if (configurada.Definicao != repositorio.Conexao)
            throw Falha(MotivoDaFalhaDeCodigo.NaoAutorizado, "A conexão do GitHub não corresponde à configurada no host.");
        if (!configurada.Aliases.Contains(repositorio.Alias.ToLowerInvariant()))
            throw Falha(MotivoDaFalhaDeCodigo.NaoAutorizado, "O repositório não está liberado para esta conexão do GitHub.");
        return configurada;
    }

    // Além de ExigirAutorizada: a conexão libera esta operação de escrita (#350). Não lê a chave.
    internal ConexaoDeAppDoGitHub ExigirEscrita(RepositorioDeCodigo repositorio, OperacaoDeEscritaDeCodigo operacao)
    {
        var conexao = ExigirAutorizada(repositorio);
        return conexao.Escrita.Contains(operacao)
            ? conexao
            : throw Falha(MotivoDaFalhaDeCodigo.NaoConfigurado,
                "A conexão do GitHub não libera esta operação de escrita no host; nada foi escrito.");
    }

    internal IReadOnlyList<ConexaoDeCodigo> QueLiberam(string alias)
    {
        var normalizado = RepositoryRegistry.NormalizeAlias(alias);
        return conexoes.Values.Where(c => c.Aliases.Contains(normalizado)).Select(c => c.Definicao)
            .OrderBy(c => c.Id, StringComparer.Ordinal).ToArray();
    }

    internal string LerChavePrivada(ConexaoDeAppDoGitHub conexao) =>
        lerVariavelDoHost(conexao.Definicao.VariavelDoHost) is { Length: > 0 } valor
            ? valor
            : throw Falha(MotivoDaFalhaDeCodigo.NaoConfigurado, "A chave da GitHub App não está definida no host.");

    private static long Positivo(string? valor, string conexao, string campo) =>
        long.TryParse(valor, NumberStyles.None, CultureInfo.InvariantCulture, out var numero) && numero > 0
            ? numero
            : throw new ArgumentException($"A conexão de código {conexao} precisa de {campo} numérico positivo.");

    private static FalhaNoProvedorDeCodigoException Falha(MotivoDaFalhaDeCodigo motivo, string mensagem) => new(motivo, mensagem);
}

// Uma instalação de GitHub App: a conexão neutra, o ID da App, o ID da instalação, os aliases liberados e as operações de
// escrita liberadas (vazio: só leitura).
internal sealed record ConexaoDeAppDoGitHub(ConexaoDeCodigo Definicao, long AppId, long Instalacao, IReadOnlySet<string> Aliases,
    IReadOnlySet<OperacaoDeEscritaDeCodigo>? EscritaLiberada = null)
{
    public IReadOnlySet<OperacaoDeEscritaDeCodigo> Escrita { get; } = EscritaLiberada ?? new HashSet<OperacaoDeEscritaDeCodigo>();
}
