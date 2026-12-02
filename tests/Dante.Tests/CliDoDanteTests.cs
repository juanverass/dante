using System.Diagnostics;
using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Cli;
using Dante.Cli.Argumentos;
using Dante.Cli.Saida;
using Dante.Cli.Transporte;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Contextos;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Tests;

// #361: CLI nativa do D.A.N.T.E. — parser fechado, códigos de saída estáveis, stdout só com dados e stderr só com erros,
// saída texto e JSON v1 sanitizadas, nenhuma credencial ou detalhe interno no terminal, composição local sem banco nem
// App (fail-closed, sem rede, sem processo) e o executável real como processo filho, igual em qualquer sistema.
public sealed class CliDoDanteTests : IDisposable
{
    private const string Sha = "1111111111111111111111111111111111111111";
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly string diretorio = Directory.CreateTempSubdirectory("dante-cli-").FullName;

    public void Dispose() => Directory.Delete(diretorio, recursive: true);

    // ---- ajuda, versão e parser ----

    [Theory]
    [InlineData]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("ajuda")]
    public async Task AjudaGeralVaiParaOStdoutComZeroESemConsultar(params string[] args)
    {
        var resultado = await ExecutarAsync(args);

        Assert.Equal(CodigosDeSaida.Sucesso, resultado.Codigo);
        Assert.Contains("esteira plano", resultado.Saida);
        Assert.Contains("130", resultado.Saida);
        Assert.Empty(resultado.Erros);
        Assert.Equal(0, resultado.Fonte.Chamadas);
    }

    [Theory]
    [InlineData("esteira")]
    [InlineData("esteira", "--help")]
    [InlineData("esteira", "plano", "--help")]
    [InlineData("esteira", "plano", "--repo", "@dante", "-h")]
    public async Task AjudaDoPlanoDescreveOpcoesModoLocalECodigos(params string[] args)
    {
        var resultado = await ExecutarAsync(args);

        Assert.Equal(CodigosDeSaida.Sucesso, resultado.Codigo);
        foreach (var opcao in new[] { "--repo", "--grupo", "--issue", "--sha", "--json", "dante.esteira.plano/v1", "remoto" })
            Assert.Contains(opcao, resultado.Saida);
        Assert.Empty(resultado.Erros);
        Assert.Equal(0, resultado.Fonte.Chamadas);
    }

    [Fact]
    public async Task VersaoSaiNoStdout()
    {
        var resultado = await ExecutarAsync("--version");

        Assert.Equal(CodigosDeSaida.Sucesso, resultado.Codigo);
        Assert.Matches(@"^dante \d+\.\d+\.\d+", resultado.Saida);
        Assert.Empty(resultado.Erros);
    }

    [Theory]
    [InlineData("apagar")]
    [InlineData("--verbose")]
    [InlineData("--version", "extra")]
    [InlineData("esteira", "executar")]
    [InlineData("esteira", "plano")]
    [InlineData("esteira", "plano", "--repo", "@dante")]
    [InlineData("esteira", "plano", "--grupo", "engenharia")]
    [InlineData("esteira", "plano", "--repo", "@da nte", "--grupo", "engenharia")]
    [InlineData("esteira", "plano", "--repo", "@1dante", "--grupo", "engenharia")]
    [InlineData("esteira", "plano", "--repo", "1dante", "--grupo", "engenharia")]
    [InlineData("esteira", "plano", "--repo", "@@dante", "--grupo", "engenharia")]
    [InlineData("esteira", "plano", "--repo", "", "--grupo", "engenharia")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "Engenharia")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "e")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "eng;rm -rf")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--issue", "0")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--issue", "-3")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--issue", "abc")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--issue", "99999999999")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--issue", "1e3")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--sha", "abc123")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--sha", "HEAD")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--sha")]
    [InlineData("esteira", "plano", "--repo", "--grupo", "engenharia")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--repo", "@outro", "--grupo", "engenharia")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--json", "--json")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--json=true")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "359")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--verbose")]
    [InlineData("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--Repo", "@x")]
    public async Task UsoInvalidoSaiComDoisSemStdoutESemConsultar(params string[] args)
    {
        var resultado = await ExecutarAsync(args);

        Assert.Equal(CodigosDeSaida.UsoInvalido, resultado.Codigo);
        Assert.Empty(resultado.Saida);
        Assert.StartsWith("erro: ", resultado.Erros);
        Assert.Contains("--help", resultado.Erros);
        Assert.Equal(0, resultado.Fonte.Chamadas);
    }

    // Credencial nunca entra por argumento, e o valor recebido nunca volta ao terminal, em nenhuma forma.
    [Theory]
    [InlineData("--connection-string", "Host=db;Password=Segredo-Do-Banco-123")]
    [InlineData("--github-token", "ghp_ValorSecretoDoTokenGitHub1234567890")]
    [InlineData("--secret", "Segredo-Do-Banco-123")]
    [InlineData("--token", "Segredo-Do-Banco-123")]
    [InlineData("--password", "Segredo-Do-Banco-123")]
    [InlineData("--Connection-String", "Segredo-Do-Banco-123")]
    public async Task OpcaoDeCredencialERecusadaSemEcoarOValor(string opcao, string valor)
    {
        foreach (var args in new[]
                 {
                     new[] { "esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", opcao, valor },
                     new[] { "esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", $"{opcao}={valor}" }
                 })
        {
            var resultado = await ExecutarAsync(args);

            Assert.Equal(CodigosDeSaida.UsoInvalido, resultado.Codigo);
            Assert.Contains("credenciais nunca entram por argumento", resultado.Erros);
            Assert.DoesNotContain("Segredo", resultado.Erros + resultado.Saida);
            Assert.DoesNotContain("ghp_", resultado.Erros + resultado.Saida);
            Assert.Equal(0, resultado.Fonte.Chamadas);
        }
    }

    [Theory]
    [InlineData("--repo", "Segredo-Do-Banco-123")]
    [InlineData("--grupo", "Segredo-Do-Banco-123")]
    [InlineData("--issue", "Segredo-Do-Banco-123")]
    [InlineData("--sha", "Segredo-Do-Banco-123")]
    [InlineData("--desconhecida=Segredo-Do-Banco-123", null)]
    [InlineData("Segredo-Do-Banco-123", null)]
    [InlineData("--\u001b[31mSegredo-Do-Banco-123", null)]
    public async Task ValorInvalidoNuncaEEcoado(string primeiro, string? segundo)
    {
        var args = new List<string> { "esteira", "plano" };
        if (primeiro != "--repo") args.AddRange(["--repo", "@dante"]);
        if (primeiro != "--grupo") args.AddRange(["--grupo", "engenharia"]);
        args.Add(primeiro);
        if (segundo is not null) args.Add(segundo);

        var resultado = await ExecutarAsync(args.ToArray());

        Assert.Equal(CodigosDeSaida.UsoInvalido, resultado.Codigo);
        Assert.DoesNotContain("Segredo", resultado.Erros);
        Assert.DoesNotContain('\u001b', resultado.Erros);
    }

    [Fact]
    public void ArgumentosValidosViramOPedidoDaApplicationNormalizado()
    {
        var comando = AnalisadorDeArgumentos.Analisar(["esteira", "plano", "--repo", "@Dante", "--grupo", "engenharia",
            "--issue=#359", "--sha", " " + Sha.ToUpperInvariant().Replace('1', 'A') + " ", "--json"]);

        var plano = Assert.IsType<ComandoDaCli.PlanoDaEsteira>(comando);
        Assert.Equal(new PedidoDoPlanoDaEsteiraDto("@dante", "engenharia", 359, Sha.Replace('1', 'a')), plano.Pedido);
        Assert.True(plano.Json);

        // O @ é opcional (no PowerShell, @dante sem aspas é splatting).
        var minimo = Assert.IsType<ComandoDaCli.PlanoDaEsteira>(AnalisadorDeArgumentos.Analisar(
            ["esteira", "plano", "--grupo=engenharia", "--repo=Dante"]));
        Assert.Equal(new PedidoDoPlanoDaEsteiraDto("@dante", "engenharia"), minimo.Pedido);
        Assert.False(minimo.Json);
        // SHA-256 (64) também é SHA completo.
        Assert.IsType<ComandoDaCli.PlanoDaEsteira>(AnalisadorDeArgumentos.Analisar(
            ["esteira", "plano", "--repo", "@dante", "--grupo", "engenharia", "--sha", Hash]));
    }

    // ---- saída e códigos ----

    [Fact]
    public async Task PlanoAguardandoAutorizacaoSaiEmTextoComTudoOQueAIssuePedeEZero()
    {
        var resultado = await ExecutarAsync(Fonte(Plano(SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana)),
            "esteira", "plano", "--repo", "@app", "--grupo", "eng", "--issue", "7");

        Assert.Equal(CodigosDeSaida.Sucesso, resultado.Codigo);
        Assert.Empty(resultado.Erros);
        Assert.Equal(new PedidoDoPlanoDaEsteiraDto("@app", "eng", 7), resultado.Fonte.Pedidos.Single());
        foreach (var esperado in new[]
                 {
                     "AGUARDANDO AUTORIZAÇÃO HUMANA", "#7 (ID 7007)", "dono/app (ID 42", $"main @ {Sha}",
                     $"Hash da identidade:  {Hash}", "eng v3", "Implementador:       dev", "Revisor:             rev",
                     "codex-dev (Codex v1)", "cota Disponivel (10%)", "Bloqueios:           nenhum"
                 })
            Assert.Contains(esperado, resultado.Saida);
        foreach (var letra in "abcdefgh") Assert.Contains($"[{letra}] ", resultado.Saida);
    }

    [Fact]
    public async Task PlanoBloqueadoSaiCompletoComTresEOsBloqueios()
    {
        var resultado = await ExecutarAsync(Fonte(Plano(SituacaoDoPlanoDaEsteira.Bloqueado)),
            "esteira", "plano", "--repo", "@app", "--grupo", "eng");

        Assert.Equal(CodigosDeSaida.PlanoBloqueado, resultado.Codigo);
        Assert.Contains("BLOQUEADO", resultado.Saida);
        Assert.Contains("Bloqueios:           c", resultado.Saida);
        Assert.Empty(resultado.Erros);

        var json = await ExecutarAsync(Fonte(Plano(SituacaoDoPlanoDaEsteira.Bloqueado)),
            "esteira", "plano", "--repo", "@app", "--grupo", "eng", "--json");
        Assert.Equal(CodigosDeSaida.PlanoBloqueado, json.Codigo);
        using var documento = JsonDocument.Parse(json.Saida);
        Assert.Equal("Bloqueado", documento.RootElement.GetProperty("situacao").GetString());
        Assert.Equal(["c"], documento.RootElement.GetProperty("bloqueadores").EnumerateArray().Select(e => e.GetString()));
    }

    // O formato v1 é contrato: as chaves, a ordem dos gates e os tipos não mudam sem versão nova.
    [Fact]
    public async Task JsonV1TemFormatoEstavelESoDadosNoStdout()
    {
        var resultado = await ExecutarAsync(Fonte(Plano(SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana)),
            "esteira", "plano", "--repo", "@app", "--grupo", "eng", "--issue", "7", "--json");

        Assert.Equal(CodigosDeSaida.Sucesso, resultado.Codigo);
        Assert.Empty(resultado.Erros);
        Assert.All(resultado.Saida, c => Assert.True(c < 128, "o JSON sai em ASCII puro"));
        using var documento = JsonDocument.Parse(resultado.Saida);
        var raiz = documento.RootElement;
        Assert.Equal(
        [
            "formato", "sombra", "situacao", "obtidoEm", "pedido", "hashDaIdentidade", "repositorio", "politica", "selecao",
            "issue", "grupo", "implementador", "revisor", "agentes", "etapas", "gates", "bloqueadores", "riscos"
        ], raiz.EnumerateObject().Select(p => p.Name));
        Assert.Equal("dante.esteira.plano/v1", raiz.GetProperty("formato").GetString());
        Assert.True(raiz.GetProperty("sombra").GetBoolean());
        Assert.Equal("AguardandoAutorizacaoHumana", raiz.GetProperty("situacao").GetString());
        Assert.Equal(Hash, raiz.GetProperty("hashDaIdentidade").GetString());
        Assert.Equal(["repositorio", "grupo", "issue", "shaBaseEsperado"],
            raiz.GetProperty("pedido").EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Null, raiz.GetProperty("pedido").GetProperty("shaBaseEsperado").ValueKind);
        var issue = raiz.GetProperty("issue");
        Assert.Equal((7, 7007L, Sha), (issue.GetProperty("numero").GetInt32(), issue.GetProperty("id").GetInt64(),
            issue.GetProperty("shaBase").GetString()));
        Assert.Equal(["alias", "nomeCompleto", "id", "conexao", "branchPadrao", "shaBase"],
            raiz.GetProperty("repositorio").EnumerateObject().Select(p => p.Name));
        Assert.Equal(("eng", 3), (raiz.GetProperty("grupo").GetProperty("nome").GetString(),
            raiz.GetProperty("grupo").GetProperty("versao").GetInt32()));
        Assert.Equal(("dev", "rev"), (raiz.GetProperty("implementador").GetString(), raiz.GetProperty("revisor").GetString()));
        var gates = raiz.GetProperty("gates").EnumerateArray().ToArray();
        Assert.Equal(["a", "b", "c", "d", "e", "f", "g", "h"], gates.Select(g => g.GetProperty("letra").GetString()));
        Assert.Equal(["letra", "gate", "nome", "situacao", "bloqueia", "motivo"], gates[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal("GitHubAppDeLeitura", gates[0].GetProperty("gate").GetString());
        Assert.Equal(["a", "b"], raiz.GetProperty("etapas")[0].GetProperty("gates").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(DateTimeOffset.Parse("2026-12-02T10:00:00Z"), raiz.GetProperty("obtidoEm").GetDateTimeOffset());
        Assert.Empty(raiz.GetProperty("bloqueadores").EnumerateArray());
        // A referência da credencial da conexão nunca faz parte do formato.
        Assert.DoesNotContain("secret://", resultado.Saida);
    }

    // Texto lido de fora (título, motivo, mensagem) não forja linhas nem cores no terminal e não expõe segredo.
    [Fact]
    public async Task TextoHostilESegredosSaoSanitizadosNoTextoENoJson()
    {
        var plano = Plano(SituacaoDoPlanoDaEsteira.Bloqueado) with
        {
            Issue = Plano(SituacaoDoPlanoDaEsteira.Bloqueado).Issue! with
            {
                Titulo = "Título \u001b[31mvermelho\u001b[0m\nSituação: AGUARDANDO\u202E ghp_TokenVazadoNoTitulo1234567890"
            },
            Gates = Gates(GateDaEsteira.AgenteEscritor, "Falhou com Host=db;Password=SenhaVazada;\r\nBearer abcdefghijklmnop " +
                "sk-ant-ChaveVazadaDoProvider123456 -----BEGIN RSA PRIVATE KEY-----\nMIIEow\n-----END RSA PRIVATE KEY-----")
        };

        foreach (var json in new[] { false, true })
        {
            var args = new List<string> { "esteira", "plano", "--repo", "@app", "--grupo", "eng" };
            if (json) args.Add("--json");
            var resultado = await ExecutarAsync(Fonte(plano), args.ToArray());

            Assert.Equal(CodigosDeSaida.PlanoBloqueado, resultado.Codigo);
            var texto = json ? string.Join("\n", Textos(JsonDocument.Parse(resultado.Saida).RootElement)) : resultado.Saida;
            foreach (var vazado in new[] { "TokenVazado", "SenhaVazada", "abcdefghijklmnop", "ChaveVazada", "MIIEow" })
                Assert.DoesNotContain(vazado, texto);
            Assert.Contains(SanitizacaoDoPlano.Redigido, texto);
            Assert.DoesNotContain('\u001b', texto);
            Assert.DoesNotContain('\u202E', texto);
            if (!json)
            {
                // Uma linha só para o título: o "\n" do dado não criou uma linha "Situação:" falsa.
                Assert.Single(resultado.Saida.Split('\n'), linha => linha.StartsWith("Situação:", StringComparison.Ordinal));
                Assert.Contains("Título [31mvermelho[0m Situação: AGUARDANDO", texto);
            }
        }
    }

    [Fact]
    public async Task ConfiguracaoInvalidaSaiComQuatroSemExporODetalhe()
    {
        var fonte = new FonteFalsa(_ => throw new ConfiguracaoLocalInvalidaException("SandboxDeSo",
            new ArgumentException("Host=db;Password=SenhaDoDetalhe em /home/dono/.config")));

        var resultado = await ExecutarAsync(fonte, "esteira", "plano", "--repo", "@app", "--grupo", "eng", "--json");

        Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, resultado.Codigo);
        Assert.Empty(resultado.Saida);
        Assert.Contains("configuração local do host inválida (SandboxDeSo)", resultado.Erros);
        Assert.DoesNotContain("SenhaDoDetalhe", resultado.Erros);
        Assert.DoesNotContain("/home/dono", resultado.Erros);
    }

    [Fact]
    public async Task FalhaInternaSaiComUmSemExporAExcecao()
    {
        var fonte = new FonteFalsa(_ => throw new InvalidOperationException("Npgsql: Password=SenhaDaExcecao falhou"));

        var resultado = await ExecutarAsync(fonte, "esteira", "plano", "--repo", "@app", "--grupo", "eng");

        Assert.Equal(CodigosDeSaida.FalhaInterna, resultado.Codigo);
        Assert.Empty(resultado.Saida);
        Assert.StartsWith("erro: falha interna", resultado.Erros);
        Assert.DoesNotContain("SenhaDaExcecao", resultado.Erros);
        Assert.DoesNotContain("Npgsql", resultado.Erros);
    }

    [Fact]
    public async Task InterrupcaoSaiComCentoETrinta()
    {
        using var cancelamento = new CancellationTokenSource();
        var fonte = new FonteFalsa(async token =>
        {
            await cancelamento.CancelAsync();
            token.ThrowIfCancellationRequested();
            return Plano(SituacaoDoPlanoDaEsteira.Bloqueado);
        });
        var saida = new StringWriter();
        var erros = new StringWriter();

        var codigo = await new AplicacaoDaCli(fonte, saida, erros).ExecutarAsync(
            ["esteira", "plano", "--repo", "@app", "--grupo", "eng"], cancelamento.Token);

        Assert.Equal(CodigosDeSaida.Cancelado, codigo);
        Assert.Empty(saida.ToString());
        Assert.Contains("interrompida", erros.ToString());
    }

    [Fact]
    public void CodigosDeSaidaSaoOsPublicados()
    {
        Assert.Equal((0, 1, 2, 3, 4, 130), (CodigosDeSaida.Sucesso, CodigosDeSaida.FalhaInterna, CodigosDeSaida.UsoInvalido,
            CodigosDeSaida.PlanoBloqueado, CodigosDeSaida.ConfiguracaoInvalida, CodigosDeSaida.Cancelado));
        // #362: os códigos do modo remoto são novos; os anteriores não mudaram de número.
        Assert.Equal((5, 6), (CodigosDeSaida.AutenticacaoRecusada, CodigosDeSaida.FalhaRemota));
    }

    // ---- composição local ----

    // Sem banco, conexão de código, política e cadastro: tudo não configurado, sem rede e sem processo, pela mesma
    // composição que o executável usa.
    [Fact]
    public async Task ComposicaoLocalSemBancoNemAppFicaNaoConfiguradaSemRedeNemProcesso()
    {
        var lancador = new LancadorQueConta();
        var fonte = new FonteLocalDoPlanoDaEsteira(Configuracao(), diretorio, services => services
            .AddSingleton(new RepositoryRegistry(Path.Combine(diretorio, "r.json")))
            .Replace(ServiceDescriptor.Singleton<IInteractiveAgentProcessLauncher>(lancador)));

        var resultado = await ExecutarAsync(fonte, "esteira", "plano", "--repo", "@app", "--grupo", "eng", "--issue", "7",
            "--json");

        Assert.Equal(CodigosDeSaida.PlanoBloqueado, resultado.Codigo);
        Assert.Empty(resultado.Erros);
        using var documento = JsonDocument.Parse(resultado.Saida);
        var gates = documento.RootElement.GetProperty("gates").EnumerateArray()
            .ToDictionary(g => g.GetProperty("letra").GetString()!, g => g.GetProperty("situacao").GetString());
        Assert.Equal(("Indeterminado", "NaoConfigurado", "NaoConfigurado", "NaoConfigurado", "Bloqueado"),
            (gates["a"], gates["b"], gates["c"], gates["d"], gates["e"]));
        Assert.Equal(["Pendente", "Pendente", "Pendente"], new[] { gates["f"], gates["g"], gates["h"] });
        Assert.Equal(JsonValueKind.Null, documento.RootElement.GetProperty("issue").ValueKind);
        Assert.Equal(0, lancador.Chamadas);
    }

    // O confinamento de escrita é o do host, conferido pela mesma composição do sandbox do Worker; um opt-in inválido
    // recusa a consulta (código 4), como recusaria a inicialização do Worker.
    [Theory]
    [InlineData("talvez")]
    [InlineData("true")]
    public async Task SandboxDoHostInvalidoRecusaComQuatro(string habilitado)
    {
        var fonte = new FonteLocalDoPlanoDaEsteira(Configuracao(new()
        {
            ["SandboxDeSo:Habilitado"] = habilitado,
            ["SandboxDeSo:Bubblewrap"] = Path.Combine(diretorio, "nao-existe", "bwrap")
        }), diretorio, services => services
            .AddSingleton(new RepositoryRegistry(Path.Combine(diretorio, "r.json")))
            .Replace(ServiceDescriptor.Singleton<IInteractiveAgentProcessLauncher>(new LancadorQueConta())));

        var resultado = await ExecutarAsync(fonte, "esteira", "plano", "--repo", "@app", "--grupo", "eng");

        Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, resultado.Codigo);
        Assert.Empty(resultado.Saida);
        Assert.Contains("(SandboxDeSo)", resultado.Erros);
        Assert.DoesNotContain(diretorio, resultado.Erros);
    }

    // ---- o executável real, como processo filho ----

    [Fact]
    public async Task ExecutavelRealSeparaStdoutEStderrComCodigosEstaveis()
    {
        var versao = await ProcessoAsync("--version");
        Assert.Equal(0, versao.Codigo);
        Assert.Matches(@"^dante \d+\.\d+\.\d+", versao.Saida);
        Assert.Empty(versao.Erros);

        var ajuda = await ProcessoAsync("esteira", "plano", "--help");
        Assert.Equal(0, ajuda.Codigo);
        Assert.Contains("--json", ajuda.Saida);

        // Aspas e espaços chegam como um argumento só (o shell separa; a CLI não reinterpreta).
        var invalido = await ProcessoAsync("esteira", "plano", "--repo", "@dante x", "--grupo", "engenharia");
        Assert.Equal(2, invalido.Codigo);
        Assert.Empty(invalido.Saida);
        Assert.StartsWith("erro: --repo inválida", invalido.Erros);

        var credencial = await ProcessoAsync("esteira", "plano", "--repo", "@dante", "--grupo", "engenharia",
            "--github-token=ghp_ValorSecretoDoTokenGitHub1234567890");
        Assert.Equal(2, credencial.Codigo);
        Assert.DoesNotContain("ghp_", credencial.Erros + credencial.Saida);
    }

    // ---- apoio ----

    // Todas as strings do JSON, já decodificadas (um \u001b escapado também conta).
    private static IEnumerable<string> Textos(JsonElement elemento) => elemento.ValueKind switch
    {
        JsonValueKind.String => [elemento.GetString()!],
        JsonValueKind.Object => elemento.EnumerateObject().SelectMany(p => Textos(p.Value)),
        JsonValueKind.Array => elemento.EnumerateArray().SelectMany(Textos),
        _ => []
    };

    private static async Task<(int Codigo, string Saida, string Erros)> ProcessoAsync(params string[] args)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "dante.dll");
        Assert.True(File.Exists(dll), dll);
        var inicio = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host
            ? host : "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        inicio.ArgumentList.Add(dll);
        foreach (var arg in args) inicio.ArgumentList.Add(arg);
        using var processo = Process.Start(inicio)!;
        var saida = processo.StandardOutput.ReadToEndAsync();
        var erros = processo.StandardError.ReadToEndAsync();
        using var limite = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await processo.WaitForExitAsync(limite.Token);
        return (processo.ExitCode, await saida, await erros);
    }

    private IConfiguration Configuracao(Dictionary<string, string?>? extra = null)
    {
        var valores = new Dictionary<string, string?>
        {
            [PoliticasDaEsteiraEmArquivo.ChaveDoDiretorio] = Path.Combine(diretorio, "sem-politicas")
        };
        foreach (var (chave, valor) in extra ?? []) valores[chave] = valor;
        return new ConfigurationBuilder().AddInMemoryCollection(valores).Build();
    }

    private static Task<Resultado> ExecutarAsync(params string[] args) =>
        ExecutarAsync(new FonteFalsa(_ => throw new InvalidOperationException("não deveria consultar")), args);

    private static async Task<Resultado> ExecutarAsync(FonteFalsa fonte, params string[] args)
    {
        var saida = new StringWriter();
        var erros = new StringWriter();
        var codigo = await new AplicacaoDaCli(fonte, saida, erros).ExecutarAsync(args);
        return new Resultado(codigo, saida.ToString(), erros.ToString(), fonte);
    }

    private static async Task<Resultado> ExecutarAsync(IFonteDoPlanoDaEsteira fonte, params string[] args)
    {
        var saida = new StringWriter();
        var erros = new StringWriter();
        var codigo = await new AplicacaoDaCli(fonte, saida, erros).ExecutarAsync(args);
        return new Resultado(codigo, saida.ToString(), erros.ToString(), new FonteFalsa(_ => throw new NotSupportedException()));
    }

    private static FonteFalsa Fonte(PlanoDaEsteiraDto plano) => new(_ => Task.FromResult(plano));

    // Um plano completo como a Application o devolveria: Issue #7 em dono/app, grupo eng v3, dev (Codex) e rev.
    internal static PlanoDaEsteiraDto Plano(SituacaoDoPlanoDaEsteira situacao)
    {
        var conexao = new ConexaoDeCodigo("dante", "secret://host/DANTE_GITHUB_APP_DANTE");
        var repositorio = new RepositorioDeCodigo("@app", "dono/app", 42, conexao);
        var obtido = DateTimeOffset.Parse("2026-12-02T10:00:00Z");
        var identidade = new IdentidadeDaCandidata(repositorio, 7, 7007, obtido, "main", Sha, 1, Hash);
        var autor = new UsuarioDeCodigoDto(1001, "dono", true);
        var cota = new LeituraDeCota(SituacaoDaCota.Disponivel, 10m, "sessão", null, obtido, "cota disponível");
        return new PlanoDaEsteiraDto
        {
            Pedido = new PedidoDoPlanoDaEsteiraDto("@app", "eng", 7),
            ObtidoEm = obtido,
            Situacao = situacao,
            Selecao = new SelecaoDeCandidatasDto
            {
                Alias = "@app",
                Situacao = SituacaoDaSelecao.Concluida,
                ObtidaEm = obtido,
                Base = new RepositorioNoProvedorDto(repositorio, "main", Sha, obtido),
                VersaoDaPolitica = 1,
                HashDaPolitica = Hash,
                Candidatas =
                [
                    new CandidataDaEsteiraDto { Identidade = identidade, Titulo = "Tarefa", UrlOficial = new Uri("https://github.com/dono/app/issues/7") }
                ]
            },
            Issue = new IssueDoPlanoDto(identidade, "Tarefa", new Uri("https://github.com/dono/app/issues/7"),
                ["status:ready"], [], [autor]),
            Grupo = "eng",
            VersaoDoGrupo = 3,
            HashDoGrupo = Hash,
            Agentes =
            [
                new AgenteDoPlanoDto("dev", "codex-dev", AgentKind.Codex, 1, Hash, true, ["Implementar", "Corrigir"], true,
                    OrigemDoConfinamento.SandboxDaCli, null, cota),
                new AgenteDoPlanoDto("rev", "codex-rev", AgentKind.Codex, 1, Hash, false, ["Revisar"], false, null, null, cota)
            ],
            Implementador = "dev",
            Revisor = "rev",
            Etapas =
            [
                new EtapaPrevistaDto(1, TipoDeEtapaPrevista.ReivindicarIssue, null, null, "github.reivindicar_issue",
                    [GateDaEsteira.GitHubAppDeLeitura, GateDaEsteira.PoliticaEIssueAutorizada], "Claim.")
            ],
            Gates = situacao == SituacaoDoPlanoDaEsteira.Bloqueado
                ? Gates(GateDaEsteira.AgenteEscritor, "Cota saturada.")
                : Gates(null, ""),
            Riscos = ["O plano é uma leitura."],
            HashDaIdentidade = Hash
        };
    }

    private static IReadOnlyList<GateDaEsteiraDto> Gates(GateDaEsteira? bloqueado, string motivo) =>
        Enum.GetValues<GateDaEsteira>().Select(gate => gate == bloqueado
            ? new GateDaEsteiraDto(gate, SituacaoDoGateDaEsteira.Bloqueado, motivo)
            : new GateDaEsteiraDto(gate, gate >= GateDaEsteira.CiNoHeadExato ? SituacaoDoGateDaEsteira.Pendente
                : SituacaoDoGateDaEsteira.Satisfeito, $"Gate {gate}.")).ToArray();

    private sealed record Resultado(int Codigo, string Saida, string Erros, FonteFalsa Fonte);

    private sealed class FonteFalsa(Func<CancellationToken, Task<PlanoDaEsteiraDto>> responder) : IFonteDoPlanoDaEsteira
    {
        public List<PedidoDoPlanoDaEsteiraDto> Pedidos { get; } = [];
        public int Chamadas => Pedidos.Count;

        public async Task<PlanoDaEsteiraJson.PlanoJson> PlanejarAsync(PedidoDoPlanoDaEsteiraDto pedido,
            CancellationToken cancellationToken)
        {
            Pedidos.Add(pedido);
            return PlanoDaEsteiraJson.Mapear(await responder(cancellationToken));
        }
    }

    private sealed class LancadorQueConta : IInteractiveAgentProcessLauncher
    {
        private int chamadas;
        public int Chamadas => Volatile.Read(ref chamadas);

        public Task<InteractiveAgentProcess> StartAsync(AgentProcessRequest request, Func<string, string>? redactOutput = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref chamadas);
            throw new AgentProcessStartException("A CLI não lança processos de agente.");
        }
    }
}
