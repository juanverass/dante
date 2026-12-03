using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Cli;
using Dante.Cli.Transporte;
using Dante.WebApi;
using Dante.WebApi.CliRemota;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Dante.Tests;

// #365 (AD-88): endurecimento do transporte remoto antes do primeiro uso real.
// * Limite antes de autenticar, por origem da conexão: credencial ausente, malformada, desconhecida ou revogada e
//   requisição sem TLS fora de loopback contam; esgotado, 429 com Retry-After para qualquer credencial, sem hash, sem
//   consulta e com um único aviso de auditoria por janela; o cliente válido não consome; origens independentes, IPv6
//   por /64 e cabeçalhos ignorados; concorrência nunca passa do limite; revogação concorrente nunca serve o revogado.
// * TLS real (Kestrel em 127.0.0.1, porta efêmera, certificado autoassinado gerado no teste): o cliente de produção
//   recusa o certificado não confiável sem enviar o token; com o certificado fixado no transporte de teste, o plano sai.
// * Cofre: link simbólico (inclusive quebrado) e diretório gravável por outros recusados na leitura e na gravação, sem
//   enviar nem sobrescrever; o blob do Gerenciador de Credenciais vazio, ímpar ou grande demais nunca vira "sem
//   credencial" que o gerar sobrescreveria.
public sealed partial class CliRemotaTests
{
    private const string CabecalhoDeOrigem = "X-Teste-Origem";

    // ---- limite antes de autenticar ----

    [Fact]
    public async Task CredenciaisInvalidasEsgotamAOrigemEO429NaoDizNadaDaCredencial()
    {
        var relogio = new RelogioManual();
        using var cliente = Cliente(HostComLimite(relogio, tentativas: 3));

        var recusas = new[]
        {
            await DeAsync(cliente, "198.51.100.1", null),
            await DeAsync(cliente, "198.51.100.1", "dcli_curto"),
            await DeAsync(cliente, "198.51.100.1", CredencialRemota.Gerar())
        };
        Assert.All(recusas, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));

