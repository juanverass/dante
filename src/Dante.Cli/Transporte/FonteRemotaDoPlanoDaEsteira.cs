using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text.Json;
using Dante.Application.IntegracaoDeCodigo;

namespace Dante.Cli.Transporte;

// Modo remoto (#362, AD-87): o plano montado pelo host, pedido ao endpoint autenticado e somente leitura da WebApi
// (GET api/cli/v1/esteira/plano). Só transporta: nenhuma regra da Application é refeita aqui.
// * Credencial: o token do cofre escolhido (ConfiguracaoDoModoRemoto), lido a cada consulta e enviado só no cabeçalho
//   Authorization. Sem credencial, nenhuma requisição sai; nunca há requisição anônima nem outra origem.
// * Canal: https (ou http em loopback, conferido na configuração); certificado validado pelo sistema, sem opção de
//   ignorá-lo; redirecionamento não é seguido (o token não vai a outro destino).
// * Resposta: só 200 com application/json de até 1 MiB, lida estritamente no contrato v1, com o mesmo pedido que foi
//   enviado e cada texto sanitizado de novo. Status e falhas viram FalhaDoModoRemoto, sem corpo, URL ou exceção.
public sealed class FonteRemotaDoPlanoDaEsteira(Uri endereco, ICofreDaCredencialRemota cofre,
    HttpMessageHandler? transporte = null, TimeSpan? limiteDeTempo = null) : IFonteDoPlanoDaEsteira
{
    public const string Rota = "api/cli/v1/esteira/plano";
    public const int LimiteDaResposta = 1024 * 1024;
    public static readonly TimeSpan TempoPadrao = TimeSpan.FromMinutes(2);

    public static FonteRemotaDoPlanoDaEsteira DoAmbiente(Func<string, string?> ambiente) =>
        new(ConfiguracaoDoModoRemoto.LerEndereco(ambiente(ConfiguracaoDoModoRemoto.VariavelDaUrl)),
            ConfiguracaoDoModoRemoto.Cofre(ambiente));

    public async Task<PlanoDaEsteiraJson.PlanoJson> PlanejarAsync(PedidoDoPlanoDaEsteiraDto pedido,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pedido);
        var token = cofre.Ler() ?? throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CredencialAusente, cofre.Descricao);
        if (!CredencialRemota.Valida(token))
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.CredencialMalformada, cofre.Descricao);

        using var cliente = new HttpClient(transporte ?? new SocketsHttpHandler { AllowAutoRedirect = false },
            disposeHandler: transporte is null) { Timeout = Timeout.InfiniteTimeSpan };
        using var limite = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limite.CancelAfter(limiteDeTempo ?? TempoPadrao);
        using var requisicao = new HttpRequestMessage(HttpMethod.Get, Endereco(pedido));
        requisicao.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        requisicao.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        requisicao.Headers.UserAgent.Add(new ProductInfoHeaderValue("dante-cli", AplicacaoDaCli.Versao()));

        byte[] corpo;
        try
        {
            using var resposta = await cliente.SendAsync(requisicao, HttpCompletionOption.ResponseHeadersRead, limite.Token);
            Conferir(resposta);
            corpo = await LerAsync(resposta.Content, limite.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException erro)
        {
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.TempoEsgotado, causa: erro);
        }
        catch (HttpRequestException erro) when (erro.InnerException is AuthenticationException)
        {
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.Tls, causa: erro);
        }
        catch (HttpRequestException erro)
        {
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.Rede, causa: erro);
        }
        catch (IOException erro)
        {
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.Rede, causa: erro);
        }

        PlanoDaEsteiraJson.PlanoJson plano;
        try
        {
            plano = PlanoDaEsteiraJson.Desserializar(corpo);
        }
        catch (Exception erro) when (erro is JsonException or NotSupportedException or ArgumentException)
        {
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.RespostaInvalida, causa: erro);
        }
        // O host responde sobre o pedido que recebeu; um plano de outro pedido não é mostrado como se fosse este.
        if (plano.Pedido != new PlanoDaEsteiraJson.PedidoJson(pedido.Alias, pedido.Grupo, pedido.Numero, pedido.ShaBaseEsperado))
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.RespostaInvalida);
        return plano;
    }

    private Uri Endereco(PedidoDoPlanoDaEsteiraDto pedido)
    {
        var parametros = new List<string> { "repo=" + Uri.EscapeDataString(pedido.Alias) };
        if (pedido.Grupo is { } grupo) parametros.Add("grupo=" + Uri.EscapeDataString(grupo));
        if (pedido.Numero is { } numero) parametros.Add("issue=" + numero.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (pedido.ShaBaseEsperado is { } sha) parametros.Add("sha=" + Uri.EscapeDataString(sha));
        return new Uri(endereco, Rota + "?" + string.Join('&', parametros));
    }

    private static void Conferir(HttpResponseMessage resposta)
    {
        var falha = resposta.StatusCode switch
        {
            HttpStatusCode.OK => (FalhaDoModoRemoto?)null,
            HttpStatusCode.Unauthorized => FalhaDoModoRemoto.NaoAutenticado,
            HttpStatusCode.Forbidden => FalhaDoModoRemoto.AcessoNegado,
            HttpStatusCode.NotFound => FalhaDoModoRemoto.EndpointIndisponivel,
            HttpStatusCode.TooManyRequests => FalhaDoModoRemoto.LimiteDeTaxa,
            HttpStatusCode.BadRequest => FalhaDoModoRemoto.PedidoRecusado,
            >= HttpStatusCode.InternalServerError => FalhaDoModoRemoto.FalhaNoHost,
            _ => FalhaDoModoRemoto.RespostaInvalida
        };
        if (falha is { } recusa) throw new FalhaDoModoRemotoException(recusa);
        if (resposta.Content.Headers.ContentType?.MediaType != "application/json" ||
            resposta.Content.Headers.ContentLength > LimiteDaResposta)
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.RespostaInvalida);
    }

    private static async Task<byte[]> LerAsync(HttpContent conteudo, CancellationToken cancellationToken)
    {
        await using var fluxo = await conteudo.ReadAsStreamAsync(cancellationToken);
        using var memoria = new MemoryStream();
        var buffer = new byte[81920];
        int lidos;
        while ((lidos = await fluxo.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (memoria.Length + lidos > LimiteDaResposta)
                throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.RespostaInvalida);
            memoria.Write(buffer, 0, lidos);
        }
        return memoria.ToArray();
    }
}
