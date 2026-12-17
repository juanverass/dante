using System.Net;
using Dante.Cli.Transporte;
using Dante.WebApi.CliRemota;

namespace Dante.Tests;

// #372: o escopo da autenticação da CLI remota é só o endpoint protegido selecionado pelo roteamento. GET /health
// continua público: com a CLI remota habilitada ele responde 200 sem passar pelo esquema CliRemota (nenhuma auditoria de
// credencial recusada) e sem reservar tentativa da origem; o mesmo vale para caminho inexistente sob /api/cli (404). O
// endpoint protegido mantém o 401, a auditoria dentro do limiar e o 429 com Retry-After ao exceder, sem bypass por
// caixa ou caminho alternativo.
public sealed partial class CliRemotaTests
{
    [Fact]
    public async Task HealthAnonimoNaoAutenticaNaoAuditaNemConsomeTentativas()
    {
        using var cliente = Cliente(HostComLimite(new RelogioManual(), tentativas: 2));

        var segredo = CredencialRemota.Gerar();
        foreach (var autorizacao in new[] { null, "Bearer " + segredo, "Bearer dcli_curto", "Basic ZGFudGU6c2VuaGE=" })
            for (var i = 0; i < 5; i++)
            {
                using var requisicao = new HttpRequestMessage(HttpMethod.Get, "/health");
                requisicao.Headers.TryAddWithoutValidation(CabecalhoDeOrigem, "198.51.100.40");
                if (autorizacao is not null) requisicao.Headers.TryAddWithoutValidation("Authorization", autorizacao);
                var resposta = await cliente.SendAsync(requisicao);
                Assert.Equal(HttpStatusCode.OK, resposta.StatusCode);
                Assert.False(resposta.Headers.Contains("WWW-Authenticate"));
            }

        Assert.DoesNotContain(auditoria.Mensagens, m => m.Contains("recusada"));
        Assert.DoesNotContain(auditoria.Mensagens, m => m.Contains("esgotou as tentativas"));

        // A origem continua com as duas tentativas intactas no endpoint protegido: 401 auditado, 401 auditado, 429.
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, "198.51.100.40", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, "198.51.100.40", null)).StatusCode);
        var excedida = await DeAsync(cliente, "198.51.100.40", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, excedida.StatusCode);
        Assert.InRange(excedida.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        Assert.Equal(2, auditoria.Mensagens.Count(m => m.Contains("credencial ausente recusada")));
        Assert.Single(auditoria.Mensagens, m => m.Contains("esgotou as tentativas sem autenticação"));
        Assert.All(auditoria.Mensagens, m => Assert.DoesNotContain(segredo, m));
        Assert.All(auditoria.Mensagens, m => Assert.DoesNotContain(CredencialRemota.Hash(token), m));
        Assert.Empty(planos.Pedidos);

        // Esgotada a origem no endpoint protegido, /health continua 200 para ela.
        using var saude = new HttpRequestMessage(HttpMethod.Get, "/health");
        saude.Headers.TryAddWithoutValidation(CabecalhoDeOrigem, "198.51.100.40");
        Assert.Equal(HttpStatusCode.OK, (await cliente.SendAsync(saude)).StatusCode);
    }

    // Com o host padrão (origem de loopback no TestServer), como no curl da auditoria da #369.
    [Fact]
    public async Task HealthComCliRemotaHabilitadaNaoGeraAuditoriaDeCredencial()
    {
        using var cliente = Cliente(Host());

        Assert.Equal(HttpStatusCode.OK, (await cliente.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await cliente.GetAsync("/health")).StatusCode);

        Assert.DoesNotContain(auditoria.Mensagens, m => m.Contains("credencial"));
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await GetAsync(cliente, "repo=@dante&grupo=engenharia", autorizacao: null)).StatusCode);
        Assert.Single(auditoria.Mensagens, m => m.Contains("credencial ausente recusada"));
    }

    // Variações de caixa chegam ao mesmo endpoint e contam no mesmo limite; caminhos alternativos nunca servem o plano
    // sem credencial.
    [Fact]
    public async Task CaixaECaminhoAlternativoNaoContornamAutenticacaoNemLimite()
    {
        using var cliente = Cliente(HostComLimite(new RelogioManual(), tentativas: 2));
        const string consulta = "?repo=@dante&grupo=engenharia";

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await CaminhoAsync(cliente, "/API/CLI/V1/ESTEIRA/PLANO" + consulta, "198.51.100.41")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await CaminhoAsync(cliente, "/Api/Cli/v1/Esteira/Plano" + consulta, "198.51.100.41")).StatusCode);
        var excedida = await CaminhoAsync(cliente, ConfiguracaoDaCliRemota.Rota + consulta, "198.51.100.41");
        Assert.Equal(HttpStatusCode.TooManyRequests, excedida.StatusCode);
        Assert.NotNull(excedida.Headers.RetryAfter);

        foreach (var alternativo in new[]
                 {
                     "//api/cli/v1/esteira/plano", "/api//cli/v1/esteira/plano", "/api/cli/v1/esteira/plano/",
                     "/api/cli/v1/esteira/./plano", "/api/cli/v1/esteira/x/../plano", "/api/cli/v1/esteira%2Fplano",
                     "/api%2Fcli/v1/esteira/plano", "/health/../api/cli/v1/esteira/plano"
                 })
        {
            var resposta = await CaminhoAsync(cliente, alternativo + consulta, "198.51.100.42");
            Assert.NotEqual(HttpStatusCode.OK, resposta.StatusCode);
        }
        Assert.Empty(planos.Pedidos);
    }

    // Caminho inexistente sob /api/cli (e método não mapeado no caminho do plano) não é o endpoint protegido: em HTTPS,
    // bem acima do limite, responde sem auditoria de recusa e sem consumir as tentativas da origem no plano.
    [Fact]
    public async Task CaminhoInexistenteSobApiCliNaoAuditaNemConsomeTentativas()
    {
        using var cliente = Cliente(HostComLimite(new RelogioManual(), tentativas: 2));
        const string origem = "198.51.100.43";

        foreach (var caminho in new[] { "/api/cli/inexistente", "/API/CLI/inexistente", "/api/cli/v1/esteira/outro", "/api/cli" })
            for (var i = 0; i < 5; i++)
            {
                var resposta = await CaminhoAsync(cliente, caminho, origem);
                Assert.Equal(HttpStatusCode.NotFound, resposta.StatusCode);
                Assert.False(resposta.Headers.Contains("WWW-Authenticate"));
            }
        for (var i = 0; i < 5; i++)
        {
            using var requisicao = new HttpRequestMessage(HttpMethod.Post, ConfiguracaoDaCliRemota.Rota);
            requisicao.Headers.TryAddWithoutValidation(CabecalhoDeOrigem, origem);
            var resposta = await cliente.SendAsync(requisicao);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, resposta.StatusCode);
        }

        Assert.DoesNotContain(auditoria.Mensagens, m => m.Contains("recusada"));
        Assert.DoesNotContain(auditoria.Mensagens, m => m.Contains("esgotou as tentativas"));

        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, origem, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeAsync(cliente, origem, null)).StatusCode);
        var excedida = await DeAsync(cliente, origem, null);
        Assert.Equal(HttpStatusCode.TooManyRequests, excedida.StatusCode);
        Assert.InRange(excedida.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        Assert.Equal(2, auditoria.Mensagens.Count(m => m.Contains("credencial ausente recusada")));
        Assert.Empty(planos.Pedidos);
    }

    private static async Task<HttpResponseMessage> CaminhoAsync(HttpClient cliente, string caminho, string origem)
    {
        using var requisicao = new HttpRequestMessage(HttpMethod.Get, caminho);
        requisicao.Headers.TryAddWithoutValidation(CabecalhoDeOrigem, origem);
        var resposta = await cliente.SendAsync(requisicao);
        await resposta.Content.LoadIntoBufferAsync();
        return resposta;
    }
}
