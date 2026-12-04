using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Cli;
using Dante.Cli.Argumentos;
using Dante.Cli.Cadastro;
using Dante.Cli.Transporte;
using Dante.Domain.Agentes;
using Dante.Domain.Grupos;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #373: cadastro administrativo local pela CLI, sem banco. Gramática fechada (só criar agente, criar grupo, ativar grupo e
// listar; nada de --modo, credencial, editar ou forçar), só no modo local, e toda conferência de destino, conexão, autor
// e JSON de entrada antes de compor qualquer serviço: nenhuma conexão é aberta e nenhum valor de configuração, senha ou
// ID de autor aparece no terminal. A auditoria local fica em diretório 700 e arquivo 600. A WebApi não ganha rota nem
// dependência de cadastro.
public sealed class CadastroLocalTests : IDisposable
{
    private const string Segredo = "segredo-do-banco-373";
    private const long Dono = 424242;
    private const string Conexao = $"Host=127.0.0.1;Port=55434;Database=dante_lab_e4;Username=lab_cadastro;Password={Segredo}";
    private const string Destino = "127.0.0.1:55434/dante_lab_e4";
    private readonly string diretorio = Directory.CreateTempSubdirectory("dante-cadastro-local-").FullName;

    public void Dispose() => Directory.Delete(diretorio, recursive: true);

    // ---- ajuda e gramática ----

    [Theory]
    [InlineData("cadastro")]
    [InlineData("cadastro", "--help")]
    [InlineData("cadastro", "agente", "criar", "-h")]
    [InlineData("cadastro", "grupo", "ativar", "--help")]
    public async Task AjudaDoCadastroDescreveComandosConfiguracaoECodigo7(params string[] args)
    {
        var resultado = await ExecutarAsync(args);

        Assert.Equal(CodigosDeSaida.Sucesso, resultado.Codigo);
        foreach (var trecho in new[] { "agente criar", "grupo criar", "grupo ativar", "listar", "--autor", "--banco",
                     "ConnectionStrings__Dante", "CadastroLocal__BancosPermitidos", "5432", "cadastro-local.jsonl" })
            Assert.Contains(trecho, resultado.Saida);
        Assert.Empty(resultado.Erros);
        Assert.Equal(0, resultado.Composicoes);
        Assert.Contains("7    cadastro recusado", (await ExecutarAsync("--help")).Saida);
    }

    [Fact]
    public void GramaticaReconheceAsQuatroOperacoesComOsValoresInformados()
    {
        Assert.Equal(new ComandoDaCli.CadastroAgenteCriar("a.json", "dono", Destino, false),
            AnalisadorDeArgumentos.Analisar(["cadastro", "agente", "criar", "--arquivo", "a.json", "--autor", "dono", "--banco", Destino]));
        Assert.Equal(new ComandoDaCli.CadastroGrupoCriar("g.json", "dono", Destino, true),
            AnalisadorDeArgumentos.Analisar(["cadastro", "grupo", "criar", "--arquivo=g.json", "--autor=dono", "--banco", Destino, "--json"]));
        Assert.Equal(new ComandoDaCli.CadastroGrupoAtivar("engenharia", 2, "0123456789ab", "dono", Destino, false),
            AnalisadorDeArgumentos.Analisar(["cadastro", "grupo", "ativar", "engenharia", "--versao", "2", "--hash", "0123456789ab",
                "--autor", "dono", "--banco", Destino]));
        Assert.Equal(new ComandoDaCli.CadastroListar(true, Destino, true),
            AnalisadorDeArgumentos.Analisar(["cadastro", "listar", "--banco", Destino, "--arquivados", "--json"]));
    }

