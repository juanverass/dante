using System.Net;
using System.Reflection;
using System.Text.Json;
using Dante.Application;
using Dante.Application.Agentes;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.Supervisao;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;
using Dante.Infrastructure;
using Dante.Infrastructure.AcessoWeb;
using Dante.Infrastructure.Agentes;
using Dante.WebApi.AcessoWeb;
using Dante.WebApi.ConsultasWeb;
using Dante.WebApi.EventosWeb;
using Dante.Worker.Execucoes;
using Dante.Worker.Supervisao;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dante.Tests;

// #515 (AD-137): consultas da interface web sem texto livre do ledger. Cadastro de agentes e equipes, projetos e demandas pelos
// casos de uso reais sobre as portas em memória; execuções, autorizações, aprovações e roteiros por casos de uso falsos com os
// textos livres preenchidos por uma sentinela que nunca pode aparecer numa resposta. Nenhum teste abre rede.
public sealed class ConsultasWebTests : IAsyncLifetime
{
    private const string Https = "https://localhost/";
    private const string Prefixo = "/api/web/v1";
    private const string Livre = "texto-livre-7f3a";
    private const uint UidDaCli = 1000;
    private static readonly DateTimeOffset Agora = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', 64);
    private static readonly string HashDoArtefato = new('b', 64);

