using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dante.Cli;
using Dante.Cli.Argumentos;
using Dante.Cli.Transporte;
using Dante.Infrastructure.AcessoWeb;
using Dante.WebApi.AcessoWeb;
using Dante.WebApi.CliRemota;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.Tests;

// #405 (AD-136): autenticação do dono para a interface web. Código de uso único gerado no host pela CLI local, sessão em
// cookie com só o hash no arquivo do host, renovação, lista e revogação (inclusive depois de reiniciar), proteção contra
// requisição forjada em toda alteração, limite por origem antes de autenticar, HTTPS ou loopback, desligado por padrão
// e separação entre a credencial da CLI remota e a sessão web. Nenhum teste abre rede: a WebApi roda em memória.
public sealed class AcessoWebTests : IDisposable
{
    private const string Https = "https://localhost/";
    private readonly string raiz = Directory.CreateTempSubdirectory("dante-acesso-web-").FullName;
    private readonly RelogioDoAcessoWeb relogio = new(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
    private readonly List<IDisposable> descartaveis = [];

    private string Diretorio => Path.Combine(raiz, "estado");

    public void Dispose()
    {
        foreach (var descartavel in descartaveis) descartavel.Dispose();
        Directory.Delete(raiz, recursive: true);
    }

    // ---- desligado por padrão e configuração ----

    [Fact]
    public async Task DesabilitadoPorPadraoNaoExpoeEndpointsNemCompoeNada()
    {
        using var semNada = new WebApplicationFactory<Dante.WebApi.Program>();
        var desligado = Host(new() { ["AcessoWeb:Habilitado"] = "false" });
        foreach (var factory in new[] { semNada, desligado })
        {
            using var cliente = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Https) });
            Assert.Equal(HttpStatusCode.NotFound, (await cliente.GetAsync("/api/web/v1/antiforgery")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await cliente.GetAsync("/api/web/v1/sessoes")).StatusCode);
            Assert.Null(factory.Services.GetService<CofreDoAcessoWeb>());
        }
        Assert.False(Directory.Exists(Diretorio));
    }

    [Theory]
    [InlineData("AcessoWeb:Diretorio", "relativo/estado")]
    [InlineData("AcessoWeb:Diretorio", "")]
    [InlineData("AcessoWeb:ValidadeDoCodigoEmMinutos", "0")]
    [InlineData("AcessoWeb:ValidadeDoCodigoEmMinutos", "16")]
    [InlineData("AcessoWeb:TentativasPorCodigo", "11")]
    [InlineData("AcessoWeb:InatividadeDaSessaoEmMinutos", "abc")]
    [InlineData("AcessoWeb:TentativasNaoAutenticadasPorMinuto", "0")]
    [InlineData("AcessoWeb:InatividadeDaSessaoEmMinutos", "600")] // acima da duração máxima de 1 hora (abaixo)
    public void ConfiguracaoInvalidaImpedeAPartida(string chave, string valor)
    {
        var extra = new Dictionary<string, string?> { [chave] = valor };
        if (chave == "AcessoWeb:InatividadeDaSessaoEmMinutos" && valor == "600")
            extra["AcessoWeb:DuracaoMaximaDaSessaoEmHoras"] = "1";
        var erro = Record.Exception(() => Host(extra).CreateClient());
        Assert.NotNull(erro);
        Assert.DoesNotContain(raiz, erro.ToString());
    }

    // ---- entrada por código ----

    [Fact]
    public async Task CodigoGeradoNoHostAbreSessaoEmCookieSeguroEOArquivoSoTemHashes()
    {
        var host = Host();
        var navegador = Navegador(host);
        var codigo = Cofre().EmitirCodigo();
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", codigo);

        var resposta = await navegador.EntrarAsync(codigo.ToLowerInvariant().Replace("-", " "));

        Assert.Equal(HttpStatusCode.OK, resposta.StatusCode);
        var cookie = Assert.Single(resposta.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith(ConfiguracaoDoAcessoWeb.CookieDaSessao + "=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("expires=", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.True(resposta.Headers.CacheControl!.NoStore);

        var atual = await navegador.GetAsync("/api/web/v1/sessao");
        Assert.Equal(HttpStatusCode.OK, atual.StatusCode);
        var sessao = await atual.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(sessao.GetProperty("atual").GetBoolean());

        var conteudo = await File.ReadAllTextAsync(Path.Combine(Diretorio, CofreDoAcessoWeb.NomeDoArquivo));
        Assert.DoesNotContain(navegador.Sessao!, conteudo);
        Assert.DoesNotContain(codigo.Replace("-", ""), conteudo);
        Assert.DoesNotContain(codigo, conteudo);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(Diretorio, CofreDoAcessoWeb.NomeDoArquivo)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Diretorio));
        }
    }

    [Fact]
    public async Task CodigoUsadoVencidoOuEsgotadoERecusadoComARespostaDeUmCodigoErrado()
    {
        var host = Host(new()
        {
            ["AcessoWeb:TentativasPorCodigo"] = "3", ["AcessoWeb:TentativasNaoAutenticadasPorMinuto"] = "50"
        });

        // Errado (referência).
        Cofre().EmitirCodigo();
        var errado = await Recusa(await Navegador(host).EntrarAsync("AAAA-AAAA"));

        // Usado.
        var usado = Cofre().EmitirCodigo();
        Assert.Equal(HttpStatusCode.OK, (await Navegador(host).EntrarAsync(usado)).StatusCode);
        var reuso = await Recusa(await Navegador(host).EntrarAsync(usado));

        // Vencido.
        var vencido = Cofre().EmitirCodigo();
        relogio.Avancar(TimeSpan.FromMinutes(5));
        var expirado = await Recusa(await Navegador(host).EntrarAsync(vencido));

        // Tentado além do limite: três erradas descartam o código, e o certo deixa de valer.
        var esgotado = Cofre().EmitirCodigo();
        for (var i = 0; i < 3; i++) await Navegador(host).EntrarAsync("BBBB-BBBB");
        var alemDoLimite = await Recusa(await Navegador(host).EntrarAsync(esgotado));

        // Formato inválido também é só um código errado.
        var malformado = await Recusa(await Navegador(host).EntrarAsync("<script>"));

        Assert.All(new[] { reuso, expirado, alemDoLimite, malformado }, corpo => Assert.Equal(errado, corpo));
    }

    // O contador de falhas vive no arquivo e o limite vem da configuração de cada processo: se a WebApi reinicia com um
    // limite menor que as falhas já gravadas, o código certo é recusado (e descartado) como qualquer código errado.
    [Fact]
    public async Task LimiteReduzidoEntreInstanciasRecusaCodigoComFalhasJaGravadas()
    {
        var antes = Host(new()
        {
            ["AcessoWeb:TentativasPorCodigo"] = "5", ["AcessoWeb:TentativasNaoAutenticadasPorMinuto"] = "50"
        });
        Cofre().EmitirCodigo();
        var errado = await Recusa(await Navegador(antes).EntrarAsync("AAAA-AAAA"));

        var codigo = Cofre().EmitirCodigo();
        for (var i = 0; i < 3; i++) await Recusa(await Navegador(antes).EntrarAsync("BBBB-BBBB"));
        antes.Dispose();

        var depois = Host(new()
        {
            ["AcessoWeb:TentativasPorCodigo"] = "3", ["AcessoWeb:TentativasNaoAutenticadasPorMinuto"] = "50"
        });
        Assert.Equal(errado, await Recusa(await Navegador(depois).EntrarAsync(codigo)));
        Assert.Empty(Cofre().Listar());

        // Descartado: nem uma instância com o limite antigo aceita o código depois disso.
        Assert.Null(Cofre().Trocar(codigo));
        Assert.DoesNotContain("\"codigo\":{",
            await File.ReadAllTextAsync(Path.Combine(Diretorio, CofreDoAcessoWeb.NomeDoArquivo)));
    }

    [Fact]
    public async Task GerarOutroCodigoInvalidaOAnterior()
    {
        var host = Host();
        var primeiro = Cofre().EmitirCodigo();
        var segundo = Cofre().EmitirCodigo();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Navegador(host).EntrarAsync(primeiro)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Navegador(host).EntrarAsync(segundo)).StatusCode);
    }

    [Theory]
    [InlineData("""{"codigo":"AAAA-AAAA","extra":1}""", "application/json")]
    [InlineData("""{"codigo":7}""", "application/json")]
    [InlineData("""["AAAA-AAAA"]""", "application/json")]
    [InlineData("codigo=AAAA-AAAA", "text/plain")]
    public async Task PedidoDeEntradaForaDaFormaE400SemConsumirOCodigo(string corpo, string tipo)
    {
        var host = Host(new() { ["AcessoWeb:TentativasPorCodigo"] = "1" });
        var codigo = Cofre().EmitirCodigo();
        var navegador = Navegador(host);
        await navegador.ObterAntiforgeryAsync();

        var resposta = await navegador.EnviarAsync(HttpMethod.Post, "/api/web/v1/sessao",
            new StringContent(corpo, Encoding.UTF8, tipo));

        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Navegador(host).EntrarAsync(codigo)).StatusCode);
    }

    // ---- sessão: expiração, renovação, lista e revogação ----

    [Fact]
    public async Task SessaoRenovaComUsoExpiraPorInatividadeENuncaPassaDoLimite()
    {
        var host = Host(new()
        {
            ["AcessoWeb:InatividadeDaSessaoEmMinutos"] = "60", ["AcessoWeb:DuracaoMaximaDaSessaoEmHoras"] = "2"
        });
        var navegador = Navegador(host);
        await navegador.EntrarAsync(Cofre().EmitirCodigo());
        var inicial = await SessaoAsync(navegador);

        relogio.Avancar(TimeSpan.FromMinutes(40));
        var renovada = await SessaoAsync(navegador);
        Assert.True(renovada.GetProperty("expiraEm").GetDateTimeOffset() > inicial.GetProperty("expiraEm").GetDateTimeOffset());

        // Usada de 40 em 40 minutos, vive até o limite absoluto de 2 horas, e não além.
        relogio.Avancar(TimeSpan.FromMinutes(40));
        Assert.Equal(HttpStatusCode.OK, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);
        relogio.Avancar(TimeSpan.FromMinutes(39));
        Assert.Equal(HttpStatusCode.OK, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);
        relogio.Avancar(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.Unauthorized, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);

        // Inatividade: outra sessão, parada por mais de uma hora.
        var parada = Navegador(host);
        await parada.EntrarAsync(Cofre().EmitirCodigo());
        relogio.Avancar(TimeSpan.FromMinutes(61));
        Assert.Equal(HttpStatusCode.Unauthorized, (await parada.GetAsync("/api/web/v1/sessao")).StatusCode);
        Assert.Empty(Cofre().Listar());
    }

    [Fact]
    public async Task ListaERevogacaoPelaWebDerrubamASessaoNaRequisicaoSeguinte()
    {
        var host = Host();
        var notebook = Navegador(host);
        await notebook.EntrarAsync(Cofre().EmitirCodigo());
        var celular = Navegador(host);
        await celular.EntrarAsync(Cofre().EmitirCodigo());

        var lista = await (await notebook.GetAsync("/api/web/v1/sessoes")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, lista.GetArrayLength());
        var idDoCelular = lista.EnumerateArray().Single(s => !s.GetProperty("atual").GetBoolean()).GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.NoContent,
            (await notebook.EnviarAsync(HttpMethod.Delete, $"/api/web/v1/sessoes/{idDoCelular}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await celular.GetAsync("/api/web/v1/sessao")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await notebook.EnviarAsync(HttpMethod.Delete, $"/api/web/v1/sessoes/{idDoCelular}")).StatusCode);

        // Sair revoga a própria sessão.
        Assert.Equal(HttpStatusCode.NoContent, (await notebook.EnviarAsync(HttpMethod.Delete, "/api/web/v1/sessao")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await notebook.GetAsync("/api/web/v1/sessao")).StatusCode);
        Assert.Empty(Cofre().Listar());
    }

    // O estado vive no arquivo do host, não na memória do processo: a sessão sobrevive ao reinício, e uma revogação feita
    // por outro processo (a CLI local) ou antes do reinício continua valendo depois dele.
    [Fact]
    public async Task RevogacaoValeNaRequisicaoSeguinteInclusiveDepoisDeReiniciar()
    {
        var antes = Host();
        var mantida = Navegador(antes);
        await mantida.EntrarAsync(Cofre().EmitirCodigo());
        var revogada = Navegador(antes);
        await revogada.EntrarAsync(Cofre().EmitirCodigo());
        var idRevogada = (await SessaoAsync(revogada)).GetProperty("id").GetString()!;

        // Revogada pela CLI local (outro cofre, como outro processo): a requisição seguinte já é recusada.
        Assert.True(Cofre().Revogar(idRevogada));
        Assert.Equal(HttpStatusCode.Unauthorized, (await revogada.GetAsync("/api/web/v1/sessao")).StatusCode);
        antes.Dispose();

        var depois = Host();
        Assert.Equal(HttpStatusCode.OK, (await mantida.Em(depois).GetAsync("/api/web/v1/sessao")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await revogada.Em(depois).GetAsync("/api/web/v1/sessao")).StatusCode);

        Assert.Equal(1, Cofre().RevogarTodas());
        depois.Dispose();
        Assert.Equal(HttpStatusCode.Unauthorized, (await mantida.Em(Host()).GetAsync("/api/web/v1/sessao")).StatusCode);
    }

    [Fact]
    public async Task SessaoInexistenteOuMalformadaNoCookieE401()
    {
        var host = Host();
        foreach (var token in new[] { CofreDoAcessoWeb.PrefixoDoToken + new string('A', 43), "qualquer", "" })
        {
            var navegador = Navegador(host);
            navegador.Sessao = token;
            Assert.Equal(HttpStatusCode.Unauthorized, (await navegador.GetAsync("/api/web/v1/sessoes")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Navegador(host).GetAsync("/api/web/v1/sessao")).StatusCode);
    }

    [Fact]
    public void PassarDoLimiteDeSessoesAtivasRevogaAMaisAntiga()
    {
        var cofre = Cofre();
        var emitidas = new List<SessaoEmitida>();
        for (var i = 0; i <= ParametrosDoAcessoWeb.SessoesAtivas; i++)
        {
            emitidas.Add(cofre.Trocar(cofre.EmitirCodigo())!);
            relogio.Avancar(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(ParametrosDoAcessoWeb.SessoesAtivas, cofre.Listar().Count);
        Assert.Null(cofre.Autenticar(emitidas[0].Token));
        Assert.Equal([emitidas[0].Sessao.Id], emitidas[^1].Descartadas);
        Assert.NotNull(cofre.Autenticar(emitidas[^1].Token));
    }

    // ---- proteção contra requisição forjada ----

    [Fact]
    public async Task AlteracaoSemProtecaoContraRequisicaoForjadaERecusada()
    {
        var host = Host();
        var codigo = Cofre().EmitirCodigo();

        // Entrada sem token: recusada antes do endpoint, e o código continua valendo.
        var semToken = Navegador(host);
        var entrada = await semToken.EnviarAsync(HttpMethod.Post, "/api/web/v1/sessao",
            JsonContent.Create(new { codigo }), antiforgery: false);
        Assert.Equal(HttpStatusCode.Forbidden, entrada.StatusCode);

        var navegador = Navegador(host);
        await navegador.EntrarAsync(codigo);
        var outra = Navegador(host);
        await outra.EntrarAsync(Cofre().EmitirCodigo());
        var idDaOutra = (await SessaoAsync(outra)).GetProperty("id").GetString();

        // Revogar sem token, com token falso, com o token anônimo de antes da entrada ou com o de outra sessão: 403.
        var anonimo = navegador.TokenAnonimo;
        foreach (var token in new string?[] { null, "falso", anonimo, outra.Token })
        {
            var resposta = await navegador.EnviarAsync(HttpMethod.Delete, $"/api/web/v1/sessoes/{idDaOutra}",
                antiforgery: false, token: token);
            Assert.Equal(HttpStatusCode.Forbidden, resposta.StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await outra.GetAsync("/api/web/v1/sessao")).StatusCode);

        // Sem o cookie do antiforgery, o cabeçalho sozinho também não vale.
        navegador.Csrf = null;
        Assert.Equal(HttpStatusCode.Forbidden,
            (await navegador.EnviarAsync(HttpMethod.Delete, "/api/web/v1/sessao", antiforgery: false,
                token: navegador.Token)).StatusCode);
        Assert.Equal(2, Cofre().Listar().Count);
    }

    // Uma alteração recusada pela proteção contra requisição forjada não renova a sessão; uma aceita, sim.
    [Fact]
    public async Task AlteracaoRecusadaNaoRenovaASessao()
    {
        var host = Host(new()
        {
            ["AcessoWeb:InatividadeDaSessaoEmMinutos"] = "60", ["AcessoWeb:DuracaoMaximaDaSessaoEmHoras"] = "2"
        });
        var navegador = Navegador(host);
        await navegador.EntrarAsync(Cofre().EmitirCodigo());
        var original = Assert.Single(Cofre().Listar());

        relogio.Avancar(TimeSpan.FromMinutes(40));
        foreach (var caminho in new[] { "/api/web/v1/sessao", $"/api/web/v1/sessoes/{original.Id}" })
            Assert.Equal(HttpStatusCode.Forbidden,
                (await navegador.EnviarAsync(HttpMethod.Delete, caminho, antiforgery: false)).StatusCode);
        var depoisDaRecusa = Assert.Single(Cofre().Listar());
        Assert.Equal(original.ExpiraEm, depoisDaRecusa.ExpiraEm);
        Assert.Equal(original.RenovadaEm, depoisDaRecusa.RenovadaEm);

        // A expiração original continua valendo: passada ela, a sessão cai.
        relogio.Avancar(TimeSpan.FromMinutes(21));
        Assert.Equal(HttpStatusCode.Unauthorized, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);

        // Com o token válido, a alteração aceita renova antes do endpoint.
        var outra = Navegador(host);
        await outra.EntrarAsync(Cofre().EmitirCodigo());
        var terceira = Navegador(host);
        await terceira.EntrarAsync(Cofre().EmitirCodigo());
        var idDaTerceira = (await SessaoAsync(terceira)).GetProperty("id").GetString();
        var antes = (await SessaoAsync(outra)).GetProperty("expiraEm").GetDateTimeOffset();
        relogio.Avancar(TimeSpan.FromMinutes(40));
        Assert.Equal(HttpStatusCode.NoContent,
            (await outra.EnviarAsync(HttpMethod.Delete, $"/api/web/v1/sessoes/{idDaTerceira}")).StatusCode);
        Assert.True(Assert.Single(Cofre().Listar()).ExpiraEm > antes);
    }

    // ---- credencial da CLI remota e sessão web não se substituem ----

    [Fact]
    public async Task CredencialDaCliRemotaNaoValeComoSessaoWebEViceVersa()
    {
        var tokenDaCli = CredencialRemota.Gerar();
        var host = Host(new()
        {
            ["CliRemota:Habilitada"] = "true",
            ["CliRemota:Clientes:notebook:HashDoToken"] = CredencialRemota.Hash(tokenDaCli),
            ["CliRemota:Clientes:notebook:Repositorios:0"] = "@dante",
            ["CliRemota:Clientes:notebook:Permissoes:0"] = "esteira.plano.ler"
        });
        var navegador = Navegador(host);
        await navegador.EntrarAsync(Cofre().EmitirCodigo());
        var tokenDaSessao = navegador.Sessao!;

        // A credencial da CLI no cabeçalho ou no cookie da sessão não abre a interface web.
        var comBearer = Navegador(host);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await comBearer.GetAsync("/api/web/v1/sessoes", bearer: tokenDaCli)).StatusCode);
        var comCookie = Navegador(host);
        comCookie.Sessao = tokenDaCli;
        Assert.Equal(HttpStatusCode.Unauthorized, (await comCookie.GetAsync("/api/web/v1/sessoes")).StatusCode);

        // A sessão web no cabeçalho ou como cookie não abre o endpoint da CLI.
        var rotaDaCli = ConfiguracaoDaCliRemota.Rota + "?repo=@dante&grupo=engenharia";
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Navegador(host).GetAsync(rotaDaCli, bearer: tokenDaSessao)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await navegador.GetAsync(rotaDaCli)).StatusCode);

        // Cada uma continua valendo no próprio lugar.
        Assert.Equal(HttpStatusCode.OK, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);
    }

    // ---- limite por origem e transporte ----

    [Fact]
    public async Task LimitePorOrigemAntesDeAutenticarNaoConsomeOCodigo()
    {
        var host = Host(new() { ["AcessoWeb:TentativasNaoAutenticadasPorMinuto"] = "3" });
        var codigo = Cofre().EmitirCodigo();

        // Antiforgery anônimo e duas entradas erradas esgotam as três tentativas da origem.
        var atacante = Navegador(host);
        await atacante.ObterAntiforgeryAsync();
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await atacante.EnviarAsync(HttpMethod.Post, "/api/web/v1/sessao",
                JsonContent.Create(new { codigo = "CCCC-CCCC" }))).StatusCode);

        var bloqueada = await Navegador(host).GetAsync("/api/web/v1/antiforgery");
        Assert.Equal(HttpStatusCode.TooManyRequests, bloqueada.StatusCode);
        Assert.NotNull(bloqueada.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await atacante.EnviarAsync(HttpMethod.Post, "/api/web/v1/sessao",
            JsonContent.Create(new { codigo }))).StatusCode);

        // Passada a janela, o código (não lido durante o 429) ainda vale, e entrar devolve a tentativa.
        relogio.Avancar(LimiteDeTentativasDaCliRemota.Janela);
        var dono = Navegador(host);
        Assert.Equal(HttpStatusCode.OK, (await dono.EntrarAsync(codigo)).StatusCode);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await dono.GetAsync("/api/web/v1/sessao")).StatusCode);
    }

    [Fact]
    public async Task SemTlsForaDeLoopbackERecusado()
    {
        var host = Host();
        var codigo = Cofre().EmitirCodigo();
        using var cliente = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://dante.exemplo/"), HandleCookies = false
        });

        Assert.Equal(HttpStatusCode.Forbidden, (await cliente.GetAsync("/api/web/v1/antiforgery")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await cliente.PostAsJsonAsync("/api/web/v1/sessao", new { codigo })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Navegador(host).EntrarAsync(codigo)).StatusCode);
    }

    // Loopback sem TLS (proxy TLS local ou navegador no próprio host): a entrada completa funciona e os cookies continuam
    // Secure.
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task LoopbackSemTlsFazAEntradaCompletaComCookiesSeguros(string ip)
    {
        var host = Host(remoto: IPAddress.Parse(ip));
        var navegador = new NavegadorDeTeste(host, "http://localhost/");

        var antiforgery = await navegador.GetAsync("/api/web/v1/antiforgery");
        Assert.Equal(HttpStatusCode.OK, antiforgery.StatusCode);
        var cookieCsrf = Assert.Single(antiforgery.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith(ConfiguracaoDoAcessoWeb.CookieDoAntiforgery + "=", StringComparison.Ordinal));
        Assert.Contains("secure", cookieCsrf, StringComparison.OrdinalIgnoreCase);

        var entrada = await navegador.EntrarAsync(Cofre().EmitirCodigo());
        Assert.Equal(HttpStatusCode.OK, entrada.StatusCode);
        var cookie = Assert.Single(entrada.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith(ConfiguracaoDoAcessoWeb.CookieDaSessao + "=", StringComparison.Ordinal));
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(entrada.Headers.GetValues("Set-Cookie"),
            c => !c.Contains("secure", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(HttpStatusCode.OK, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await navegador.EnviarAsync(HttpMethod.Delete, "/api/web/v1/sessao", antiforgery: false)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await navegador.EnviarAsync(HttpMethod.Delete, "/api/web/v1/sessao")).StatusCode);
        Assert.Empty(Cofre().Listar());
    }

    // ---- estado do host: fail-closed ----

    [Fact]
    public async Task EstadoCorrompidoOuInseguroRecusaSemRecriar()
    {
        var host = Host();
        var navegador = Navegador(host);
        await navegador.EntrarAsync(Cofre().EmitirCodigo());
        var arquivo = Path.Combine(Diretorio, CofreDoAcessoWeb.NomeDoArquivo);

        var original = await File.ReadAllTextAsync(arquivo);
        await File.WriteAllTextAsync(arquivo, "{ corrompido");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);
        Assert.Throws<AcessoWebIndisponivelException>(() => Cofre().EmitirCodigo());
        Assert.Equal("{ corrompido", await File.ReadAllTextAsync(arquivo));
        await File.WriteAllTextAsync(arquivo, original);
        Assert.Equal(HttpStatusCode.OK, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);

        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(arquivo, File.GetUnixFileMode(arquivo) | UnixFileMode.OtherRead);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);
        File.SetUnixFileMode(arquivo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetUnixFileMode(Diretorio, File.GetUnixFileMode(Diretorio) | UnixFileMode.GroupWrite);
        Assert.Throws<AcessoWebIndisponivelException>(() => Cofre().Listar());
    }

    // Estado indisponível também no endpoint: a entrada sem cookie, com antiforgery válido, recebe 503 (não 500).
    [Fact]
    public async Task EntradaComEstadoIndisponivelE503()
    {
        var host = Host();
        Cofre().EmitirCodigo();
        var arquivo = Path.Combine(Diretorio, CofreDoAcessoWeb.NomeDoArquivo);
        await File.WriteAllTextAsync(arquivo, "{ corrompido");

        var navegador = Navegador(host);
        await navegador.ObterAntiforgeryAsync();
        var resposta = await navegador.EnviarAsync(HttpMethod.Post, "/api/web/v1/sessao",
            JsonContent.Create(new { codigo = "AAAA-AAAA" }));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resposta.StatusCode);
        Assert.True(resposta.Headers.CacheControl!.NoStore);
        Assert.Equal("{ corrompido", await File.ReadAllTextAsync(arquivo));
    }

    // JSON sintaticamente válido, mas incompleto ou adulterado: recusado antes de operar, sem sobrescrever, na CLI e na
    // WebApi.
    public static TheoryData<string> EstadosIncompletosOuAdulterados()
    {
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string datas = "\"criadaEm\":\"2026-12-18T12:00:00+00:00\",\"renovadaEm\":\"2026-12-18T12:00:00+00:00\"," +
            "\"expiraEm\":\"2026-12-19T00:00:00+00:00\",\"limite\":\"2026-12-25T12:00:00+00:00\"";
        string Sessao(string id, string h) => $"{{\"id\":\"{id}\",\"hash\":\"{h}\",{datas}}}";
        return new TheoryData<string>
        {
            "{}",
            "{\"versao\":1}",
            "{\"versao\":1,\"codigo\":null}",
            "{\"codigo\":null,\"sessoes\":[]}",
            "{\"versao\":1,\"codigo\":null,\"sessoes\":null}",
            "{\"versao\":1,\"codigo\":null,\"sessoes\":[null]}",
            "{\"versao\":1,\"codigo\":{\"hash\":\"zz\",\"expiraEm\":\"2026-12-18T12:05:00+00:00\",\"falhas\":0},\"sessoes\":[]}",
            "{\"versao\":1,\"codigo\":{\"expiraEm\":\"2026-12-18T12:05:00+00:00\",\"falhas\":0},\"sessoes\":[]}",
            $"{{\"versao\":1,\"codigo\":null,\"sessoes\":[{Sessao("0123456789abcdef", "nao-e-hex")}]}}",
            $"{{\"versao\":1,\"codigo\":null,\"sessoes\":[{Sessao("0123456789abcdef", hash.ToUpperInvariant())}]}}",
            $"{{\"versao\":1,\"codigo\":null,\"sessoes\":[{Sessao("curto", hash)}]}}",
            $"{{\"versao\":1,\"codigo\":null,\"sessoes\":[{Sessao("0123456789abcdef", hash)},{Sessao("0123456789abcdef", hash)}]}}",
            // Ids distintos com o mesmo hash: o mesmo cookie autenticaria pela segunda entrada depois de revogar a primeira.
            $"{{\"versao\":1,\"codigo\":null,\"sessoes\":[{Sessao("0123456789abcdef", hash)},{Sessao("fedcba9876543210", hash)}]}}",
            $"{{\"versao\":1,\"codigo\":null,\"sessoes\":[{{\"id\":\"0123456789abcdef\",\"hash\":\"{hash}\"}}]}}"
        };
    }

    [Theory]
    [MemberData(nameof(EstadosIncompletosOuAdulterados))]
    public async Task EstadoIncompletoOuAdulteradoRecusaSemSobrescreverNaCliENaWebApi(string conteudo)
    {
        var host = Host();
        var navegador = Navegador(host);
        await navegador.EntrarAsync(Cofre().EmitirCodigo());
        var arquivo = Path.Combine(Diretorio, CofreDoAcessoWeb.NomeDoArquivo);
        await File.WriteAllTextAsync(arquivo, conteudo);

        Assert.Throws<AcessoWebIndisponivelException>(() => Cofre().EmitirCodigo());
        Assert.Throws<AcessoWebIndisponivelException>(() => Cofre().Listar());

        var erros = new StringWriter();
        var cli = new AplicacaoDaCli(_ => throw new InvalidOperationException(), new StringWriter(), erros, acessoWeb: Cofre);
        Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, await cli.ExecutarAsync(["web", "codigo", "gerar"]));
        Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, await cli.ExecutarAsync(["web", "sessoes", "revogar", "--todas"]));
        Assert.DoesNotContain(raiz, erros.ToString());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await navegador.GetAsync("/api/web/v1/sessao")).StatusCode);
        var anonimo = Navegador(host);
        await anonimo.ObterAntiforgeryAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await anonimo.EnviarAsync(HttpMethod.Post, "/api/web/v1/sessao",
            JsonContent.Create(new { codigo = "AAAA-AAAA" }))).StatusCode);

        Assert.Equal(conteudo, await File.ReadAllTextAsync(arquivo));
    }

    // ---- CLI local ----

    [Fact]
    public async Task CliGeraCodigoListaERevogaSoNoHost()
    {
        var saida = new StringWriter();
        var erros = new StringWriter();
        var cli = new AplicacaoDaCli(_ => throw new InvalidOperationException(), saida, erros, acessoWeb: Cofre);

        Assert.Equal(CodigosDeSaida.Sucesso, await cli.ExecutarAsync(["web", "codigo", "gerar"]));
        var codigo = saida.ToString().Trim();
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", codigo);
        Assert.DoesNotContain(codigo, erros.ToString());
        var sessao = Cofre().Trocar(codigo)!;

        saida.GetStringBuilder().Clear();
        Assert.Equal(CodigosDeSaida.Sucesso, await cli.ExecutarAsync(["web", "sessoes", "listar"]));
        Assert.StartsWith(sessao.Sessao.Id + "  criada ", saida.ToString());
        Assert.DoesNotContain(sessao.Token, saida.ToString());

        Assert.Equal(CodigosDeSaida.Sucesso, await cli.ExecutarAsync(["web", "sessoes", "revogar", sessao.Sessao.Id]));
        Assert.Null(Cofre().Autenticar(sessao.Token));
    }

    [Fact]
    public async Task CliRecusaAcessoWebDesligadoForaDoModoLocalOuComArgumentosAbertos()
    {
        var erros = new StringWriter();
        var desligado = new AplicacaoDaCli(_ => throw new InvalidOperationException(), new StringWriter(), erros,
            acessoWeb: () => Dante.Cli.AcessoWeb.AcessoWebLocal.DaConfiguracao(new ConfigurationBuilder().Build()));
        Assert.Equal(CodigosDeSaida.ConfiguracaoInvalida, await desligado.ExecutarAsync(["web", "codigo", "gerar"]));
        Assert.Contains("não está habilitado", erros.ToString());

        var remoto = new AplicacaoDaCli(_ => throw new InvalidOperationException(), new StringWriter(), new StringWriter(),
            ambiente: nome => nome == ConfiguracaoDoModoRemoto.VariavelDoModo ? "remoto" : null, acessoWeb: Cofre);
        Assert.Equal(CodigosDeSaida.UsoInvalido, await remoto.ExecutarAsync(["web", "codigo", "gerar"]));
        Assert.False(Directory.Exists(Diretorio));

        Assert.IsType<ComandoDaCli.Ajuda>(AnalisadorDeArgumentos.Analisar(["web"]));
        Assert.IsType<ComandoDaCli.WebSessoesRevogar>(AnalisadorDeArgumentos.Analisar(["web", "sessoes", "revogar", "--todas"]));
        foreach (var args in new[]
                 {
                     new[] { "web", "codigo", "gerar", "--codigo", "ABCD" }, ["web", "codigo"],
                     ["web", "sessoes", "revogar"], ["web", "sessoes", "revogar", "nao-hex"], ["web", "senha"]
                 })
            Assert.IsType<ComandoDaCli.Invalido>(AnalisadorDeArgumentos.Analisar(args));
    }

    // ---- apoio ----

    private CofreDoAcessoWeb Cofre() => new(new ParametrosDoAcessoWeb(Diretorio, TimeSpan.FromMinutes(5), 5,
        TimeSpan.FromMinutes(720), TimeSpan.FromHours(168), 10), relogio);

    private WebApplicationFactory<Dante.WebApi.Program> Host(Dictionary<string, string?>? extra = null,
        IPAddress? remoto = null)
    {
        var valores = new Dictionary<string, string?>
        {
            ["AcessoWeb:Habilitado"] = "true",
            ["AcessoWeb:Diretorio"] = Diretorio
        };
        foreach (var (chave, valor) in extra ?? []) valores[chave] = valor;
        var factory = new WebApplicationFactory<Dante.WebApi.Program>().WithWebHostBuilder(builder =>
        {
            foreach (var (chave, valor) in valores) builder.UseSetting(chave, valor);
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(relogio));
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                if (remoto is not null) services.AddSingleton<IStartupFilter>(new OrigemDeTeste(remoto));
            });
        });
        descartaveis.Add(factory);
        return factory;
    }

    private static NavegadorDeTeste Navegador(WebApplicationFactory<Dante.WebApi.Program> host) => new(host);

    private static async Task<JsonElement> SessaoAsync(NavegadorDeTeste navegador)
    {
        var resposta = await navegador.GetAsync("/api/web/v1/sessao");
        Assert.Equal(HttpStatusCode.OK, resposta.StatusCode);
        return await resposta.Content.ReadFromJsonAsync<JsonElement>();
    }

    // A recusa como o cliente a vê: status e corpo sem o traceId (que muda a cada requisição).
    private static async Task<string> Recusa(HttpResponseMessage resposta)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, resposta.StatusCode);
        Assert.False(resposta.Headers.Contains("Set-Cookie") &&
            resposta.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(ConfiguracaoDoAcessoWeb.CookieDaSessao)));
        var corpo = await resposta.Content.ReadFromJsonAsync<JsonElement>();
        return string.Join("|", corpo.EnumerateObject().Where(p => p.Name != "traceId").Select(p => $"{p.Name}={p.Value}"));
    }

    // Navegador mínimo: guarda os dois cookies (sessão e antiforgery) e o token do cabeçalho, sem CookieContainer, para
    // que o mesmo navegador possa ser levado para outro host (reinício).
    private sealed class NavegadorDeTeste(WebApplicationFactory<Dante.WebApi.Program> host, string endereco = Https)
    {
        private HttpClient cliente = Criar(host, endereco);

        public string? Sessao { get; set; }
        public string? Csrf { get; set; }
        public string? Token { get; private set; }
        public string? TokenAnonimo { get; private set; }

        public NavegadorDeTeste Em(WebApplicationFactory<Dante.WebApi.Program> outro)
        {
            cliente = Criar(outro, endereco);
            Token = null;
            Csrf = null;
            return this;
        }

        public async Task ObterAntiforgeryAsync()
        {
            var resposta = await GetAsync("/api/web/v1/antiforgery");
            Assert.Equal(HttpStatusCode.OK, resposta.StatusCode);
            Token = (await resposta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
            TokenAnonimo ??= Token;
        }

        public async Task<HttpResponseMessage> EntrarAsync(string codigo)
        {
            await ObterAntiforgeryAsync();
            var resposta = await EnviarAsync(HttpMethod.Post, "/api/web/v1/sessao", JsonContent.Create(new { codigo }));
            if (resposta.StatusCode == HttpStatusCode.OK)
            {
                var corpo = await resposta.Content.ReadFromJsonAsync<JsonElement>();
                Token = corpo.GetProperty("antiforgery").GetString();
            }
            return resposta;
        }

        public Task<HttpResponseMessage> GetAsync(string caminho, string? bearer = null) =>
            EnviarAsync(HttpMethod.Get, caminho, antiforgery: false, bearer: bearer);

        public async Task<HttpResponseMessage> EnviarAsync(HttpMethod metodo, string caminho, HttpContent? conteudo = null,
            bool antiforgery = true, string? token = null, string? bearer = null)
        {
            using var requisicao = new HttpRequestMessage(metodo, caminho) { Content = conteudo };
            var cookies = new List<string>();
            if (Sessao is not null) cookies.Add($"{ConfiguracaoDoAcessoWeb.CookieDaSessao}={Sessao}");
            if (Csrf is not null) cookies.Add($"{ConfiguracaoDoAcessoWeb.CookieDoAntiforgery}={Csrf}");
            if (cookies.Count > 0) requisicao.Headers.Add("Cookie", string.Join("; ", cookies));
            var cabecalho = antiforgery ? Token : token;
            if (cabecalho is not null) requisicao.Headers.Add(ConfiguracaoDoAcessoWeb.CabecalhoDoAntiforgery, cabecalho);
            if (bearer is not null) requisicao.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

            var resposta = await cliente.SendAsync(requisicao);
            if (resposta.Headers.TryGetValues("Set-Cookie", out var definidos))
                foreach (var definido in definidos)
                {
                    var par = definido.Split(';')[0];
                    var igual = par.IndexOf('=');
                    var (nome, valor) = (par[..igual], par[(igual + 1)..]);
                    if (nome == ConfiguracaoDoAcessoWeb.CookieDaSessao) Sessao = valor.Length == 0 ? null : valor;
                    else if (nome == ConfiguracaoDoAcessoWeb.CookieDoAntiforgery) Csrf = valor;
                }
            return resposta;
        }

        private static HttpClient Criar(WebApplicationFactory<Dante.WebApi.Program> host, string endereco) =>
            host.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri(endereco), HandleCookies = false
            });
    }

    // O TestServer não preenche o IP remoto: este filtro o fixa antes do pipeline da WebApi.
    private sealed class OrigemDeTeste(IPAddress remoto) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> proximo) => app =>
        {
            app.Use((contexto, seguinte) =>
            {
                contexto.Connection.RemoteIpAddress = remoto;
                return seguinte(contexto);
            });
            proximo(app);
        };
    }

    private sealed class RelogioDoAcessoWeb(DateTimeOffset inicio) : TimeProvider
    {
        private DateTimeOffset agora = inicio;

        public override DateTimeOffset GetUtcNow() => agora;

        public void Avancar(TimeSpan quanto) => agora += quanto;
    }
}