    [Theory]
    [InlineData("cadastro", "agente", "editar")]
    [InlineData("cadastro", "grupo", "arquivar", "eng")]
    [InlineData("cadastro", "grupo", "desativar", "eng")]
    [InlineData("cadastro", "agente", "criar", "--arquivo", "a.json", "--autor", "dono")]
    [InlineData("cadastro", "agente", "criar", "--arquivo", "a.json", "--banco", Destino)]
    [InlineData("cadastro", "agente", "criar", "--autor", "dono", "--banco", Destino)]
    [InlineData("cadastro", "listar")]
    [InlineData("cadastro", "listar", "--banco", Destino, "--autor", "dono")]
    [InlineData("cadastro", "grupo", "ativar", "--versao", "1")]
    [InlineData("cadastro", "grupo", "ativar", "eng", "--versao", "0", "--hash", "x", "--autor", "d", "--banco", Destino)]
    [InlineData("cadastro", "grupo", "ativar", "eng", "--versao", "um", "--hash", "x", "--autor", "d", "--banco", Destino)]
    [InlineData("cadastro", "grupo", "ativar", "eng", "--versao", "1", "--autor", "d", "--banco", Destino)]
    [InlineData("cadastro", "agente", "criar", "--arquivo", "a.json", "--arquivo", "b.json", "--autor", "d", "--banco", Destino)]
    [InlineData("cadastro", "agente", "criar", "--arquivo", "a.json", "--autor", "d", "--banco", Destino, "--arquivados")]
    [InlineData("cadastro", "agente", "criar", "--arquivo", "a.json", "--autor", "d", "--banco", Destino, "--force")]
    [InlineData("cadastro", "agente", "criar", "a.json", "--autor", "d", "--banco", Destino)]
    [InlineData("cadastro", "listar", "--banco", Destino, "--modo", "local")]
    [InlineData("cadastro", "listar", "--banco", Destino, "--modo=remoto")]
    public async Task UsoInvalidoSai2SemComporNemLerConfiguracao(params string[] args)
    {
        var resultado = await ExecutarAsync(args);

        Assert.Equal(CodigosDeSaida.UsoInvalido, resultado.Codigo);
        Assert.Empty(resultado.Saida);
        Assert.Contains("dante cadastro --help", resultado.Erros);
        Assert.Equal(0, resultado.Composicoes);
    }

    [Theory]
    [InlineData("--connection-string")]
    [InlineData("--password")]
    [InlineData("--token")]
    [InlineData("--senha")]
    public async Task CredencialPorArgumentoERecusadaSemEcoarOValor(string opcao)
    {
        var resultado = await ExecutarAsync("cadastro", "listar", "--banco", Destino, $"{opcao}={Segredo}");

        Assert.Equal(CodigosDeSaida.UsoInvalido, resultado.Codigo);
        Assert.Contains("credenciais nunca entram por argumento", resultado.Erros);
        Assert.DoesNotContain(Segredo, resultado.Erros);
        Assert.Equal(0, resultado.Composicoes);
    }

    [Theory]
    [InlineData("remoto")]
    [InlineData("qualquer")]
    public async Task DanteModoDiferenteDeLocalRecusaOCadastroSemCairParaOLocal(string modo)
    {
        var resultado = await ExecutarAsync(new Dictionary<string, string?> { ["DANTE_MODO"] = modo }, "cadastro", "listar", "--banco", Destino);

        Assert.Equal(CodigosDeSaida.UsoInvalido, resultado.Codigo);
        Assert.Contains("o cadastro só existe no modo local", resultado.Erros);
        Assert.Equal(0, resultado.Composicoes);
        Assert.Equal(0, resultado.Fontes);
    }

    // ---- destino e conexão: tudo antes de compor ----

    public static TheoryData<string, string?, string?, string?, string> DestinosRecusados() => new()
    {
        { Destino, null, null, Destino, "não está no ambiente" },
        { Destino, Conexao, Conexao, Destino, "vem só do ambiente" },
        { Destino, Conexao, null, null, "CadastroLocal:BancosPermitidos" },
        { Destino, Conexao, null, "", "CadastroLocal:BancosPermitidos" },
        { Destino, Conexao, null, "127.0.0.1:55434/outro", "CadastroLocal:BancosPermitidos" },
        { "127.0.0.1:55434/outro", Conexao, null, "127.0.0.1:55434/outro", "não confere" },
        { "localhost:55434/dante_lab_e4", Conexao, null, "localhost:55434/dante_lab_e4", "não confere" },
        { "127.0.0.1:5432/dante_brain", Conexao.Replace("55434", "5432"), null, "127.0.0.1:5432/dante_brain", "5432" },
        { Destino, Conexao.Replace("Port=55434;", "Port=5432;"), null, Destino + ",127.0.0.1:5432/dante_lab_e4", "5432" },
        { Destino, Conexao.Replace("Port=55434;", ""), null, Destino, "5432" },
        { Destino, Conexao.Replace("Host=127.0.0.1", "Host=/tmp"), null, Destino, "verificável" },
        { "/tmp:55434/dante_lab_e4", Conexao.Replace("Host=127.0.0.1", "Host=/tmp"), null, Destino, "--banco inválida" },
        { Destino, Conexao.Replace("Host=127.0.0.1", "Host=127.0.0.1,10.0.0.1"), null, Destino, "verificável" },
        { "127.0.0.1/dante_lab_e4", Conexao, null, Destino, "--banco inválida" },
        { "127.0.0.1:porta/dante_lab_e4", Conexao, null, Destino, "--banco inválida" },
        { Destino, "isto não é uma conexão", null, Destino, "malformada" }
    };