    // O dono da web (web:1) tem ligadas a identidade do Telegram em que os registros dele estão e a da CLI local.
    private static readonly IConfiguration Identidades = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Identidades:Donos:principal:0"] = "web:1", ["Identidades:Donos:principal:1"] = "telegram:42",
        ["Identidades:Donos:principal:2"] = $"cli-local:{UidDaCli}", ["Identidades:Donos:outro:0"] = "telegram:7"
    }).Build();

    private static readonly Type[] Lancadores =
        [typeof(IAgentProcessExecutor), typeof(IInteractiveAgentProcessLauncher), typeof(IClaudeRunner), typeof(ICodexRunner)];

    private static readonly string[] Listagens = ["projetos", "equipes", "agentes", "demandas", "execucoes", "aprovacoes"];

    private readonly string raiz = Directory.CreateTempSubdirectory("dante-consultas-web-").FullName;
    private readonly List<IDisposable> descartaveis = [];
    private readonly Mundo mundo = new();

    private string Diretorio => Path.Combine(raiz, "estado");

    public Task InitializeAsync() => mundo.PrepararAsync();

    public Task DisposeAsync()
    {
        foreach (var descartavel in Enumerable.Reverse(descartaveis)) descartavel.Dispose();
        mundo.Dispose();
        Directory.Delete(raiz, recursive: true);
        return Task.CompletedTask;
    }

    // ---- sessão ----

    [Fact]
    public async Task NenhumaRotaDoAcessoWebRespondeSemSessaoAlemDaEntrada()
    {
        var host = Host();
        var rotas = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith(Prefixo, StringComparison.Ordinal))
            .SelectMany(e => e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Select(m => (Metodo: m, Rota: e.RoutePattern.RawText!)))
            .ToArray();
        // Todas as consultas estão no ramo do acesso web.
        foreach (var listagem in Listagens) Assert.Contains(("GET", $"{Prefixo}/{listagem}"), rotas);
        foreach (var detalhe in new[] { "projetos/{chave}", "equipes/{nome}", "agentes/{handle}", "demandas/{codigo}", "execucoes/{codigo}" })
            Assert.Contains(("GET", $"{Prefixo}/{detalhe}"), rotas);

        var publicas = new[] { ("GET", $"{Prefixo}/antiforgery"), ("POST", $"{Prefixo}/sessao") };
        foreach (var (metodo, rota) in rotas.Except(publicas))
        {
            var caminho = System.Text.RegularExpressions.Regex.Replace(rota, @"\{[^}]+\}", "x");
            foreach (var sessao in new[] { null, "dweb_" + new string('A', 43) })
            {
                var resposta = await Requisitar(host, sessao, caminho, new HttpMethod(metodo));
                Assert.True(resposta.StatusCode == HttpStatusCode.Unauthorized, $"{metodo} {rota}: {resposta.StatusCode}");
                Assert.DoesNotContain(Livre, await resposta.Content.ReadAsStringAsync());
            }
        }
        Assert.Equal(0, mundo.Chamadas);
    }

    [Fact]
    public async Task DesligadoNaoExpoeESemBancoOuSemDonoWebRecusaCom503()
    {
        using var desligado = new WebApplicationFactory<Dante.WebApi.Program>();
        using var cliente = desligado.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Https) });
        foreach (var listagem in Listagens)
            Assert.Equal(HttpStatusCode.NotFound, (await cliente.GetAsync($"{Prefixo}/{listagem}")).StatusCode);

        // Ligado sem banco (sem a orquestração composta): os casos de uso não têm portas, e nada é lido.
        var semBanco = Host(dados: false);
        foreach (var listagem in Listagens)
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Requisitar(semBanco, Sessao(), $"{Prefixo}/{listagem}")).StatusCode);

        var semDono = Host(dono: new DonoDaWeb(null));
        var sessao = Sessao();
        foreach (var listagem in Listagens)
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Requisitar(semDono, sessao, $"{Prefixo}/{listagem}")).StatusCode);
        Assert.Equal(0, mundo.Chamadas);
    }

    // ---- dono ----

    [Fact]
    public async Task SoODonoDaSessaoEOutroDonoEInexistente()
    {
        var host = Host();
        var sessao = Sessao();

        Assert.Equal(["alpha"], Campo(await ItensAsync(host, sessao, "projetos"), "chave"));
        Assert.Equal(["alpha", "beta"], Campo(await ItensAsync(host, sessao, "projetos?arquivados=true"), "chave"));
        Assert.Equal(["D2", "D1"], Campo(await ItensAsync(host, sessao, "demandas"), "codigo"));
        Assert.Equal(["E7", "E5"], Campo(await ItensAsync(host, sessao, "execucoes"), "codigo"));
        Assert.Equal(["E7", "E5", "J000003"], Campo(await ItensAsync(host, sessao, "execucoes?todas=true"), "codigo"));
        var aprovacoes = await ItensAsync(host, sessao, "aprovacoes");
        Assert.Equal([("Acao", mundo.AcaoPendente.ToString()), ("Resultado", mundo.PedidoDoResultado.ToString())],
            aprovacoes.Select(a => (a.GetProperty("tipo").GetString(), a.GetProperty("id").GetString())));

        // O de outro dono não aparece em nenhuma listagem, e o detalhe responde como inexistente.
        foreach (var listagem in Listagens)
        {
            var corpo = await CorpoAsync(host, sessao, $"{listagem}?{(listagem == "execucoes" ? "todas=true&" : "")}limite=100");
            foreach (var alheio in new[] { "gama", mundo.DemandaAlheia, "E9", mundo.AcaoAlheia.ToString() })
                Assert.DoesNotContain(alheio, corpo);
        }
        foreach (var rota in new[] { "projetos/gama", $"demandas/{mundo.DemandaAlheia}", "execucoes/E9", "execucoes/e404", "demandas/D404",
                     "projetos/inexistente", "equipes/inexistente", "agentes/inexistente", "agentes/claude", "execucoes/abc" })
        {
            var resposta = await Requisitar(host, sessao, $"{Prefixo}/{rota}");
            Assert.True(resposta.StatusCode == HttpStatusCode.NotFound, $"{rota}: {resposta.StatusCode}");
            Assert.Equal("application/problem+json", resposta.Content.Headers.ContentType!.MediaType);
        }

        // O próprio, pelo detalhe.
        var projeto = await JsonAsync(host, sessao, "projetos/alpha");
        Assert.Equal(("Projeto Alfa", "Ativo"), (projeto.GetProperty("nome").GetString(), projeto.GetProperty("estado").GetString()));
        Assert.Equal("Arquivado", (await JsonAsync(host, sessao, "projetos/beta")).GetProperty("estado").GetString());
        var demanda = await JsonAsync(host, sessao, "demandas/d1");
        Assert.Equal(("alpha", "Pronta", "Alta", "Grupo", "eng", 1), (demanda.GetProperty("projeto").GetString(),
            demanda.GetProperty("estado").GetString(), demanda.GetProperty("prioridade").GetString(),
            demanda.GetProperty("tipoDeDestinatario").GetString(), demanda.GetProperty("destinatario").GetString(),
            demanda.GetProperty("criteriosDeAceite").GetInt32()));
        Assert.Equal("eng", (await JsonAsync(host, sessao, "equipes/eng")).GetProperty("nome").GetString());
        Assert.Equal("Documentação", (await JsonAsync(host, sessao, "agentes/claude-doc")).GetProperty("nome").GetString());
    }

    [Fact]
    public async Task DetalheDaExecucaoTemSoOsCamposEstruturados()
    {
        var host = Host();
        var sessao = Sessao();
        var detalhe = await JsonAsync(host, sessao, "execucoes/E7");
        var resumo = detalhe.GetProperty("resumo");
        Assert.Equal(("E7", "Falhou", true), (resumo.GetProperty("codigo").GetString(), resumo.GetProperty("estado").GetString(),
            detalhe.GetProperty("comErro").GetBoolean()));
        Assert.Equal(("repositorio", "@dante"), (detalhe.GetProperty("modoDoContexto").GetString(),
            detalhe.GetProperty("aliasDoContexto").GetString()));
        var etapa = Assert.Single(detalhe.GetProperty("etapas").EnumerateArray());
        Assert.Equal(("Falhou", true, 2, "S12"), (etapa.GetProperty("estado").GetString(), etapa.GetProperty("comErro").GetBoolean(),
            etapa.GetProperty("codigoDeSaida").GetInt32(), etapa.GetProperty("sessao").GetString()));
        foreach (var ausente in new[] { "objetivo", "erro", "motivo", "motivoDoCancelamento" })
        {
            Assert.False(detalhe.TryGetProperty(ausente, out _), ausente);
            Assert.False(etapa.TryGetProperty(ausente, out _), ausente);
        }

        // A categoria do motivo e a PR da esteira.
        var e5 = await JsonAsync(host, sessao, "execucoes/e5");
        Assert.Equal(("AguardandoAprovacao", "@dante", 418, 515, false), (e5.GetProperty("resumo").GetProperty("espera").GetString(),
            e5.GetProperty("resumo").GetProperty("projeto").GetString(), e5.GetProperty("resumo").GetProperty("issue").GetInt32(),
            e5.GetProperty("resumo").GetProperty("pullRequest").GetInt32(), e5.GetProperty("comErro").GetBoolean()));
    }

    // ---- sem texto livre ----

    [Fact]
    public async Task NenhumaRespostaLevaTextoLivreDoLedger()
    {
        var host = Host();
        var sessao = Sessao();
        var rotas = new[]
        {
            "projetos?arquivados=true", "projetos/alpha", "equipes", "equipes/eng", "agentes?arquivados=true", "agentes/claude-doc",
            "agentes/codex-dev", "demandas", "demandas/D1", "demandas/D2", "execucoes?todas=true", "execucoes/E5", "execucoes/E7",
            "execucoes/J000003", "aprovacoes"
        };
        foreach (var rota in rotas)
        {
            var resposta = await Requisitar(host, sessao, $"{Prefixo}/{rota}");
            Assert.True(resposta.StatusCode == HttpStatusCode.OK, $"{rota}: {resposta.StatusCode}");
            Assert.DoesNotContain(Livre, await resposta.Content.ReadAsStringAsync());
        }
        // A sentinela estava lá: a CLI (que mostra o motivo do pedido e as responsabilidades) a recebe do mesmo cadastro e ledger.
        Assert.Contains(Livre, (await mundo.SupervisaoAsync("estado", "E5")).GetRawText());
    }

    // Só identificadores, enumerações, números, instantes e textos de cadastro do dono, cada texto com a origem declarada aqui.
    [Fact]
    public void ContratoDaWebNaoTemPropriedadeDeTextoLivre()
    {
        var textosPermitidos = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PaginaWebDto`1.ProximoCursor"] = "cursor opaco gerado pela própria API",
            ["ProjetoWebDto.Chave"] = "identificador do cadastro do projeto",
            ["ProjetoWebDto.Nome"] = "cadastro do projeto pelo dono",
            ["ProjetoWebDto.Repositorios"] = "aliases do cadastro de repositórios",
            ["ProjetoWebDto.Equipes"] = "nomes do cadastro de equipes",
            ["ProjetoWebDto.Agentes"] = "handles do cadastro de agentes",
            ["ParticipanteWebDto.Papel"] = "papel da versão da equipe (cadastro)",
            ["ParticipanteWebDto.Handle"] = "handle do cadastro de agentes",
            ["EquipeWebDto.Nome"] = "identificador do cadastro da equipe",
            ["EquipeWebDto.Descricao"] = "cadastro da equipe pelo dono do host",
            ["EquipeWebDto.HashDaConfiguracao"] = "hash da versão",
            ["EquipeWebDto.Repositorios"] = "aliases do cadastro de repositórios",
            ["AgenteWebDto.Handle"] = "identificador do cadastro do agente",
            ["AgenteWebDto.Nome"] = "cadastro do agente pelo dono do host",
            ["AgenteWebDto.HashDaConfiguracao"] = "hash da versão",
            ["AgenteWebDto.Modelo"] = "modelo do catálogo do driver, conferido no cadastro",
            ["DemandaWebDto.Codigo"] = "código D… gerado pelo host",
            ["DemandaWebDto.Projeto"] = "chave do projeto",
            ["DemandaWebDto.Destinatario"] = "handle ou nome do cadastro",
            ["DemandaWebDto.Dependencias"] = "códigos D… gerados pelo host",
            ["ExecucaoWebDto.Codigo"] = "código J…/E… gerado pelo host",
            ["ExecucaoWebDto.Agente"] = "handle e versão do cadastro, ou o driver",
            ["ExecucaoWebDto.Projeto"] = "alias da autorização da esteira",
            ["DetalheDaExecucaoWebDto.ModoDoContexto"] = "modo do contexto congelado (valor fixo do host)",
            ["DetalheDaExecucaoWebDto.AliasDoContexto"] = "alias do cadastro de repositórios",
            ["DetalheDaExecucaoWebDto.AliasesVinculados"] = "aliases do cadastro de repositórios",
            ["EtapaWebDto.Sessao"] = "código S… gerado pelo host",
            ["AprovacaoPendenteWebDto.Execucao"] = "código E… gerado pelo host",
            ["AprovacaoPendenteWebDto.Acao"] = "nome da ação no catálogo do host",
            ["AprovacaoPendenteWebDto.Hash"] = "hash calculado pelo servidor"
        };
        var contrato = typeof(ProjetoWebDto).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(ProjetoWebDto).Namespace && t.IsPublic).ToArray();
        var dtos = contrato.Where(t => t.Name.EndsWith("WebDto", StringComparison.Ordinal) || t.Name.StartsWith("PaginaWebDto", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(10, dtos.Length);
        Assert.All(contrato.Except(dtos), t => Assert.True(t.IsEnum, $"{t.Name} não é DTO nem enumeração do contrato."));
        var encontrados = new List<string>();
        foreach (var dto in dtos)
            foreach (var propriedade in dto.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var nome = $"{dto.Name}.{propriedade.Name}";
                var tipo = Elemento(propriedade.PropertyType);
                if (tipo == typeof(string))
                {
                    Assert.True(textosPermitidos.ContainsKey(nome), $"{nome} é texto sem origem declarada no contrato.");
                    encontrados.Add(nome);
                }
                else
                    Assert.True(tipo.IsEnum && contrato.Contains(tipo) || dtos.Contains(tipo) || tipo.IsGenericParameter ||
                                tipo == typeof(Guid) || tipo == typeof(int) || tipo == typeof(long) || tipo == typeof(bool) ||
                                tipo == typeof(DateTimeOffset), $"{nome}: tipo {tipo.Name} fora do contrato.");
                Assert.DoesNotMatch("^(Objetivo|Erro|Motivo|MotivoDoCancelamento|Titulo|Resultado|Alvo|Solicitante|Parametros|Instrucoes|Responsabilidades|Criterio)$",
                    propriedade.Name);
            }
        // A lista de permitidos não guarda texto que saiu do contrato.
        Assert.Equal(textosPermitidos.Keys.Order(), encontrados.Order());

        static Type Elemento(Type tipo)
        {
            tipo = Nullable.GetUnderlyingType(tipo) ?? tipo;
            return tipo.IsGenericType && tipo.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ? Elemento(tipo.GetGenericArguments()[0]) : tipo;
        }
    }

    // Cada enumeração do contrato tem exatamente os nomes da origem: um nome novo no domínio falha aqui, não na web.
    [Fact]
    public void EnumeracoesDoContratoTemOsNomesDaOrigem()
    {
        var pares = new (Type Web, Type Origem)[]
        {
            (typeof(EstadoDoProjetoWeb), typeof(EstadoDoProjetoOperacional)), (typeof(EstadoDoCadastroWeb), typeof(EstadoDoAgente)),
            (typeof(EstadoDoCadastroWeb), typeof(EstadoDoGrupo)), (typeof(DriverWeb), typeof(AgentKind)),
            (typeof(CapacidadeWeb), typeof(CapacidadeDoAgente)), (typeof(EstadoDaDemandaWeb), typeof(EstadoDaDemanda)),
            (typeof(PrioridadeWeb), typeof(PrioridadeDaDemanda)), (typeof(OrigemDaDemandaWeb), typeof(OrigemDaDemanda)),
            (typeof(DestinatarioWeb), typeof(Dante.Domain.Demandas.TipoDeDestinatario)), (typeof(TipoDeExecucaoWeb), typeof(TipoDeExecucao)),
            (typeof(EstadoDaExecucaoWeb), typeof(EstadoDaExecucao)), (typeof(EstadoDaEtapaWeb), typeof(EstadoDaEtapa)),
            (typeof(TipoDeEtapaWeb), typeof(TipoDeEtapa)), (typeof(EsperaWeb), typeof(MotivoDaEspera)), (typeof(RiscoWeb), typeof(ClasseDeRisco))
        };
        foreach (var (web, origem) in pares) Assert.Equal(Enum.GetNames(origem), Enum.GetNames(web));
        // Toda enumeração do contrato, menos a do tipo de aprovação (própria da web), tem origem conferida.
        var contrato = typeof(ProjetoWebDto).Assembly.GetTypes().Where(t => t.Namespace == typeof(ProjetoWebDto).Namespace && t.IsEnum && t.IsPublic);
        Assert.Equal(contrato.Except([typeof(TipoDeAprovacaoWeb)]).OrderBy(t => t.Name), pares.Select(p => p.Web).Distinct().OrderBy(t => t.Name));
    }

    // ---- paginação e filtros ----

    [Fact]
    public async Task PaginacaoPorCursorPercorreTudoSemRepetirMesmoComItemNovoNoMeio()
    {
        var host = Host();
        var sessao = Sessao();
        foreach (var (listagem, campo) in new[]
                 {
                     ("execucoes?todas=true", "codigo"), ("demandas", "codigo"), ("projetos?arquivados=true", "chave"),
                     ("agentes", "handle"), ("aprovacoes", "id")
                 })
        {
            var completa = Campo(await ItensAsync(host, sessao, listagem), campo);
            var percorrida = new List<string>();
            string? cursor = null;
            do
            {
                var pagina = await JsonAsync(host, sessao, $"{listagem}{(listagem.Contains('?') ? '&' : '?')}limite=1" +
                    (cursor is null ? "" : $"&cursor={cursor}"));
                var itens = pagina.GetProperty("itens").EnumerateArray().ToArray();
                Assert.Single(itens);
                percorrida.Add(itens[0].GetProperty(campo).ToString() ?? "");
                cursor = pagina.GetProperty("proximoCursor").GetString();
            } while (cursor is not null);
            Assert.Equal(completa, percorrida);
        }

        // Uma execução nova entre duas páginas não faz nenhuma se repetir nem sumir.
        var primeira = await JsonAsync(host, sessao, "execucoes?todas=true&limite=1");
        Assert.Equal("E7", primeira.GetProperty("itens")[0].GetProperty("codigo").GetString());
        mundo.NovaExecucao(8);
        mundo.NovaExecucao(6);
        var resto = await JsonAsync(host, sessao, $"execucoes?todas=true&limite=100&cursor={primeira.GetProperty("proximoCursor").GetString()}");
        Assert.Equal(["E6", "E5", "J000003"], Campo(resto.GetProperty("itens").EnumerateArray().ToArray(), "codigo"));
        Assert.Equal(JsonValueKind.Null, resto.GetProperty("proximoCursor").ValueKind);

        // Limite padrão 50 e máximo 100.
        for (var i = 100; i < 160; i++) mundo.NovaExecucao(i);
        Assert.Equal(50, (await ItensAsync(host, sessao, "execucoes?todas=true", limite: null)).Length);
        Assert.Equal(65, (await ItensAsync(host, sessao, "execucoes?todas=true", limite: 100)).Length);
    }

    [Theory]
    [InlineData("execucoes?limite=0", "limite", "1 a 100")]
    [InlineData("execucoes?limite=101", "limite", "1 a 100")]
    [InlineData("execucoes?limite=-1", "limite", "1 a 100")]
    [InlineData("execucoes?limite=abc", "limite", "1 a 100")]
    [InlineData("execucoes?limite=%2B3", "limite", "1 a 100")]
    [InlineData("projetos?limite=1&limite=2", "limite", "uma vez")]
    [InlineData("projetos?limite=", "limite", "uma vez")]
    [InlineData("equipes?cursor=nao-e-cursor", "cursor", "proximoCursor")]
    [InlineData("equipes?cursor=%2F%2F%2F", "cursor", "proximoCursor")]
    [InlineData("agentes?arquivados=sim", "arquivados", "true ou false")]
    [InlineData("execucoes?todas=TRUE", "todas", "true ou false")]
    [InlineData("demandas?estado=pronta", "estado", "Rascunho, Pronta")]
    [InlineData("demandas?estado=1", "estado", "Rascunho, Pronta")]
    [InlineData("demandas?projeto=..%2Fx", "projeto", "chave do projeto")]
    [InlineData("demandas?projeto=Alpha", "projeto", "chave do projeto")]
    [InlineData("aprovacoes?todas=true", "todas", "só limite e cursor")]
    [InlineData("execucoes?dono=telegram:7", "dono", "aceita todas, limite e cursor")]
    [InlineData("demandas?canal=telegram", "canal", "aceita projeto, estado, limite e cursor")]
    [InlineData("execucoes/E7?todas=true", "todas", "não aceita parâmetros")]
    public async Task LimiteFiltroOuCursorInvalidoTemErroClaro(string rota, string parametro, string mensagem)
    {
        var host = Host();
        var resposta = await Requisitar(host, Sessao(), $"{Prefixo}/{rota}");
        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
        Assert.Equal("application/problem+json", resposta.Content.Headers.ContentType!.MediaType);
        var problema = JsonDocument.Parse(await resposta.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(("Requisição inválida.", 400), (problema.GetProperty("title").GetString(), problema.GetProperty("status").GetInt32()));
        var erro = Assert.Single(problema.GetProperty("errors").EnumerateObject());
        Assert.Equal(parametro, erro.Name);
        Assert.Contains(mensagem, erro.Value[0].GetString());
        Assert.Equal(0, mundo.Chamadas);
    }

    [Fact]
    public async Task FiltrosEstreitamSoOQueODonoJaVe()
    {
        var host = Host();
        var sessao = Sessao();
        Assert.Equal(["D1"], Campo(await ItensAsync(host, sessao, "demandas?estado=Pronta"), "codigo"));
        Assert.Equal(["D2"], Campo(await ItensAsync(host, sessao, "demandas?projeto=alpha&estado=Rascunho"), "codigo"));
        Assert.Empty(await ItensAsync(host, sessao, "demandas?projeto=gama"));
        Assert.Empty(await ItensAsync(host, sessao, "demandas?estado=Cancelada"));
        Assert.Equal(["claude-doc", "codex-dev", "codex-rev"], Campo(await ItensAsync(host, sessao, "agentes"), "handle"));
    }

    // ---- composição ----

    // A WebApi compõe, com o banco configurado, os casos de uso das consultas sem nenhum tipo nem serviço em segundo plano do Worker.
    [Fact]
    public void ComposicaoDasConsultasNaoTemOWorker()
    {
        var configuracao = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Dante"] = "Host=127.0.0.1;Port=9;Database=nao_conectar;Username=x;Password=x",
            ["Orquestracao:Habilitada"] = "true", ["AcessoWeb:Habilitado"] = "true", ["AcessoWeb:Diretorio"] = Diretorio,
            ["Identidades:Donos:principal"] = "web:1"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new AmbienteDeTeste());
        Dante.WebApi.ConfiguracaoHttp.AddWebApi(services.AddApplication().AddInfrastructure(configuracao));
        services.AddAcessoWeb(configuracao);
        var worker = typeof(ComandosDaSupervisao).Assembly;
        Assert.DoesNotContain(services, s => s.ServiceType.Assembly == worker || s.ImplementationType?.Assembly == worker ||
                                             s.ImplementationInstance?.GetType().Assembly == worker);
        // Nenhum serviço em segundo plano do D.A.N.T.E. (fila, esteira, Telegram, supervisão): só os do próprio ASP.NET Core.
        Assert.All(services.Where(s => s.ServiceType == typeof(IHostedService)), s =>
            Assert.StartsWith("Microsoft.", (s.ImplementationType ?? s.ImplementationInstance?.GetType() ??
                s.ImplementationFactory!.Method.DeclaringType)!.Assembly.GetName().Name));

        using var provider = services.BuildServiceProvider();
        using var escopo = provider.CreateScope();
        foreach (var caso in new[]
                 {
                     typeof(IProjetosOperacionaisAppService), typeof(IDemandasAppService), typeof(ICadastroDeAgentesAppService),
                     typeof(ICadastroDeGruposAppService), typeof(IAcompanhamentoDeExecucoesAppService), typeof(IAutorizacoesPreviasAppService),
                     typeof(IAprovacoesDeAcaoAppService), typeof(IRoteirosAppService)
                 })
            Assert.DoesNotContain(escopo.ServiceProvider.GetRequiredService(caso).GetType().Assembly, new[] { worker });
        Assert.DoesNotContain(typeof(Dante.WebApi.Program).Assembly.GetReferencedAssemblies(), a => a.Name == "Dante.Worker");
    }

    // Todas as rotas, com os casos de uso reais do cadastro, de projetos e de demandas compostos pela própria WebApi (inclusive o
    // catálogo de modelos da Infrastructure): nenhuma usa um lançador de processo de agente.
    [Fact]
    public async Task NenhumaConsultaAbreProcessoDeAgente()
    {
        var host = Host();
        var sessao = Sessao();
        Assert.IsNotType<CatalogoDeModelosFixo>(host.Services.GetRequiredService<IAgentModelCatalog>());
        foreach (var rota in new[]
                 {
                     "projetos?arquivados=true", "projetos/alpha", "equipes?arquivados=true", "equipes/eng", "agentes?arquivados=true",
                     "agentes/claude-doc", "demandas", "demandas/D1", "execucoes?todas=true", "execucoes/E7", "aprovacoes"
                 })
            Assert.Equal(HttpStatusCode.OK, (await Requisitar(host, sessao, $"{Prefixo}/{rota}")).StatusCode);
        Assert.Empty(mundo.Processos);
    }

    // Com o banco fora, as consultas respondem 503 sem detalhe, e nenhum processo de agente é aberto pelo caminho.
    [Fact]
    public async Task BancoForaResponde503SemAbrirProcessoDeAgente()
    {
        var chamados = new List<string>();
        var host = Host(real: true, configurar: services =>
        {
            foreach (var porta in Lancadores.Append(typeof(IAgentModelCatalog)))
                services.Replace(ServiceDescriptor.Singleton(porta, LancadorRecusado.Criar(porta, chamados)));
        });
        var sessao = Sessao();
        Assert.DoesNotContain(host.Services.GetServices<IHostedService>(), s => s.GetType().Assembly == typeof(ComandosDaSupervisao).Assembly);
        foreach (var rota in Listagens.Concat(["projetos/alpha", "equipes/eng", "agentes/codex-dev", "demandas/D1", "execucoes/E5"]))
        {
            var resposta = await Requisitar(host, sessao, $"{Prefixo}/{rota}");
            Assert.True(resposta.StatusCode == HttpStatusCode.ServiceUnavailable, $"{rota}: {resposta.StatusCode}");
            var corpo = await resposta.Content.ReadAsStringAsync();
            Assert.DoesNotContain("127.0.0.1", corpo);
            Assert.DoesNotContain("Exception", corpo);
        }
        Assert.Empty(chamados);
    }

    // ---- a mesma leitura da CLI ----

    // Os comandos reais da supervisão (os que o painel da CLI usa) e a web, sobre os mesmos casos de uso e o mesmo dono, dão os
    // mesmos dados estruturados de equipes, agentes, execuções, vínculo com a esteira e aprovações pendentes.
    [Fact]
    public async Task OsMesmosDadosEstruturadosBatemComACli()
    {
        var host = Host();
        var sessao = Sessao();

        var equipesDaCli = (await mundo.SupervisaoAsync("grupos")).EnumerateArray().ToArray();
        var equipes = await ItensAsync(host, sessao, "equipes");
        Assert.Equal(Campo(equipesDaCli, "nome"), Campo(equipes, "nome"));
        foreach (var (web, cli) in equipes.Zip(equipesDaCli))
            Mesmos(web, cli, "nome", "descricao", "estado", "versaoAtual", "versaoAtiva", "hashDaConfiguracao", "participantes", "repositorios");

        var agentesDaCli = (await mundo.SupervisaoAsync("agentes")).EnumerateArray().ToArray();
        var agentes = await ItensAsync(host, sessao, "agentes");
        Assert.Equal(Campo(agentesDaCli, "handle"), Campo(agentes, "handle"));
        foreach (var (web, cli) in agentes.Zip(agentesDaCli))
            Mesmos(web, cli, "handle", "nome", "estado", "versao", "hashDaConfiguracao", "driver", "modelo", "podeEscrever", "capacidades");

        var execucoesDaCli = (await mundo.SupervisaoAsync("execucoes")).EnumerateArray().ToArray();
        var execucoes = await ItensAsync(host, sessao, "execucoes");
        Assert.Equal(Campo(execucoesDaCli, "codigo"), Campo(execucoes, "codigo"));
        foreach (var (web, cli) in execucoes.Zip(execucoesDaCli))
            Mesmos(web, cli, "codigo", "numero", "tipo", "estado", "terminal", "agente", "etapaAtual", "totalDeEtapas", "estadoDaEtapaAtual",
                "tentativa", "espera", "cancelamentoSolicitado", "criadaEm", "encerradaEm");

        // O vínculo com a esteira: o que o painel lê das autorizações em "esteira".
        var esteira = (await mundo.SupervisaoAsync("esteira")).GetProperty("autorizacoes").EnumerateArray()
            .SelectMany(a => a.GetProperty("issuesAssumidas").EnumerateArray().Select(i => (Alias: a.GetProperty("alias").GetString(), Issue: i)))
            .ToArray();
        Assert.NotEmpty(esteira);
        foreach (var (alias, issue) in esteira)
        {
            var web = Assert.Single(execucoes, e => e.GetProperty("codigo").GetString() == issue.GetProperty("execucao").GetString());
            Assert.Equal((alias, issue.GetProperty("issue").GetInt32(), issue.GetProperty("pullRequest").GetInt32()),
                (web.GetProperty("projeto").GetString(), web.GetProperty("issue").GetInt32(), web.GetProperty("pullRequest").GetInt32()));
        }

        // Aprovações pendentes: as ações pendentes de "acoes" e o pedido pendente de "estado" de cada execução aguardando aprovação.
        var aprovacoes = await ItensAsync(host, sessao, "aprovacoes");
        var acoesDaCli = (await mundo.SupervisaoAsync("acoes")).EnumerateArray().Where(a => a.GetProperty("estado").GetString() == "Pendente").ToArray();
        var acoes = aprovacoes.Where(a => a.GetProperty("tipo").GetString() == "Acao").ToArray();
        Assert.Equal(Campo(acoesDaCli, "id"), Campo(acoes, "id"));
        foreach (var (web, cli) in acoes.Zip(acoesDaCli))
        {
            Mesmos(web, cli, "id", "acao", "risco", "hash", "criadaEm", "expiraEm");
            Assert.Equal(cli.GetProperty("codigoDaExecucao").GetString(), web.GetProperty("execucao").GetString());
        }
        var resultados = aprovacoes.Where(a => a.GetProperty("tipo").GetString() == "Resultado").ToArray();
        var aguardando = execucoesDaCli.Where(e => e.GetProperty("estado").GetString() == "AguardandoAprovacao").ToArray();
        Assert.Equal(aguardando.Length, resultados.Length);
        foreach (var (web, execucao) in resultados.Zip(aguardando))
        {
            var pedido = (await mundo.SupervisaoAsync("estado", execucao.GetProperty("codigo").GetString()!)).GetProperty("pedidoPendente");
            Assert.Equal((pedido.GetProperty("id").GetString(), pedido.GetProperty("rodada").GetInt32(), pedido.GetProperty("hashDoArtefato").GetString(),
                    pedido.GetProperty("criadoEm").GetRawText(), execucao.GetProperty("codigo").GetString()),
                (web.GetProperty("id").GetString(), web.GetProperty("rodada").GetInt32(), web.GetProperty("hash").GetString(),
                    web.GetProperty("criadaEm").GetRawText(), web.GetProperty("execucao").GetString()));
        }
    }

    // ---- OpenAPI ----

    [Fact]
    public async Task ContratoDoOpenApiDocumentaAsConsultasSemTextoLivre()
    {
        var host = Host(ambiente: "Development");
        using var cliente = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Https) });
        var documento = JsonDocument.Parse(await cliente.GetStringAsync("/openapi/v1.json")).RootElement;
        var caminhos = documento.GetProperty("paths");
        var esperados = new (string Rota, string Esquema, bool Detalhe)[]
        {
            ("projetos", "PaginaWebDtoOfProjetoWebDto", false), ("projetos/{chave}", "ProjetoWebDto", true),
            ("equipes", "PaginaWebDtoOfEquipeWebDto", false), ("equipes/{nome}", "EquipeWebDto", true),
            ("agentes", "PaginaWebDtoOfAgenteWebDto", false), ("agentes/{handle}", "AgenteWebDto", true),
            ("demandas", "PaginaWebDtoOfDemandaWebDto", false), ("demandas/{codigo}", "DemandaWebDto", true),
            ("execucoes", "PaginaWebDtoOfExecucaoWebDto", false), ("execucoes/{codigo}", "DetalheDaExecucaoWebDto", true),
            ("aprovacoes", "PaginaWebDtoOfAprovacaoPendenteWebDto", false)
        };
        foreach (var (rota, esquema, detalhe) in esperados)
        {
            var operacao = caminhos.GetProperty($"{Prefixo}/{rota}").GetProperty("get");
            var respostas = operacao.GetProperty("responses");
            Assert.Equal($"#/components/schemas/{esquema}", respostas.GetProperty("200").GetProperty("content")
                .GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString());
            foreach (var status in detalhe ? new[] { "400", "401", "404", "503" } : ["400", "401", "503"])
                Assert.True(respostas.TryGetProperty(status, out _), $"{rota}: {status}");
        }

        // Entradas de cada rota: as listagens publicam os filtros, limite e cursor com tipo e restrições; o detalhe, só a chave
        // do caminho. Nada além disso, para que um cliente gerado peça a próxima página e filtre exatamente como a rota aceita.
        const string Limite = """{"in":"query","required":false,"schema":{"type":"integer","format":"int32","minimum":1,"maximum":100,"default":50}}""";
        const string Cursor = """{"in":"query","required":false,"schema":{"type":"string","minLength":1,"maxLength":512,"pattern":"^[A-Za-z0-9_-]+$"}}""";
        const string Booleano = """{"in":"query","required":false,"schema":{"type":"boolean","default":false}}""";
        var estados = string.Join(",", Enum.GetNames<EstadoDaDemandaWeb>().Select(n => $"\"{n}\""));
        var paginacao = new Dictionary<string, string> { ["limite"] = Limite, ["cursor"] = Cursor };
        Dictionary<string, string> Com(params (string Nome, string Forma)[] filtros) =>
            filtros.Concat(paginacao.Select(p => (p.Key, p.Value))).ToDictionary(p => p.Item1, p => p.Item2);
        Dictionary<string, string> Caminho(string nome) =>
            new() { [nome] = """{"in":"path","required":true,"schema":{"type":"string"}}""" };
        var entradas = new Dictionary<string, Dictionary<string, string>>
        {
            ["projetos"] = Com(("arquivados", Booleano)), ["equipes"] = Com(("arquivados", Booleano)),
            ["agentes"] = Com(("arquivados", Booleano)),
            ["demandas"] = Com(
                ("projeto", """{"in":"query","required":false,"schema":{"type":"string","minLength":2,"maxLength":31,"pattern":"^[a-z][a-z0-9-]{1,30}$"}}"""),
                ("estado", """{"in":"query","required":false,"schema":{"type":"string","enum":[""" + estados + "]}}")),
            ["execucoes"] = Com(("todas", Booleano)), ["aprovacoes"] = Com(),
            ["projetos/{chave}"] = Caminho("chave"), ["equipes/{nome}"] = Caminho("nome"), ["agentes/{handle}"] = Caminho("handle"),
            ["demandas/{codigo}"] = Caminho("codigo"), ["execucoes/{codigo}"] = Caminho("codigo")
        };
        Assert.Equal(esperados.Select(e => e.Rota).Order(), entradas.Keys.Order());
        // A descrição de cada parâmetro de consulta diz o que a rota faz com ele; a de todas, os dois cortes de terminais do
        // acompanhamento (AD-137), conferidos em ExecucoesSeguemOsCortesDeTerminaisPublicados.
        var descricoes = new Dictionary<string, string>
        {
            ["arquivados"] = "Inclui os arquivados (padrão false).",
            ["projeto"] = "Só as demandas deste projeto (chave do projeto).",
            ["estado"] = "Só as demandas neste estado.",
            ["todas"] = "Quantas execuções terminais incluir. As não terminais vêm sempre todas; das terminais (concluídas, falhas ou " +
                $"canceladas) vêm as {AcompanhamentoDeExecucoesAppService.EncerradasRecentes} mais recentes com false (padrão) ou as " +
                $"{AcompanhamentoDeExecucoesAppService.EncerradasEmTodas} mais recentes com true.",
            ["limite"] = "Itens por página, de 1 a 100 (padrão 50).",
            ["cursor"] = "O proximoCursor da página anterior, opaco; ausente na primeira página."
        };
        Assert.Equal(10, AcompanhamentoDeExecucoesAppService.EncerradasRecentes);
        Assert.Equal(50, AcompanhamentoDeExecucoesAppService.EncerradasEmTodas);
        foreach (var (rota, parametros) in entradas)
        {
            var publicados = caminhos.GetProperty($"{Prefixo}/{rota}").GetProperty("get").GetProperty("parameters").EnumerateArray()
                .ToDictionary(p => p.GetProperty("name").GetString()!);
            Assert.Equal(parametros.Keys.Order(), publicados.Keys.Order());
            foreach (var (nome, forma) in parametros)
            {
                var publicado = publicados[nome];
                var esperado = JsonDocument.Parse(forma).RootElement;
                // O gerador omite required quando é false: ausente vale false.
                foreach (var campo in esperado.EnumerateObject())
                    Assert.True(publicado.TryGetProperty(campo.Name, out var valor)
                            ? JsonElement.DeepEquals(campo.Value, Sem(valor, "description"))
                            : campo is { Name: "required", Value.ValueKind: JsonValueKind.False },
                        $"{rota}?{nome}: {campo.Name} {campo.Value.GetRawText()} ≠ {(publicado.TryGetProperty(campo.Name, out var v) ? v.GetRawText() : "ausente")}");
                if (esperado.GetProperty("in").GetString() == "query")
                    Assert.True(publicado.TryGetProperty("description", out var descricao) && descricoes[nome] == descricao.GetString(),
                        $"{rota}?{nome}: {publicado.GetRawText()}");
            }
        }

        var esquemas = documento.GetProperty("components").GetProperty("schemas");
        Assert.Equal(["acao", "criadaEm", "execucao", "expiraEm", "hash", "id", "risco", "rodada", "tipo"],
            Propriedades(esquemas, "AprovacaoPendenteWebDto"));
        Assert.Equal(["aliasDoContexto", "aliasesVinculados", "cancelamentoSolicitadoEm", "comErro", "etapas", "iniciadaEm", "modoDoContexto", "resumo"],
            Propriedades(esquemas, "DetalheDaExecucaoWebDto"));
        Assert.Equal(["agente", "codigoDeSaida", "comErro", "encerradaEm", "escrita", "estado", "iniciadaEm", "numero", "sessao", "tentativa", "tipo"],
            Propriedades(esquemas, "EtapaWebDto"));
        Assert.Equal(["itens", "proximoCursor"], Propriedades(esquemas, "PaginaWebDtoOfDemandaWebDto"));
        // Nenhum esquema do contrato tem campo de texto livre do ledger.
        foreach (var esquema in esquemas.EnumerateObject().Where(e => e.Name.Contains("WebDto", StringComparison.Ordinal)))
            Assert.DoesNotContain(Propriedades(esquemas, esquema.Name), p => p is "objetivo" or "erro" or "motivo" or "motivoDoCancelamento" or
                "titulo" or "resultado" or "alvo" or "solicitante" or "parametros" or "instrucoes" or "responsabilidades");
        // Enumerações como texto, com os valores do contrato.
        Assert.Equal(Enum.GetNames<EstadoDaExecucaoWeb>(), esquemas.GetProperty("EstadoDaExecucaoWeb").GetProperty("enum").EnumerateArray()
            .Select(v => v.GetString()));
    }

    // A semântica publicada de todas é a do acompanhamento real: a listagem passa pelo caso de uso de verdade, que pede ao ledger
    // todas as não terminais e o corte de terminais de cada valor (10 no padrão e com false, 50 com true).
    [Fact]
    public async Task ExecucoesSeguemOsCortesDeTerminaisPublicados()
    {
        var pedidos = new List<int>();
        var repositorio = CasoFalso.Criar<IExecucaoRepository>(new()
        {
            ["ListarDoProprietarioAsync"] = a => { lock (pedidos) pedidos.Add((int)a[1]!); return CasoFalso.Vazio; }
        });
        T Recusa<T>() where T : class => CasoFalso.Criar<T>(new());
        var acompanhamento = new AcompanhamentoDeExecucoesAppService(Recusa<IFilaDeTrabalho>(), repositorio,
            Recusa<IEtapaDaExecucaoRepository>(), Recusa<IEventoDeOrquestracaoRepository>(), Recusa<ISessaoDeAgenteRepository>(),
            Recusa<IVersaoDoAgenteRepository>(), Recusa<IAgenteRepository>());
        var host = Host(configurar: services =>
            services.Replace(ServiceDescriptor.Singleton<IAcompanhamentoDeExecucoesAppService>(acompanhamento)));
        var sessao = Sessao();

        foreach (var rota in new[] { "execucoes", "execucoes?todas=false", "execucoes?todas=true" })
            Assert.Empty(await ItensAsync(host, sessao, rota));
        Assert.Equal([AcompanhamentoDeExecucoesAppService.EncerradasRecentes, AcompanhamentoDeExecucoesAppService.EncerradasRecentes,
            AcompanhamentoDeExecucoesAppService.EncerradasEmTodas], pedidos);
    }

    // O contrato e a validação saem da mesma declaração: cada parâmetro de consulta publicado é aceito pela listagem com um valor
    // da forma publicada (todos juntos), e um parâmetro fora do documento é recusado com a lista exata dos publicados.
    [Fact]
    public async Task CadaParametroPublicadoNoOpenApiEAceitoEONaoPublicadoERecusado()
    {
        var host = Host(ambiente: "Development");
        var sessao = Sessao();
        using var cliente = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Https) });
        var caminhos = JsonDocument.Parse(await cliente.GetStringAsync("/openapi/v1.json")).RootElement.GetProperty("paths");
        var listagens = caminhos.EnumerateObject().Where(c => c.Name.StartsWith($"{Prefixo}/", StringComparison.Ordinal) &&
            !c.Name.Contains('{') && Listagens.Contains(c.Name[(Prefixo.Length + 1)..])).Select(c => c.Name[(Prefixo.Length + 1)..]).ToArray();
        Assert.Equal(Listagens.Order(), listagens.Order());
        foreach (var listagem in listagens)
        {
            var publicados = caminhos.GetProperty($"{Prefixo}/{listagem}").GetProperty("get").GetProperty("parameters").EnumerateArray()
                .Where(p => p.GetProperty("in").GetString() == "query").ToArray();
            var nomes = publicados.Select(p => p.GetProperty("name").GetString()!).ToArray();
            Assert.Contains("limite", nomes);
            Assert.Contains("cursor", nomes);
            var filtros = nomes.Where(n => n is not ("limite" or "cursor")).ToArray();

            // Todos os publicados (menos o cursor, que só vale vindo de uma página anterior) com um valor da forma publicada.
            var consulta = string.Join("&", publicados.Where(p => p.GetProperty("name").GetString() != "cursor")
                .Select(p => $"{p.GetProperty("name").GetString()}={Uri.EscapeDataString(ValorDaForma(p.GetProperty("schema")))}"));
            await JsonAsync(host, sessao, $"{listagem}?{consulta}");

            // O cursor publicado é o proximoCursor devolvido.
            var primeira = await JsonAsync(host, sessao, $"{listagem}?limite=1");
            if (primeira.GetProperty("proximoCursor").GetString() is { } cursor)
                await JsonAsync(host, sessao, $"{listagem}?limite=1&cursor={cursor}");

            var resposta = await Requisitar(host, sessao, $"{Prefixo}/{listagem}?naoPublicado=true");
            Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
            var erro = JsonDocument.Parse(await resposta.Content.ReadAsStringAsync()).RootElement.GetProperty("errors")
                .GetProperty("naoPublicado")[0].GetString();
            Assert.Equal(filtros.Length == 0
                ? "Parâmetro desconhecido: esta listagem aceita só limite e cursor."
                : $"Parâmetro desconhecido: esta listagem aceita {string.Join(", ", filtros)}, limite e cursor.", erro);
        }

        // Um valor qualquer que respeita o esquema publicado: o máximo, o primeiro da enumeração, true ou uma chave que casa o padrão.
        static string ValorDaForma(JsonElement esquema) => esquema.GetProperty("type").GetString() switch
        {
            "integer" => esquema.GetProperty("maximum").GetRawText(),
            "boolean" => "true",
            "string" when esquema.TryGetProperty("enum", out var valores) => valores[0].GetString()!,
            "string" => "alpha",
            var tipo => throw new Xunit.Sdk.XunitException($"Tipo de parâmetro sem valor de teste: {tipo}")
        };
    }

    // ---- apoio ----

    private static JsonElement Sem(JsonElement objeto, string campo) => objeto.ValueKind != JsonValueKind.Object ? objeto
        : JsonSerializer.SerializeToElement(objeto.EnumerateObject().Where(p => p.Name != campo).ToDictionary(p => p.Name, p => p.Value));

    private static string[] Campo(IEnumerable<JsonElement> itens, string campo) => itens.Select(i => i.GetProperty(campo).ToString() ?? "").ToArray();

    private static void Mesmos(JsonElement web, JsonElement cli, params string[] campos)
    {
        foreach (var campo in campos)
        {
            var (deWeb, daCli) = (Valor(web, campo), Valor(cli, campo));
            Assert.True(JsonElement.DeepEquals(deWeb, daCli), $"{campo}: web {deWeb.GetRawText()} ≠ CLI {daCli.GetRawText()}");
        }

        static JsonElement Valor(JsonElement item, string campo) =>
            item.TryGetProperty(campo, out var valor) ? valor : JsonDocument.Parse("null").RootElement;
    }

    private static string[] Propriedades(JsonElement esquemas, string nome) =>
        esquemas.GetProperty(nome).GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    private async Task<JsonElement[]> ItensAsync(WebApplicationFactory<Dante.WebApi.Program> host, string sessao, string rota,
        int? limite = 100)
    {
        var pagina = await JsonAsync(host, sessao, limite is null ? rota : $"{rota}{(rota.Contains('?') ? '&' : '?')}limite={limite}");
        return pagina.GetProperty("itens").EnumerateArray().ToArray();
    }

    private async Task<JsonElement> JsonAsync(WebApplicationFactory<Dante.WebApi.Program> host, string sessao, string rota)
    {
        var resposta = await Requisitar(host, sessao, $"{Prefixo}/{rota}");
        var corpo = await resposta.Content.ReadAsStringAsync();
        Assert.True(resposta.StatusCode == HttpStatusCode.OK, $"{rota}: {resposta.StatusCode} {corpo}");
        Assert.True(resposta.Headers.CacheControl!.NoStore);
        return JsonDocument.Parse(corpo).RootElement;
    }

    private async Task<string> CorpoAsync(WebApplicationFactory<Dante.WebApi.Program> host, string sessao, string rota) =>
        (await JsonAsync(host, sessao, rota)).GetRawText();

    private async Task<HttpResponseMessage> Requisitar(WebApplicationFactory<Dante.WebApi.Program> host, string? sessao, string caminho,
        HttpMethod? metodo = null)
    {
        var cliente = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Https), HandleCookies = false });
        descartaveis.Add(cliente);
        using var requisicao = new HttpRequestMessage(metodo ?? HttpMethod.Get, caminho);
        if (sessao is not null) requisicao.Headers.Add("Cookie", $"{ConfiguracaoDoAcessoWeb.CookieDaSessao}={sessao}");
        var resposta = await cliente.SendAsync(requisicao);
        descartaveis.Add(resposta);
        return resposta;
    }

    private CofreDoAcessoWeb Cofre() => new(new ParametrosDoAcessoWeb(Diretorio, TimeSpan.FromMinutes(5), 5,
        TimeSpan.FromMinutes(720), TimeSpan.FromHours(168), 10), TimeProvider.System);

    private string Sessao()
    {
        var cofre = Cofre();
        return cofre.Trocar(cofre.EmitirCodigo())!.Token;
    }

    // real: a composição da WebApi com banco configurado (inalcançável) e sem os casos de uso falsos.
    // dados: false, a composição da WebApi sem banco nem os dados de teste.
    private WebApplicationFactory<Dante.WebApi.Program> Host(string ambiente = "Production", DonoDaWeb? dono = null, bool real = false,
        Action<IServiceCollection>? configurar = null, bool dados = true)
    {
        var factory = new WebApplicationFactory<Dante.WebApi.Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(ambiente);
            builder.UseSetting("AcessoWeb:Habilitado", "true");
            builder.UseSetting("AcessoWeb:Diretorio", Diretorio);
            builder.UseSetting("AcessoWeb:TentativasNaoAutenticadasPorMinuto", "600");
            builder.UseSetting("Identidades:Donos:principal", "web:1");
            if (real)
            {
                builder.UseSetting("ConnectionStrings:Dante", "Host=127.0.0.1;Port=9;Database=nao_conectar;Username=x;Password=x;Timeout=2");
                builder.UseSetting("Orquestracao:Habilitada", "true");
            }
            builder.ConfigureTestServices(services =>
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.Replace(ServiceDescriptor.Singleton(dono ?? DonoDaWeb.DaConfiguracao(Identidades)));
                if (!real && dados) mundo.Registrar(services);
                configurar?.Invoke(services);
            });
        });
        descartaveis.Add(factory);
        return factory;
    }

    private sealed class AmbienteDeTeste : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Dante.WebApi";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    // Porta de processo de agente que recusa qualquer uso (e anota qual foi tentado).
    public class LancadorRecusado : DispatchProxy
    {
        private List<string>? chamados;

        internal static object Criar(Type porta, List<string>? chamados = null)
        {
            var proxy = DispatchProxy.Create(porta, typeof(LancadorRecusado));
            ((LancadorRecusado)proxy).chamados = chamados;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? metodo, object?[]? args)
        {
            if (chamados is not null) lock (chamados) chamados.Add(metodo!.Name);
            throw new InvalidOperationException($"A WebApi não abre processo de agente ({metodo?.Name}).");
        }
    }

    // Caso de uso falso: cada método responde pelo nome; o que não foi declarado falha. Vazio devolve lista vazia do tipo pedido.
    public class CasoFalso : DispatchProxy
    {
        internal static readonly object Vazio = new();
        private Dictionary<string, Func<object?[], object?>> respostas = [];
        private Action? aoChamar;

        internal static T Criar<T>(Dictionary<string, Func<object?[], object?>> respostas, Action? aoChamar = null) where T : class
        {
            var proxy = DispatchProxy.Create<T, CasoFalso>();
            var falso = (CasoFalso)(object)proxy;
            (falso.respostas, falso.aoChamar) = (respostas, aoChamar);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? metodo, object?[]? args)
        {
            aoChamar?.Invoke();
            if (!respostas.TryGetValue(metodo!.Name, out var responder)) throw new NotSupportedException($"Caso falso: {metodo.Name}");
            var valor = responder(args ?? []);
            var tipo = metodo.ReturnType.IsGenericType && metodo.ReturnType.GetGenericTypeDefinition() == typeof(Task<>)
                ? metodo.ReturnType.GetGenericArguments()[0] : null;
            if (ReferenceEquals(valor, Vazio)) valor = Array.CreateInstance((tipo ?? metodo.ReturnType).GetGenericArguments()[0], 0);
            return tipo is null ? valor : typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(tipo).Invoke(null, [valor]);
        }
    }

    // O "banco": cadastro, projetos e demandas reais em memória; execuções, esteira, aprovações e roteiro como o ledger os devolveria,
    // com os textos livres preenchidos pela sentinela. Dono: telegram:42; outro dono: telegram:7.
    private sealed class Mundo : IDisposable
    {
        private readonly CadastroDeGruposEmMemoria cadastro = new(new CadastroDeAgentesEmMemoria());
        private readonly DemandasEmMemoria.Loja loja = new();
        private readonly List<(long Usuario, ResumoDaExecucaoDto Resumo, DetalheDaExecucaoDto? Detalhe)> execucoes = [];
        private readonly List<AprovacaoDeAcaoDto> acoes = [];
        private readonly List<string> processos = [];
        private ServiceProvider cadastros = null!;
        private ServiceProvider cli = null!;
        private int chamadas;

        public Guid AcaoPendente { get; } = Guid.NewGuid();
        public Guid AcaoAlheia { get; } = Guid.NewGuid();
        public Guid PedidoDoResultado { get; } = Guid.NewGuid();
        public string DemandaAlheia { get; private set; } = "";
        public int Chamadas => Volatile.Read(ref chamadas);

        // Usos de processo de agente tentados por qualquer caminho (deve ficar vazio).
        public IReadOnlyList<string> Processos { get { lock (processos) return processos.ToArray(); } }

        private ICadastroDeAgentesAppService Agentes => cadastros.GetRequiredService<ICadastroDeAgentesAppService>();
        private ICadastroDeGruposAppService Grupos => cadastros.GetRequiredService<ICadastroDeGruposAppService>();

        public async Task PrepararAsync()
        {
            cadastros = cadastro.Provider();
            await CadastroDeGruposAppServiceTests.CriarAgentesAsync(Agentes);
            await Agentes.CriarAsync(new NovoAgenteDto("claude-doc", new ConfiguracaoDoAgenteDto
            {
                Driver = AgentKind.Claude, Capacidades = [CapacidadeDoAgente.Pesquisar], Instrucoes = Livre
            }, 1, "Documentação", Livre));
            var eng = await Grupos.CriarAsync(new NovoGrupoDto("eng", CadastroDeGruposAppServiceTests.Configuracao() with
            {
                Participantes = [new("dev", "codex-dev", true, Livre), new("rev", "codex-rev", false, Livre)]
            }, 1, "Equipe de engenharia"));
            await Grupos.AtivarAsync("eng", 1, eng.VersaoAtual!.HashDaConfiguracao, 1);

            var (projetos, demandas) = DemandasEmMemoria.Servicos(loja, cadastro);
            var dono = DemandasEmMemoria.Dono;
            await projetos.CriarAsync(dono, new NovoProjetoOperacionalDto("alpha", "Projeto Alfa") { Grupos = ["eng"], Agentes = ["codex-dev"] });
            await projetos.CriarAsync(dono, new NovoProjetoOperacionalDto("beta", "Projeto Beta") { Grupos = ["eng"] });
            await projetos.ArquivarAsync(dono, "beta");
            await projetos.CriarAsync(DemandasEmMemoria.OutroDono, new NovoProjetoOperacionalDto("gama", "Projeto Gama") { Grupos = ["eng"] });
            await demandas.CriarAsync(dono, Demanda("alpha", "k1") with { Prioridade = PrioridadeDaDemanda.Alta, Pronta = true });
            await demandas.CriarAsync(dono, Demanda("alpha", "k2") with { Prioridade = PrioridadeDaDemanda.Critica });
            DemandaAlheia = (await demandas.CriarAsync(DemandasEmMemoria.OutroDono, Demanda("gama", "k3"))).Demanda.Codigo;

            Execucao(42, 5, TipoDeExecucao.Roteiro, EstadoDaExecucao.AguardandoAprovacao, Agora.AddHours(-1), espera: MotivoDaEspera.AguardandoAprovacao);
            Execucao(42, 7, TipoDeExecucao.Tarefa, EstadoDaExecucao.Falhou, Agora.AddMinutes(-30), agente: "codex-dev v1");
            Execucao(42, 3, TipoDeExecucao.Avulsa, EstadoDaExecucao.Concluida, Agora.AddHours(-3), antiga: true);
            Execucao(7, 9, TipoDeExecucao.Tarefa, EstadoDaExecucao.Pendente, Agora, espera: MotivoDaEspera.NaFila);
            acoes.Add(Acao(AcaoPendente, 42, EstadoDaAprovacaoDeAcao.Pendente, Agora.AddMinutes(-20)));
            acoes.Add(Acao(Guid.NewGuid(), 42, EstadoDaAprovacaoDeAcao.Aprovada, Agora.AddMinutes(-10)));
            acoes.Add(Acao(AcaoAlheia, 7, EstadoDaAprovacaoDeAcao.Pendente, Agora.AddMinutes(-5)));

            var servicos = new ServiceCollection().AddApplication();
            Registrar(servicos);
            cli = servicos.BuildServiceProvider();
        }

        public void NovaExecucao(long numero) => Execucao(42, numero, TipoDeExecucao.Tarefa, EstadoDaExecucao.Pendente, Agora.AddSeconds(numero),
            espera: MotivoDaEspera.NaFila);

        // A mesma resposta que o socket daria ao painel da CLI, pelo dono ligado à CLI local.
        public async Task<JsonElement> SupervisaoAsync(params string[] comando)
        {
            var comandos = new ComandosDaSupervisao(cli.GetRequiredService<IServiceScopeFactory>(), null!, null!, null!,
                ConfiguracaoDeIdentidades.Ler(Identidades));
            var resposta = await comandos.AtenderAsync(UidDaCli, new PedidoDaSupervisao(ProtocoloDaSupervisao.Versao, comando), default);
            Assert.True(resposta.Codigo == 0, resposta.Erro);
            return resposta.Dados!.Value;
        }

        // As portas do cadastro, de projetos e de demandas em memória, sob os casos de uso reais de quem compõe (a WebApi ou a CLI); os
        // lançadores de processo de agente anotam qualquer uso e recusam.
        public void Registrar(IServiceCollection services)
        {
            var sessao = new DemandasEmMemoria(loja);
            void Caso<T>(T instancia) where T : class => services.Replace(ServiceDescriptor.Singleton(instancia));
            void Porta<T>(T instancia) where T : class => Caso(Contado(instancia));
            Porta<IAgenteRepository>(cadastro.Agentes);
            Porta<IVersaoDoAgenteRepository>(cadastro.Agentes);
            Porta<IGrupoDeAgentesRepository>(cadastro);
            Porta<IVersaoDoGrupoRepository>(cadastro);
            Porta<IAtivacaoDeVersaoDoGrupoRepository>(cadastro);
            Porta<IUnitOfWorkDaOrquestracao>(cadastro);
            Porta<IProjetoOperacionalRepository>(sessao);
            Porta<IDemandaRepository>(sessao);
            Porta<IDependenciaDeDemandaRepository>(sessao);
            foreach (var porta in Lancadores)
                services.Replace(ServiceDescriptor.Singleton(porta, LancadorRecusado.Criar(porta, processos)));
            // Dependência opcional das demandas (cancelar em execução): nenhuma consulta a usa.
            Caso(CasoFalso.Criar<IControleDeExecucoesAppService>(new(), Contar));
            Caso(CasoFalso.Criar<IAcompanhamentoDeExecucoesAppService>(new()
            {
                ["ListarAsync"] = a => Do(a[0]).Where(e => (bool)a[1]! || !e.Antiga).OrderByDescending(e => e.Resumo.CriadaEm)
                    .Select(e => e.Resumo).ToArray(),
                ["ObterAsync"] = a => Do(a[0]).Where(e => string.Equals(e.Resumo.Codigo, (string)a[1]!, StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.Detalhe).FirstOrDefault()
            }, Contar));
            Caso(CasoFalso.Criar<IAutorizacoesPreviasAppService>(new()
            {
                ["ListarAsync"] = a => Dono(a[0]) ? new[] { Autorizacao() } : Array.Empty<AutorizacaoPreviaDto>()
            }, Contar));
            Caso(CasoFalso.Criar<IAprovacoesDeAcaoAppService>(new()
            {
                ["ListarEmAbertoAsync"] = a => acoes.Where(x => ((ProprietarioDaExecucao)a[0]!).EDono(x.CanalDoDono, x.IdDoDono) &&
                    x.Estado is EstadoDaAprovacaoDeAcao.Pendente or EstadoDaAprovacaoDeAcao.Aprovada).ToArray(),
                ["ListarRecentesAsync"] = a => acoes.Where(x => ((ProprietarioDaExecucao)a[0]!).EDono(x.CanalDoDono, x.IdDoDono))
                    .OrderByDescending(x => x.CriadaEm).ToArray()
            }, Contar));
            Caso(CasoFalso.Criar<IRoteirosAppService>(new()
            {
                ["ObterDoProprietarioAsync"] = a => Dono(a[0]) && string.Equals((string)a[1]!, "E5", StringComparison.OrdinalIgnoreCase) ? Roteiro() : null,
                ["ObterVereditoAsync"] = _ => null
            }, Contar));
            // Só para o "estado" da CLI.
            Caso(CasoFalso.Criar<IFilaDeTrabalho>(new() { ["ListarAtivosAsync"] = _ => CasoFalso.Vazio }));
            Caso(CasoFalso.Criar<IReservaDeWorktreeRepository>(new() { ["ListarDaExecucaoAsync"] = _ => CasoFalso.Vazio }));
            Caso(CasoFalso.Criar<IEventoDeOrquestracaoRepository>(new() { ["ListarDaExecucaoAsync"] = _ => CasoFalso.Vazio }));
        }

        private void Contar() => Interlocked.Increment(ref chamadas);

        private T Contado<T>(T real) where T : class
        {
            var proxy = DispatchProxy.Create<T, Repasse>();
            ((Repasse)(object)proxy).Configurar(real, Contar);
            return proxy;
        }

        private static bool Dono(object? dono) => ((ProprietarioDaExecucao)dono!).EDono("telegram", 42);

        private IEnumerable<(ResumoDaExecucaoDto Resumo, DetalheDaExecucaoDto? Detalhe, bool Antiga)> Do(object? dono)
        {
            lock (execucoes)
                return execucoes.Where(e => ((ProprietarioDaExecucao)dono!).EDono("telegram", e.Usuario))
                    .Select(e => (e.Resumo, e.Detalhe, e.Resumo.Codigo == "J000003")).ToArray();
        }

        private void Execucao(long usuario, long numero, TipoDeExecucao tipo, EstadoDaExecucao estado, DateTimeOffset criadaEm,
            string? agente = null, MotivoDaEspera? espera = null, bool antiga = false)
        {
            var terminal = estado is EstadoDaExecucao.Concluida or EstadoDaExecucao.Falhou or EstadoDaExecucao.Cancelada;
            var resumo = new ResumoDaExecucaoDto
            {
                Codigo = tipo == TipoDeExecucao.Avulsa ? $"J{numero:D6}" : $"E{numero}", Numero = numero, Tipo = tipo, Estado = estado,
                Terminal = terminal, Agente = agente, EtapaAtual = 1, TotalDeEtapas = 1,
                EstadoDaEtapaAtual = terminal ? EstadoDaEtapa.Falhou : EstadoDaEtapa.Pendente, Tentativa = 1, Espera = espera,
                CancelamentoSolicitado = numero == 7, CriadaEm = criadaEm, EncerradaEm = terminal ? criadaEm.AddMinutes(5) : null
            };
            var falhou = estado == EstadoDaExecucao.Falhou;
            var detalhe = new DetalheDaExecucaoDto
            {
                Resumo = resumo, ModoDoContexto = "repositorio", AliasDoContexto = "@dante", AliasesVinculados = ["@docs"],
                Objetivo = Livre, Motivo = Livre, Erro = falhou ? Livre : null, IniciadaEm = criadaEm.AddMinutes(1),
                CancelamentoSolicitadoEm = numero == 7 ? criadaEm.AddMinutes(2) : null, MotivoDoCancelamento = Livre,
                Etapas =
                [
                    new EtapaExibidaDto
                    {
                        Numero = 1, Tipo = TipoDeEtapa.TurnoDeAgente, Estado = resumo.EstadoDaEtapaAtual!.Value, Tentativa = 1,
                        Agente = AgentKind.Codex, Modelo = Livre, Esforco = Livre, Sessao = "S12", CodigoDeSaida = falhou ? 2 : null,
                        Erro = falhou ? Livre : null, Motivo = Livre, IniciadaEm = criadaEm.AddMinutes(1)
                    }
                ]
            };
            lock (execucoes) execucoes.Add((usuario, resumo, detalhe));
        }

        private static AprovacaoDeAcaoDto Acao(Guid id, long usuario, EstadoDaAprovacaoDeAcao estado, DateTimeOffset criadaEm) =>
            new(id, "pr", Livre, ClasseDeRisco.EfeitoExterno, Livre, "E5", Livre, "telegram", usuario, Hash, estado, criadaEm,
                criadaEm.AddHours(1), null, Livre, Livre, [new ParametroExibidoDto("corpo", Livre)]);

        private static AutorizacaoPreviaDto Autorizacao() => new(Guid.NewGuid(), "@dante", EstadoDaAutorizacaoPrevia.Ativa, true, ["eng"],
            ["pr"], [418], 1, null, Hash, Agora.AddDays(-1), null, Hash, Livre,
            [new IssueDaEsteiraDto(418, "E5", EstadoDaExecucao.AguardandoAprovacao, EstadoDaIssueDaEsteira.EmAndamento, Livre, 515, Agora)]);

        private RoteiroDaExecucaoDto Roteiro() => new()
        {
            IdExecucao = Guid.NewGuid(), Codigo = "E5", Estado = EstadoDaExecucao.AguardandoAprovacao, AliasDoRepositorio = "@dante",
            NomeDoGrupo = "eng", ObjetivoRedigido = Livre,
            Pedidos = [new PedidoDeAprovacaoDto(PedidoDoResultado, 2, HashDoArtefato, EstadoDoPedidoDeAprovacao.Pendente, null, null, Livre,
                Agora.AddMinutes(-15))]
        };

        private static NovaDemandaDto Demanda(string projeto, string chave) =>
            new(projeto, $"{Livre} título", $"{Livre} objetivo", Dante.Domain.Demandas.TipoDeDestinatario.Grupo, "eng", OrigemDaDemanda.Conversa,
                chave) { CriteriosDeAceite = [Livre], ReferenciaDaOrigem = Livre };

        public void Dispose()
        {
            cli?.Dispose();
            cadastros?.Dispose();
        }
    }

    // Repassa ao caso de uso real, contando a chamada.
    public class Repasse : DispatchProxy
    {
        private object real = null!;
        private Action contar = null!;

        internal void Configurar(object instancia, Action aoChamar) => (real, contar) = (instancia, aoChamar);

        protected override object? Invoke(MethodInfo? metodo, object?[]? args)
        {
            contar();
            try { return metodo!.Invoke(real, args); }
            catch (TargetInvocationException erro) when (erro.InnerException is not null) { throw erro.InnerException; }
        }
    }
}