        // Esgotada: inválida, válida ou sem credencial, a resposta é a mesma, sem autenticar nem consultar.
        var depois = new List<HttpResponseMessage>();
        for (var i = 0; i < 20; i++) depois.Add(await DeAsync(cliente, "198.51.100.1", CredencialRemota.Gerar()));
        depois.Add(await DeAsync(cliente, "198.51.100.1", token));
        depois.Add(await DeAsync(cliente, "198.51.100.1", null));
        foreach (var resposta in depois)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, resposta.StatusCode);
            Assert.InRange(resposta.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
            Assert.False(resposta.Headers.Contains("WWW-Authenticate"));
            Assert.Equal("application/problem+json", resposta.Content.Headers.ContentType!.MediaType);
            Assert.DoesNotContain("dcli_", await resposta.Content.ReadAsStringAsync());
        }
        Assert.Empty(planos.Pedidos);
        Assert.Equal(3, auditoria.Mensagens.Count(m => m.Contains("recusada (cliente")));
        Assert.Single(auditoria.Mensagens, m => m.Contains("esgotou as tentativas sem autenticação"));
        Assert.All(auditoria.Mensagens, m => Assert.DoesNotContain("dcli_", m));

        // A janela acaba: a credencial válida volta a autenticar e a inválida volta a ser 401.
        relogio.Avancar(LimiteDeTentativasDaCliRemota.Janela);
        Assert.Equal(HttpStatusCode.OK, (await DeAsync(cliente, "198.51.100.1", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, "198.51.100.1", CredencialRemota.Gerar())).StatusCode);
        Assert.Single(planos.Pedidos);
    }

    // O cliente válido continua no próprio limite (LimitePorMinuto): autenticar devolve a tentativa, inclusive quando o
    // pedido depois é recusado por gramática ou repositório.
    [Fact]
    public async Task ClienteValidoNaoConsomeAsTentativasDaOrigem()
    {
        using var cliente = Cliente(HostComLimite(new RelogioManual(), tentativas: 2));

        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.OK, (await DeAsync(cliente, "198.51.100.2", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DeAsync(cliente, "198.51.100.2", token, "repo=@app&grupo=engenharia")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DeAsync(cliente, "198.51.100.2", token, "repo=@dante")).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, "198.51.100.2", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, "198.51.100.2", null)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await DeAsync(cliente, "198.51.100.2", token)).StatusCode);
        Assert.Equal(10, planos.Pedidos.Count);
    }

    // A origem é o endereço da conexão: X-Forwarded-For e afins não a trocam; IPv6 conta pelo /64.
    [Fact]
    public async Task OrigensSaoIndependentesECabecalhoNaoTrocaAOrigem()
    {
        using var cliente = Cliente(HostComLimite(new RelogioManual(), tentativas: 1));

        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, "203.0.113.10", null)).StatusCode);
        foreach (var cabecalho in new[] { "X-Forwarded-For", "X-Real-IP", "Forwarded", "Tailscale-User-Login" })
        {
            using var requisicao = Requisicao("203.0.113.10", null);
            requisicao.Headers.TryAddWithoutValidation(cabecalho, cabecalho == "Forwarded" ? "for=192.0.2.1" : "192.0.2.1");
            Assert.Equal(HttpStatusCode.TooManyRequests, (await cliente.SendAsync(requisicao)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, "203.0.113.11", null)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, "2001:db8:1:2::1", null)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await DeAsync(cliente, "2001:db8:1:2:ffff:ffff:ffff:ff", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, "2001:db8:1:3::1", null)).StatusCode);
        // IPv4 mapeado em IPv6 é o mesmo IPv4.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await DeAsync(cliente, "::ffff:203.0.113.11", null)).StatusCode);
    }

    [Fact]
    public async Task CredencialRevogadaContaComoTentativaSemAutenticacao()
    {
        using var cliente = Cliente(HostComLimite(new RelogioManual(), tentativas: 2,
            extra: new() { ["CliRemota:Clientes:notebook:Revogado"] = "true" }));

        var codigos = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++) codigos.Add((await DeAsync(cliente, "198.51.100.3", token)).StatusCode);

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], codigos);
        Assert.Empty(planos.Pedidos);
    }

    // Sem TLS fora de loopback também conta: o log de recusa de transporte não cresce sem limite.
    [Fact]
    public async Task SemTlsForaDeLoopbackContaNoLimiteDaOrigem()
    {
        var factory = HostComLimite(new RelogioManual(), tentativas: 2);
        using var cliente = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost/") });

        var codigos = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++) codigos.Add((await DeAsync(cliente, "203.0.113.20", token)).StatusCode);

        Assert.Equal([HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests,
            HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], codigos);
        Assert.Equal(2, auditoria.Mensagens.Count(m => m.Contains("sem TLS fora de loopback")));
        Assert.Empty(planos.Pedidos);
    }

    // Reservar antes de autenticar, sob trava: com 100 tentativas inválidas simultâneas e limite 10, exatamente 10
    // chegam à autenticação (e ao log); nenhuma corrida deixa passar uma a mais.
    [Fact]
    public async Task TentativasConcorrentesNuncaPassamDoLimite()
    {
        using var cliente = Cliente(HostComLimite(new RelogioManual(), tentativas: 10));

        var respostas = await Task.WhenAll(Enumerable.Range(0, 100)
            .Select(_ => Task.Run(() => DeAsync(cliente, "198.51.100.4", CredencialRemota.Gerar()))));

        Assert.Equal(10, respostas.Count(r => r.StatusCode == HttpStatusCode.Unauthorized));
        Assert.Equal(90, respostas.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        Assert.Equal(10, auditoria.Mensagens.Count(m => m.Contains("credencial desconhecida recusada")));
        Assert.Single(auditoria.Mensagens, m => m.Contains("esgotou as tentativas sem autenticação"));
    }

    // Requisições válidas concorrentes com a revogação: cada resposta é 200 ou 401 (nunca 500), cada 200 é um plano
    // servido, e depois de revogar nenhuma passa.
    [Fact]
    public async Task RevogacaoConcorrenteNuncaServeOClienteRevogado()
    {
        var mutavel = new ConfiguracaoMutavel();
        using var cliente = Cliente(HostComLimite(new RelogioManual(), tentativas: 600, mutavel: mutavel,
            extra: new() { ["CliRemota:LimitePorMinuto"] = "600" }));

        var consultas = Enumerable.Range(0, 60).Select(_ => Task.Run(() => DeAsync(cliente, "198.51.100.5", token))).ToList();
        var alternancia = Task.Run(async () =>
        {
            for (var i = 0; i < 10; i++)
            {
                mutavel.Definir("CliRemota:Clientes:notebook:Revogado", i % 2 == 0 ? "true" : "false");
                await Task.Yield();
            }
            mutavel.Definir("CliRemota:Clientes:notebook:Revogado", "true");
        });
        var respostas = await Task.WhenAll(consultas);
        await alternancia;

        Assert.All(respostas, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized }));
        Assert.Equal(respostas.Count(r => r.StatusCode == HttpStatusCode.OK), planos.Pedidos.Count);
        var servidos = planos.Pedidos.Count;
        var depois = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => DeAsync(cliente, "198.51.100.5", token))));
        Assert.All(depois, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
        Assert.Equal(servidos, planos.Pedidos.Count);
    }

    // A CLI mostra o 429 da origem como falha do transporte (6), sem fallback, sem token na saída.
    [Fact]
    public async Task CliRecebe429DaOrigemComoFalhaRemotaSemToken()
    {
        var factory = HostComLimite(new RelogioManual(), tentativas: 1);
        using (var cliente = Cliente(factory)) await DeAsync(cliente, null, null);

        var resultado = await CliAsync(factory.Server.CreateHandler(), ["esteira", "plano", "--repo", "dante", "--grupo",
            "engenharia", "--modo", "remoto", "--json"]);

        Assert.Equal(CodigosDeSaida.FalhaRemota, resultado.Codigo);
        Assert.Empty(resultado.Saida);
        Assert.Contains("tentativas sem autenticação", resultado.Erros);
        Assert.DoesNotContain(token, resultado.Erros);
        Assert.Empty(planos.Pedidos);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("601")]
    [InlineData("muitas")]
    public void LimiteDeTentativasForaDaFaixaImpedeAPartida(string valor)
    {
        var erro = Record.Exception(() => Host(new() { ["CliRemota:TentativasNaoAutenticadasPorMinuto"] = valor }).CreateClient());
        Assert.NotNull(erro);
        Assert.DoesNotContain(CredencialRemota.Hash(token), erro.ToString());
    }

    [Theory]
    [InlineData(null, "-")]
    [InlineData("127.0.0.1", "loopback")]
    [InlineData("::1", "loopback")]
    [InlineData("::ffff:127.0.0.1", "loopback")]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("fd7a:115c:a1e0::1", "fd7a:115c:a1e0::/64")]
    public void ParticaoEOEnderecoDaConexao(string? endereco, string esperada) =>
        Assert.Equal(esperada, LimiteDeTentativasDaCliRemota.Particao(endereco is null ? null : IPAddress.Parse(endereco)));

    // Devolver só vale na janela da reserva; tabela cheia recusa origem nova (fail-closed) e se poda quando as janelas
    // vencem.
    [Fact]
    public void LimiteDevolveSoNaJanelaDaReservaEFechaComATabelaCheia()
    {
        var relogio = new RelogioManual();
        var limite = new LimiteDeTentativasDaCliRemota(relogio);

        var antiga = limite.Reservar("a", 1);
        Assert.True(antiga.Concedida);
        relogio.Avancar(LimiteDeTentativasDaCliRemota.Janela);
        Assert.True(limite.Reservar("a", 1).Concedida);
        limite.Devolver("a", antiga);
        Assert.False(limite.Reservar("a", 1).Concedida);

        for (var i = 0; limite.Reservar("o" + i, 1).Concedida; i++)
            Assert.True(i < LimiteDeTentativasDaCliRemota.OrigensAcompanhadas);
        var cheia = limite.Reservar("nova", 1);
        Assert.False(cheia.Concedida);
        Assert.False(limite.Reservar("outra-nova", 1).Avisar);
        relogio.Avancar(LimiteDeTentativasDaCliRemota.Janela);
        Assert.True(limite.Reservar("nova", 1).Concedida);
    }

    // ---- TLS real em loopback ----

    // O cliente de produção valida o certificado pelo sistema, sem opção de ignorá-lo: o handshake falha, o código é 6
    // e nenhuma requisição HTTP (com o token) chega ao host.
    [Fact]
    public async Task CertificadoNaoConfiavelERecusadoSemEnviarOToken()
    {
        using var certificado = CertificadoAutoassinado();
        await using var host = await KestrelComTlsAsync(certificado);
        var fonte = new FonteRemotaDoPlanoDaEsteira(host.Endereco, CofreComToken(), limiteDeTempo: TimeSpan.FromSeconds(20));

        var falha = await Assert.ThrowsAsync<FalhaDoModoRemotoException>(() =>
            fonte.PlanejarAsync(new PedidoDoPlanoDaEsteiraDto("@dante", "engenharia"), CancellationToken.None));

        Assert.Equal(FalhaDoModoRemoto.Tls, falha.Falha);
        Assert.DoesNotContain(token, falha.ToString());
        Assert.Empty(planos.Pedidos);
        Assert.DoesNotContain(auditoria.Mensagens, m => m.Contains("recusada"));
    }

    // Com o certificado fixado no transporte de teste, o mesmo host serve o plano por HTTPS de verdade, e o canal sem
    // TLS em loopback continua aceito só porque é loopback.
    [Fact]
    public async Task TlsRealComCertificadoFixadoServeOPlano()
    {
        using var certificado = CertificadoAutoassinado();
        await using var host = await KestrelComTlsAsync(certificado);
        using var transporte = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, recebido, _, _) =>
                recebido is not null && recebido.GetCertHashString() == certificado.GetCertHashString() }
        };
        var fonte = new FonteRemotaDoPlanoDaEsteira(host.Endereco, CofreComToken(), transporte, TimeSpan.FromSeconds(20));

        var plano = await fonte.PlanejarAsync(new PedidoDoPlanoDaEsteiraDto("@dante", "engenharia"), CancellationToken.None);

        Assert.Equal(PlanoDaEsteiraJson.Formato, plano.Formato);
        Assert.Equal("@dante", Assert.Single(planos.Pedidos).Alias);
        Assert.Contains(auditoria.Mensagens, m => m.Contains("plano servido ao cliente notebook"));
    }

    // ---- cofre ----

    // Link simbólico no caminho do token: recusado na leitura (mesmo apontando para um token válido do usuário, ou
    // quebrado) e na gravação, sem criar nada onde o link aponta.
    [Fact]
    public void CofreRecusaLinkSimbolicoNaLeituraENaGravacao()
    {
        var alvo = Path.Combine(diretorio, "alvo");
        File.WriteAllText(alvo, token + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(alvo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var link = Path.Combine(diretorio, "link");
        var quebrado = Path.Combine(diretorio, "quebrado");
        var inexistente = Path.Combine(diretorio, "nao-existe");
        try
        {
            File.CreateSymbolicLink(link, alvo);
            File.CreateSymbolicLink(quebrado, inexistente);
        }
        catch (Exception erro) when (erro is IOException or UnauthorizedAccessException)
        {
            if (OperatingSystem.IsWindows()) return; // sem privilégio de criar link no Windows
            throw;
        }

        foreach (var caminho in new[] { link, quebrado })
        {
            var cofre = new CofreEmArquivo(caminho, "o cofre de teste");
            Assert.Equal(FalhaDoModoRemoto.CredencialInsegura, Assert.Throws<FalhaDoModoRemotoException>(cofre.Ler).Falha);
            var gravar = Assert.Throws<FalhaDoModoRemotoException>(() => cofre.Gravar(CredencialRemota.Gerar()));
            Assert.Equal(FalhaDoModoRemoto.CredencialInsegura, gravar.Falha);
        }
        Assert.Equal(token, File.ReadAllText(alvo).Trim());
        Assert.False(File.Exists(inexistente));
    }

    // Diretório do token gravável por grupo ou outros (sem sticky bit): recusado na leitura e na gravação, sem corrigir
    // nem gravar; com sticky bit (como /tmp), aceito.
    [Theory]
    [InlineData("770", false)]
    [InlineData("707", false)]
    [InlineData("1777", true)]
    [InlineData("750", true)]
    public void CofreRecusaDiretorioQueOutrosPodemAlterar(string modo, bool aceito)
    {
        if (OperatingSystem.IsWindows()) return;
        var pasta = Path.Combine(diretorio, "pasta-" + modo);
        Directory.CreateDirectory(pasta);
        var arquivo = Path.Combine(pasta, "token-remoto");
        File.WriteAllText(arquivo, token + "\n");
        File.SetUnixFileMode(arquivo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetUnixFileMode(pasta, (UnixFileMode)Convert.ToInt32(modo, 8));
        var outro = Path.Combine(pasta, "outro");

        if (aceito)
        {
            Assert.Equal(token, new CofreEmArquivo(arquivo, "o cofre de teste").Ler());
            new CofreEmArquivo(outro, "o cofre de teste").Gravar(CredencialRemota.Gerar());
            Assert.True(File.Exists(outro));
            return;
        }
        var leitura = Assert.Throws<FalhaDoModoRemotoException>(new CofreEmArquivo(arquivo, "o cofre de teste").Ler);
        Assert.Equal(FalhaDoModoRemoto.CredencialInsegura, leitura.Falha);
        var gravacao = Assert.Throws<FalhaDoModoRemotoException>(() =>
            new CofreEmArquivo(outro, "o cofre de teste").Gravar(CredencialRemota.Gerar()));
        Assert.Equal(FalhaDoModoRemoto.CredencialInsegura, gravacao.Falha);
        Assert.False(File.Exists(outro));
        Assert.Equal((UnixFileMode)Convert.ToInt32(modo, 8), File.GetUnixFileMode(pasta));
    }

    // Cofre recusado pela CLI: código 5, nada enviado, nenhuma saída com o token; no gerar, nada gravado e só a
    // mensagem fixa.
    [Theory]
    [InlineData("link")]
    [InlineData("diretorio")]
    public async Task CofreInseguroNaCliNaoEnviaNemGrava(string caso)
    {
        if (OperatingSystem.IsWindows()) return;
        var pasta = Path.Combine(diretorio, "cli-" + caso);
        Directory.CreateDirectory(pasta);
        var arquivo = Path.Combine(pasta, "token-remoto");
        var alvo = Path.Combine(diretorio, "alvo-" + caso);
        File.WriteAllText(alvo, token + "\n");
        File.SetUnixFileMode(alvo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        if (caso == "link") File.CreateSymbolicLink(arquivo, alvo);
        else
        {
            File.Copy(alvo, arquivo);
            File.SetUnixFileMode(pasta, (UnixFileMode)Convert.ToInt32("777", 8));
        }
        var transporte = new TransporteFalso(_ => throw new InvalidOperationException("não deveria enviar"));

        var plano = await CliAsync(transporte, ["esteira", "plano", "--repo", "dante", "--grupo", "engenharia", "--modo",
            "remoto"], cofre: new CofreEmArquivo(arquivo, "o cofre de teste"));
        var gerar = await ComandoAsync(new() { ["DANTE_REMOTO_TOKEN_ARQUIVO"] = arquivo }, "remoto", "credencial", "gerar");

        Assert.Equal(CodigosDeSaida.AutenticacaoRecusada, plano.Codigo);
        Assert.Contains("não está protegida", plano.Erros);
        Assert.Empty(transporte.Requisicoes);
        Assert.Equal(CodigosDeSaida.AutenticacaoRecusada, gerar.Codigo);
        Assert.Empty(gerar.Saida);
        foreach (var texto in new[] { plano.Saida, plano.Erros, gerar.Erros }) Assert.DoesNotContain(token, texto);
        Assert.Equal(token, File.ReadAllText(alvo).Trim());
    }

    // O blob do Gerenciador de Credenciais, decodificado como no Windows (a API em si só roda no Windows): vazio é "sem
    // credencial"; tamanho ímpar ou acima de 4096 bytes é malformado, nunca "sem credencial".
    [Fact]
    public void BlobDoGerenciadorDeCredenciaisNuncaViraAusenteQuandoMalformado()
    {
        var cofre = new GerenciadorDeCredenciaisDoWindows("dante-cli-teste");

        Assert.Null(cofre.Decodificar([]));
        Assert.Null(cofre.Decodificar(Encoding.Unicode.GetBytes("  \n")));
        Assert.Equal(token, cofre.Decodificar(Encoding.Unicode.GetBytes(token + "\r\n")));
        foreach (var blob in new[] { new byte[] { 0x41 }, new byte[4098], Encoding.Unicode.GetBytes(new string('x', 2049)) })
        {
            var erro = Assert.Throws<FalhaDoModoRemotoException>(() => cofre.Decodificar(blob));
            Assert.Equal(FalhaDoModoRemoto.CredencialMalformada, erro.Falha);
        }
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(FalhaDoModoRemoto.CofreIndisponivel, Assert.Throws<FalhaDoModoRemotoException>(cofre.Ler).Falha);
            Assert.Equal(FalhaDoModoRemoto.CofreIndisponivel,
                Assert.Throws<FalhaDoModoRemotoException>(() => cofre.Gravar(token)).Falha);
        }
    }

    // ---- apoio ----

    private WebApplicationFactory<Dante.WebApi.Program> HostComLimite(RelogioManual relogio, int tentativas,
        Dictionary<string, string?>? extra = null, ConfiguracaoMutavel? mutavel = null)
    {
        var valores = new Dictionary<string, string?>(extra ?? [])
        {
            ["CliRemota:TentativasNaoAutenticadasPorMinuto"] = tentativas.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        return Host(valores, mutavel: mutavel, servicos: services => services
            .Replace(ServiceDescriptor.Singleton(new LimiteDeTentativasDaCliRemota(relogio)))
            .AddSingleton<IStartupFilter>(new OrigemPorCabecalho()));
    }

    private static HttpRequestMessage Requisicao(string? origem, string? autorizacao,
        string consulta = "repo=@dante&grupo=engenharia")
    {
        var requisicao = new HttpRequestMessage(HttpMethod.Get, Rota(consulta));
        if (origem is not null) requisicao.Headers.TryAddWithoutValidation(CabecalhoDeOrigem, origem);
        if (autorizacao is not null) requisicao.Headers.Authorization = new AuthenticationHeaderValue("Bearer", autorizacao);
        return requisicao;
    }

    private static async Task<HttpResponseMessage> DeAsync(HttpClient cliente, string? origem, string? autorizacao,
        string consulta = "repo=@dante&grupo=engenharia")
    {
        using var requisicao = Requisicao(origem, autorizacao, consulta);
        var resposta = await cliente.SendAsync(requisicao);
        await resposta.Content.LoadIntoBufferAsync();
        return resposta;
    }

    private static X509Certificate2 CertificadoAutoassinado()
    {
        using var chave = RSA.Create(2048);
        var pedido = new CertificateRequest("CN=dante-teste-365", chave, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var nomes = new SubjectAlternativeNameBuilder();
        nomes.AddIpAddress(IPAddress.Loopback);
        nomes.AddDnsName("localhost");
        pedido.CertificateExtensions.Add(nomes.Build());
        pedido.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var gerado = pedido.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(gerado.Export(X509ContentType.Pkcs12), null);
    }

    // A WebApi com a mesma composição da CliRemota (AddWebApi, AddCliRemota, UsarPipelineHttp, UsarCliRemota) num Kestrel
    // real só em 127.0.0.1, porta efêmera, HTTPS com o certificado dado. Nada fica escutando depois do teste.
    private async Task<KestrelDeTeste> KestrelComTlsAsync(X509Certificate2 certificado)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CliRemota:Habilitada"] = "true",
            ["CliRemota:Clientes:notebook:HashDoToken"] = CredencialRemota.Hash(token),
            ["CliRemota:Clientes:notebook:Repositorios:0"] = "@dante",
            ["CliRemota:Clientes:notebook:Permissoes:0"] = "esteira.plano.ler"
        });
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, escuta => escuta.UseHttps(certificado)));
        builder.Logging.ClearProviders().AddProvider(auditoria);
        builder.Services.AddWebApi().AddCliRemota(builder.Configuration, homeDoHost: diretorio);
        builder.Services.AddScoped<IPlanoDaEsteiraAppService>(_ => planos);
        var app = builder.Build();
        app.UsarPipelineHttp();
        app.UsarCliRemota();
        await app.StartAsync();
        var endereco = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        Assert.StartsWith("https://127.0.0.1:", endereco);
        return new KestrelDeTeste(app, new Uri(endereco + "/"));
    }

    private sealed record KestrelDeTeste(WebApplication App, Uri Endereco) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private sealed class RelogioManual : TimeProvider
    {
        private DateTimeOffset agora = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => agora;

        public void Avancar(TimeSpan intervalo) => agora += intervalo;
    }

    // Só nos testes: a origem da conexão vem de um cabeçalho do próprio teste (o TestServer não tem conexão real).
    private sealed class OrigemPorCabecalho : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((contexto, proximo) =>
            {
                contexto.Connection.RemoteIpAddress = contexto.Request.Headers.TryGetValue(CabecalhoDeOrigem, out var valor)
                    ? IPAddress.Parse(valor.ToString())
                    : null;
                return proximo(contexto);
            });
            next(app);
        };
    }
}