    [Theory]
    [MemberData(nameof(DestinosRecusados))]
    public async Task DestinoNaoConferidoSai4SemConexaoESemExporConfiguracao(string banco, string? doAmbiente,
        string? doArquivo, string? permitidos, string motivo)
    {
        var ambiente = Ambiente();
        ambiente["ConnectionStrings:Dante"] = doAmbiente;
        ambiente["CadastroLocal:BancosPermitidos"] = permitidos;
        var arquivo = new Dictionary<string, string?> { ["ConnectionStrings:Dante"] = doArquivo };

        foreach (var args in new[]
                 {
                     new[] { "cadastro", "listar", "--banco", banco },
                     ["cadastro", "agente", "criar", "--arquivo", Agente(), "--autor", "dono", "--banco", banco],
                     ["cadastro", "grupo", "ativar", "eng", "--versao", "1", "--hash", "0123456789ab", "--autor", "dono", "--banco", banco]
                 })
        {
            var resultado = await ExecutarAsync(args, ambiente, arquivo);

            Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, resultado.Codigo);
            Assert.Contains(motivo, resultado.Erros);
            Assert.DoesNotContain(Segredo, resultado.Erros + resultado.Saida);
            Assert.DoesNotContain("lab_cadastro", resultado.Erros + resultado.Saida);
            Assert.Empty(resultado.Saida);
            Assert.Equal(0, resultado.Composicoes);
        }
        Assert.False(File.Exists(Auditoria()));
    }

    // ---- autor: allowlist local conferida contra a do proprietário ----

    public static TheoryData<string, string?, string?> AutoresRecusados() => new()
    {
        { "dono", null, $"{Dono}" },
        { "outro", $"{Dono}", $"{Dono}" },
        { "dono", "abc", $"{Dono}" },
        { "dono", "-5", $"{Dono}" },
        { "dono", $"{Dono}", null },
        { "dono", $"{Dono}", "" },
        { "dono", $"{Dono}", "777" },
        { "dono", $"{Dono}", $"{Dono},abc" },
        { "dono", $"{Dono}", $"{Dono},-1" }
    };

    [Theory]
    [MemberData(nameof(AutoresRecusados))]
    public async Task AutorForaDasAllowlistsSai4SemConexaoESemMostrarIds(string apelido, string? id, string? proprietarios)
    {
        var ambiente = Ambiente();
        ambiente["CadastroLocal:Autores:dono:Id"] = id;
        ambiente["Telegram:AllowedUserIds"] = proprietarios;

        foreach (var args in new[]
                 {
                     new[] { "cadastro", "agente", "criar", "--arquivo", Agente(), "--autor", apelido, "--banco", Destino },
                     ["cadastro", "grupo", "criar", "--arquivo", Agente(), "--autor", apelido, "--banco", Destino],
                     ["cadastro", "grupo", "ativar", "eng", "--versao", "1", "--hash", "0123456789ab", "--autor", apelido, "--banco", Destino]
                 })
        {
            var resultado = await ExecutarAsync(args, ambiente);

            Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, resultado.Codigo);
            Assert.DoesNotContain($"{Dono}", resultado.Erros);
            Assert.DoesNotContain("777", resultado.Erros);
            Assert.DoesNotContain(Segredo, resultado.Erros);
            Assert.Equal(0, resultado.Composicoes);
        }
        Assert.False(File.Exists(Auditoria()));
    }

    [Theory]
    [InlineData("42", null, true)]
    [InlineData("", "42", false)]
    [InlineData("42,inválido", "42", false)]
    [InlineData("99", "42", false)]
    public void ListaDeProprietariosDaCliTemPrecedenciaSobreTelegram(string local, string? telegram, bool autorizado)
    {
        var configuracao = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CadastroLocal:Autores:dono:Id"] = "42",
            ["CadastroLocal:ProprietariosPermitidos"] = local,
            ["Telegram:AllowedUserIds"] = telegram
        }).Build();

        if (autorizado)
            Assert.Equal(42L, ConfiguracaoDoCadastroLocal.ConferirAutor(configuracao, "dono").Id);
        else
            Assert.Throws<CadastroLocalRecusadoException>(() => ConfiguracaoDoCadastroLocal.ConferirAutor(configuracao, "dono"));
    }

    [Fact]
    public void AutorDaAllowlistLocalPresenteNaDoProprietarioEAceitoSemDiferenciarCaixaDoApelido()
    {
        var configuracao = new ConfigurationBuilder().AddInMemoryCollection(Ambiente()).Build();

        Assert.Equal(new AutorDoCadastro("dono", Dono), ConfiguracaoDoCadastroLocal.ConferirAutor(configuracao, "DONO"));
    }

    // ---- JSON de entrada: estrito, antes de compor ----

    public static TheoryData<string, string> EntradasInvalidas() => new()
    {
        { """{"handle":"x","configuracao":{"driver":"Codex"},"idDoAutor":1}""", "$.idDoAutor" },
        { """{"handle":"x","configuracao":{"driver":"Codex","senha":"s"}}""", "$.configuracao.senha" },
        { """{"handle":"x","configuracao":{"driver":0}}""", "$.configuracao.driver" },
        { """{"handle":"x","configuracao":{"driver":"Codex","capacidades":null}}""", "$.configuracao.capacidades" },
        { """{"handle":"x","configuracao":{"driver":"Codex"}, /* c */ "nome":"n"}""", "não é um JSON válido" },
        { """{"handle":"x"}""", "não é um JSON válido" },
        { """[1,2]""", "não é um JSON válido" },
        { "null", "vazio" },
        { "{", "não é um JSON válido" }
    };

    [Theory]
    [MemberData(nameof(EntradasInvalidas))]
    public async Task EntradaForaDoContratoSai2SemConexao(string conteudo, string motivo)
    {
        var caminho = Path.Combine(diretorio, "entrada.json");
        File.WriteAllText(caminho, conteudo);

        var resultado = await ExecutarAsync(["cadastro", "agente", "criar", "--arquivo", caminho, "--autor", "dono", "--banco", Destino],
            Ambiente());

        Assert.Equal(CodigosDeSaida.UsoInvalido, resultado.Codigo);
        Assert.Contains(motivo, resultado.Erros);
        Assert.DoesNotContain("\"s\"", resultado.Erros);
        Assert.Equal(0, resultado.Composicoes);
        Assert.False(File.Exists(Auditoria()));
    }

    [Fact]
    public async Task ArquivoInexistenteGrandeLinkOuDiretorioSai2SemConexao()
    {
        var grande = Path.Combine(diretorio, "grande.json");
        File.WriteAllText(grande, "{\"handle\":\"" + new string('a', EntradaDoCadastro.TamanhoMaximo) + "\"}");
        var link = Path.Combine(diretorio, "link.json");
        File.CreateSymbolicLink(link, Agente());

        foreach (var caminho in new[] { Path.Combine(diretorio, "nao-existe.json"), grande, link, diretorio })
        {
            var resultado = await ExecutarAsync(["cadastro", "grupo", "criar", "--arquivo", caminho, "--autor", "dono", "--banco", Destino],
                Ambiente());

            Assert.Equal(CodigosDeSaida.UsoInvalido, resultado.Codigo);
            Assert.Equal(0, resultado.Composicoes);
        }
    }

    [Fact]
    public void EntradaValidaViraODtoDoAppServiceComOAutorDaAllowlist()
    {
        var agente = EntradaDoCadastro.Agente(Agente(), Dono);
        Assert.Equal(("codex-revisor", Dono, AgentKind.Codex, false), (agente.Handle, agente.IdDoAutor, agente.Configuracao.Driver,
            agente.Configuracao.PodeEscrever));
        Assert.Equal([CapacidadeDoAgente.Revisar], agente.Configuracao.Capacidades);
        Assert.False(EntradaDoCadastro.ConsultaOCatalogo(agente));

        var grupo = EntradaDoCadastro.Grupo(Grupo(), Dono);
        Assert.Equal(("engenharia", Dono, 1), (grupo.Nome, grupo.IdDoAutor, grupo.Configuracao.RodadasDeRevisaoMaximas));
        Assert.Equal(["implementador", "revisor"], grupo.Configuracao.Participantes.Select(p => p.Papel));
        Assert.Equal([TipoDePassoDoRoteiro.Implementar, TipoDePassoDoRoteiro.Revisar, TipoDePassoDoRoteiro.Corrigir,
            TipoDePassoDoRoteiro.AprovacaoHumana], grupo.Configuracao.Roteiro.Select(p => p.Tipo));
    }

    // ---- auditoria local ----

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void AuditoriaCriaDiretorio700EArquivo600ComIntencaoEResultadoDaOrigemCli()
    {
        var auditoria = new AuditoriaDoCadastroLocal(Auditoria());
        var operacao = auditoria.Intencao("grupo-criar", new AutorDoCadastro("dono", Dono), ConfiguracaoDoCadastroLocal.LerDestino(Destino),
            new JsonObject { ["nome"] = "engenharia" });
        auditoria.Resultado(operacao, "gravado", 0, new JsonObject { ["versao"] = 1 });

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.GetDirectoryName(Auditoria())!));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Auditoria()));
        var linhas = File.ReadAllLines(Auditoria()).Select(linha => JsonNode.Parse(linha)!.AsObject()).ToArray();
        Assert.Equal(["intencao", "resultado"], linhas.Select(l => l["fase"]!.GetValue<string>()));
        Assert.All(linhas, linha =>
        {
            Assert.Equal((AuditoriaDoCadastroLocal.Formato, "cli-local", "grupo-criar", Destino, Environment.UserName),
                (linha["formato"]!.GetValue<string>(), linha["origem"]!.GetValue<string>(), linha["operacao"]!.GetValue<string>(),
                    linha["banco"]!.GetValue<string>(), linha["usuarioDoSo"]!.GetValue<string>()));
            Assert.Equal(("dono", Dono), (linha["autor"]!["apelido"]!.GetValue<string>(), linha["autor"]!["id"]!.GetValue<long>()));
            Assert.Equal(operacao.Id.ToString("D"), linha["idDaOperacao"]!.GetValue<string>());
        });
        Assert.Equal("gravado", linhas[1]["resultado"]!["situacao"]!.GetValue<string>());
        Assert.DoesNotContain(Segredo, File.ReadAllText(Auditoria()));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void AuditoriaRecusaArquivoOuDiretorioAbertosELink()
    {
        var autor = new AutorDoCadastro("dono", Dono);
        var destino = ConfiguracaoDoCadastroLocal.LerDestino(Destino);
        var caminho = Auditoria();
        Directory.CreateDirectory(Path.GetDirectoryName(caminho)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(caminho, "");
        File.SetUnixFileMode(caminho, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        Assert.Throws<CadastroLocalRecusadoException>(() => new AuditoriaDoCadastroLocal(caminho).Intencao("x", autor, destino, []));

        File.SetUnixFileMode(caminho, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetUnixFileMode(Path.GetDirectoryName(caminho)!, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        Assert.Throws<CadastroLocalRecusadoException>(() => new AuditoriaDoCadastroLocal(caminho).Intencao("x", autor, destino, []));

        var alvo = Path.Combine(diretorio, "alvo.jsonl");
        File.WriteAllText(alvo, "");
        File.SetUnixFileMode(alvo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var link = Path.Combine(diretorio, "link.jsonl");
        File.CreateSymbolicLink(link, alvo);
        Assert.Throws<CadastroLocalRecusadoException>(() => new AuditoriaDoCadastroLocal(link).Intencao("x", autor, destino, []));
        Assert.Equal("", File.ReadAllText(alvo));
    }

    // ---- nenhum caminho remoto de escrita ----

    [Fact]
    public void WebApiNaoDependeDoCadastroNemDaCliDeCadastro()
    {
        var proibidos = new[] { typeof(ICadastroDeAgentesAppService), typeof(ICadastroDeGruposAppService) };
        var webApi = typeof(Dante.WebApi.Program).Assembly;
        Assert.DoesNotContain(webApi.GetReferencedAssemblies(), referencia => referencia.Name == "dante");
        const BindingFlags tudo = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                                  BindingFlags.DeclaredOnly;
        foreach (var tipo in webApi.GetTypes())
        {
            var usados = tipo.GetFields(tudo).Select(f => f.FieldType)
                .Concat(tipo.GetProperties(tudo).Select(p => p.PropertyType))
                .Concat(tipo.GetConstructors(tudo).SelectMany(c => c.GetParameters()).Select(p => p.ParameterType))
                .Concat(tipo.GetMethods(tudo).SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType)));
            Assert.DoesNotContain(usados, usado => proibidos.Contains(usado));
        }
        // A fonte remota da CLI só sabe pedir o plano: nenhum método de cadastro no transporte.
        Assert.Equal(["PlanejarAsync"], typeof(IFonteDoPlanoDaEsteira).GetMethods().Select(m => m.Name));
    }

    [Fact]
    public async Task WebApiComACliRemotaLigadaSoMapeiaOsDoisGets()
    {
        await using var factory = new WebApplicationFactory<Dante.WebApi.Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CliRemota:Habilitada", "true");
            builder.UseSetting("CliRemota:Clientes:notebook:HashDoToken", CredencialRemota.Hash(CredencialRemota.Gerar()));
            builder.UseSetting("CliRemota:Clientes:notebook:Repositorios:0", "@dante");
            builder.UseSetting("CliRemota:Clientes:notebook:Permissoes:0", "esteira.plano.ler");
        });
        using var cliente = factory.CreateClient();

        var rotas = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(rota => (Metodos: string.Join(",", rota.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()
                ?.HttpMethods ?? []), Padrao: rota.RoutePattern.RawText))
            .Where(rota => rota.Padrao is not null && !rota.Padrao.StartsWith("/openapi", StringComparison.Ordinal))
            .OrderBy(rota => rota.Padrao).ToArray();

        Assert.Equal([("GET", "/api/cli/v1/esteira/plano"), ("GET", "/health")], rotas);
    }

    // ---- apoio ----

    private string Auditoria() => Path.Combine(diretorio, "estado", "dante", "cadastro-local.jsonl");

    private static Dictionary<string, string?> Ambiente() => new()
    {
        ["ConnectionStrings:Dante"] = Conexao,
        ["CadastroLocal:BancosPermitidos"] = Destino,
        ["CadastroLocal:Autores:dono:Id"] = $"{Dono}",
        ["Telegram:AllowedUserIds"] = $"9,{Dono}"
    };

    private string Agente()
    {
        var caminho = Path.Combine(diretorio, "agente.json");
        File.WriteAllText(caminho, """
            { "handle": "codex-revisor", "nome": "Revisor Codex",
              "configuracao": { "driver": "Codex", "capacidades": ["Revisar"], "podeEscrever": false,
                                "repositorios": ["@dante"] } }
            """);
        return caminho;
    }

    private string Grupo()
    {
        var caminho = Path.Combine(diretorio, "grupo.json");
        File.WriteAllText(caminho, """
            { "nome": "engenharia",
              "configuracao": {
                "participantes": [ { "papel": "implementador", "handle": "codex-implementador", "podeEscrever": true },
                                   { "papel": "revisor", "handle": "codex-revisor", "podeEscrever": false } ],
                "roteiro": [ { "tipo": "Implementar", "papel": "implementador" }, { "tipo": "Revisar", "papel": "revisor" },
                             { "tipo": "Corrigir", "papel": "implementador" }, { "tipo": "AprovacaoHumana" } ],
                "rodadasDeRevisaoMaximas": 1, "repositorios": ["@dante"] } }
            """);
        return caminho;
    }

    private Task<Resultado> ExecutarAsync(params string[] args) => ExecutarAsync(args, null);

    private Task<Resultado> ExecutarAsync(Dictionary<string, string?> variaveis, params string[] args) =>
        ExecutarAsync(args, null, null, variaveis);

    private async Task<Resultado> ExecutarAsync(string[] args, Dictionary<string, string?>? ambiente,
        Dictionary<string, string?>? arquivo = null, Dictionary<string, string?>? variaveis = null)
    {
        var saida = new StringWriter();
        var erros = new StringWriter();
        var composicoes = 0;
        var fontes = 0;
        var aplicacao = new AplicacaoDaCli(_ =>
            {
                fontes++;
                throw new InvalidOperationException("o cadastro nunca consulta a fonte do plano");
            }, saida, erros, nome => variaveis?.GetValueOrDefault(nome),
            cadastro: (s, e) => new CadastroLocal(
                new ConfigurationBuilder().AddInMemoryCollection(ambiente ?? []).Build(),
                new ConfigurationBuilder().AddInMemoryCollection(arquivo ?? []).Build(),
                diretorio, s, e, new AuditoriaDoCadastroLocal(Auditoria()), _ => composicoes++));
        var codigo = await aplicacao.ExecutarAsync(args);
        return new Resultado(codigo, saida.ToString(), erros.ToString(), composicoes, fontes);
    }

    private sealed record Resultado(int Codigo, string Saida, string Erros, int Composicoes, int Fontes);
}
