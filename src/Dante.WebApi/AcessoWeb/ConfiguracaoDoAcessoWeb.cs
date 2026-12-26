using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Dante.Infrastructure.AcessoWeb;
using Dante.WebApi.CliRemota;
using Dante.WebApi.ConsultasWeb;
using Dante.WebApi.EventosWeb;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dante.WebApi.AcessoWeb;

// Autenticação do dono para a interface web (#405, AD-136). Desligada por padrão: sem AcessoWeb:Habilitado=true, nem os
// endpoints nem o antiforgery existem. Endpoints, todos sob /api/web/v1:
//   GET    antiforgery      token da proteção contra requisição forjada (cabeçalho X-CSRF-TOKEN nas alterações)
//   POST   sessao           {"codigo":"XXXX-XXXX"} troca o código de uso único (gerado no host por "dante web codigo
//                            gerar") por uma sessão em cookie e devolve um token antiforgery da sessão
//   GET    sessao           a sessão atual
//   DELETE sessao           sai (revoga a sessão atual)
//   GET    sessoes          as sessões ativas
//   DELETE sessoes/{id}     revoga uma sessão
//   GET    eventos          eventos em tempo real do dono em text/event-stream, com retomada por Last-Event-ID (#418,
//                            AD-138; TransmissaoDeEventosWeb)
//   GET    projetos, equipes, agentes, demandas, execucoes (cada um também por chave) e aprovacoes: consultas do dono, sem
//                            texto livre do ledger e paginadas por cursor (#515, AD-137; ConsultasDaWeb)
// Ordem de cada requisição a esses endpoints, num ramo próprio escolhido pelo endpoint que o roteamento selecionou:
// 1. limite por origem antes de autenticar (o LimiteDeTentativasDaCliRemota da AD-88, numa instância própria): esgotado,
//    429 sem ler cookie, corpo, arquivo nem log por tentativa. Só uma sessão ou um código aceito devolve a tentativa;
// 2. HTTPS ou loopback (proxy TLS local); o resto, 403. X-Forwarded-* não é considerado. Loopback sem TLS é tratado como
//    HTTPS dentro do ramo, para que os cookies sigam Secure;
// 3. sessão só pelo cookie __Host-dante-sessao (Secure, HttpOnly, SameSite=Strict, Path=/). Não há esquema de
//    autenticação registrado: o Authorization da CLI remota não é lido aqui, e o cookie não é lido pela CLI remota, então
//    nenhuma credencial vale no lugar da outra. A sessão é só identificada aqui, sem renovar. Sem sessão num endpoint
//    que a exige, 401;
// 4. toda alteração (método diferente de GET/HEAD) passa pelo IAntiforgery do ASP.NET Core, ligado à sessão; sem token
//    válido, 403, antes do endpoint, e a sessão não é renovada;
// 5. só então a sessão é renovada (se for o caso) e o endpoint roda.
// Erros em ProblemDetails sem detalhe (TratamentoDeErros); respostas no-store; estado indisponível em qualquer etapa
// (inclusive no endpoint), 503 sem alternativa.
public static class ConfiguracaoDoAcessoWeb
{
    public const string Prefixo = "/api/web/v1";
    public const string Esquema = "AcessoWeb";
    public const string CookieDaSessao = "__Host-dante-sessao";
    public const string CookieDoAntiforgery = "__Host-dante-csrf";
    public const string CabecalhoDoAntiforgery = "X-CSRF-TOKEN";
    public const string ChaveDoLimite = "AcessoWeb";
    public const string CategoriaDeAuditoria = "Dante.WebApi.AcessoWeb";
    private const int TamanhoMaximoDoPedido = 1024;

    public static IServiceCollection AddAcessoWeb(this IServiceCollection services, IConfiguration configuracao)
    {
        if (!ParametrosDoAcessoWeb.Habilitado(configuracao)) return services;

        // Configuração inválida impede a partida (a mensagem cita só a chave).
        var parametros = ParametrosDoAcessoWeb.DaConfiguracao(configuracao);
        services.AddSingleton(parametros);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(provedor => new CofreDoAcessoWeb(parametros, provedor.GetRequiredService<TimeProvider>()));
        services.TryAddKeyedSingleton(ChaveDoLimite,
            (provedor, _) => new LimiteDeTentativasDaCliRemota(provedor.GetRequiredService<TimeProvider>()));
        services.AddAntiforgery(opcoes =>
        {
            opcoes.HeaderName = CabecalhoDoAntiforgery;
            opcoes.FormFieldName = "__dante_csrf";
            opcoes.Cookie.Name = CookieDoAntiforgery;
            opcoes.Cookie.Path = "/";
            opcoes.Cookie.HttpOnly = true;
            opcoes.Cookie.SameSite = SameSiteMode.Strict;
            opcoes.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });
        // Eventos em tempo real (#418, AD-138): o dono da web vem do vínculo do host; vínculo inválido ou mais de uma
        // identidade web também impedem a partida. O leitor do banco só roda enquanto houver conexão.
        services.AddSingleton(DonoDaWeb.DaConfiguracao(configuracao));
        services.TryAddSingleton(new OpcoesDosEventosWeb());
        services.AddSingleton<DistribuidorDeEventosWeb>();
        services.AddSingleton<AcessoWebComposto>();
        return services;
    }

    // Decide pelo que foi composto, não por uma nova leitura da configuração.
    public static WebApplication UsarAcessoWeb(this WebApplication app)
    {
        if (app.Services.GetService<AcessoWebComposto>() is null) return app;

        app.UseWhen(NoEscopo, ramo => ramo.Use(ConferirAsync));
        var grupo = app.MapGroup(Prefixo);
        grupo.MapGet("/antiforgery", Antiforgery).WithMetadata(EndpointDoAcessoWeb.Publico)
            .WithName("AntiforgeryDoAcessoWeb").WithSummary("Token contra requisição forjada da interface web.");
        grupo.MapPost("/sessao", EntrarAsync).WithMetadata(EndpointDoAcessoWeb.Publico)
            .WithName("EntradaDoDono").WithSummary("Troca o código de uso único por uma sessão em cookie.");
        grupo.MapGet("/sessao", SessaoAtual).WithMetadata(EndpointDoAcessoWeb.ComSessao)
            .WithName("SessaoAtualDoDono").WithSummary("Sessão atual do dono.");
        grupo.MapDelete("/sessao", Sair).WithMetadata(EndpointDoAcessoWeb.ComSessao)
            .WithName("SaidaDoDono").WithSummary("Revoga a sessão atual.");
        grupo.MapGet("/sessoes", Sessoes).WithMetadata(EndpointDoAcessoWeb.ComSessao)
            .WithName("SessoesDoDono").WithSummary("Sessões ativas do dono.");
        grupo.MapDelete("/sessoes/{id}", Revogar).WithMetadata(EndpointDoAcessoWeb.ComSessao)
            .WithName("RevogacaoDeSessao").WithSummary("Revoga uma sessão do dono.");
        grupo.MapGet(TransmissaoDeEventosWeb.Caminho, Eventos).WithMetadata(EndpointDoAcessoWeb.ComSessao)
            .WithName("EventosDoDono").WithSummary("Eventos em tempo real do dono (SSE), com retomada por Last-Event-ID.");
        ConsultasDaWeb.Mapear(grupo, EndpointDoAcessoWeb.ComSessao);
        return app;
    }

    private static async Task ConferirAsync(HttpContext contexto, RequestDelegate proximo)
    {
        var endpoint = contexto.GetEndpoint()!.Metadata.GetMetadata<EndpointDoAcessoWeb>()!;
        var auditoria = Auditoria(contexto);

        // 1. Limite antes de qualquer outra conferência: o que passar daqui conta contra a origem até autenticar.
        var limite = contexto.RequestServices.GetRequiredKeyedService<LimiteDeTentativasDaCliRemota>(ChaveDoLimite);
        var parametros = contexto.RequestServices.GetRequiredService<ParametrosDoAcessoWeb>();
        var origem = LimiteDeTentativasDaCliRemota.Particao(contexto.Connection.RemoteIpAddress);
        var reserva = limite.Reservar(origem, parametros.TentativasNaoAutenticadasPorMinuto);
        if (!reserva.Concedida)
        {
            if (reserva.Avisar)
                auditoria.LogWarning(
                    "Acesso web: origem {Origem} esgotou as tentativas sem autenticação da janela; 429 até o fim dela.", origem);
            contexto.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            contexto.Response.Headers.RetryAfter =
                Math.Max(1, (int)Math.Ceiling(reserva.TentarDepoisDe.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return;
        }
        contexto.Items[ChaveDaReserva] = new ReservaDaOrigem(origem, reserva);
        contexto.Response.Headers.CacheControl = "no-store";

        // 2. Transporte. Em loopback sem TLS (o proxy TLS local, ou o navegador no próprio host), a requisição é tratada
        //    como HTTPS só dentro deste ramo: os cookies continuam Secure (o IAntiforgery com SecurePolicy.Always exige
        //    Request.IsHttps), e o navegador aceita cookie Secure de localhost.
        if (!contexto.Request.IsHttps)
        {
            if (!Loopback(contexto.Connection.RemoteIpAddress))
            {
                auditoria.LogWarning("Acesso web: requisição sem TLS fora de loopback recusada (origem {Origem}).", origem);
                await Results.Problem(statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(contexto);
                return;
            }
            contexto.Request.Scheme = Uri.UriSchemeHttps;
        }

        // 3 a 5. Estado indisponível em qualquer ponto (identificação, renovação ou o próprio endpoint): 503, sem
        //         alternativa.
        try
        {
            await ConferirSessaoAsync(contexto, endpoint, auditoria, origem, proximo);
        }
        catch (AcessoWebIndisponivelException erro) when (!contexto.Response.HasStarted)
        {
            auditoria.LogError("Acesso web: estado indisponível ({Motivo}); requisição recusada.", erro.Message);
            contexto.Response.Clear();
            contexto.Response.Headers.CacheControl = "no-store";
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(contexto);
        }
    }

    private static async Task ConferirSessaoAsync(HttpContext contexto, EndpointDoAcessoWeb endpoint, ILogger auditoria,
        string origem, RequestDelegate proximo)
    {
        var cofre = contexto.RequestServices.GetRequiredService<CofreDoAcessoWeb>();

        // 3. Sessão, só pelo cookie, identificada sem renovar.
        SessaoDoDono? sessao = null;
        if (contexto.Request.Cookies.TryGetValue(CookieDaSessao, out var token))
        {
            sessao = cofre.Identificar(token);
            if (sessao is null) auditoria.LogWarning("Acesso web: sessão recusada (origem {Origem}).", origem);
            else Autenticado(contexto, sessao);
        }
        if (endpoint.ExigeSessao && sessao is null)
        {
            await Results.Problem(statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(contexto);
            return;
        }

        // 4. Proteção contra requisição forjada em toda alteração.
        if (!HttpMethods.IsGet(contexto.Request.Method) && !HttpMethods.IsHead(contexto.Request.Method))
        {
            var antiforgery = contexto.RequestServices.GetRequiredService<IAntiforgery>();
            if (!await antiforgery.IsRequestValidAsync(contexto))
            {
                auditoria.LogWarning("Acesso web: alteração sem proteção contra requisição forjada recusada (origem {Origem}).",
                    origem);
                await Results.Problem(statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(contexto);
                return;
            }
        }

        // 5. Só a requisição aceita renova a sessão. Revogada ou expirada desde a identificação, 401.
        if (sessao is not null && cofre.Renovar(sessao.Id) is null)
        {
            auditoria.LogWarning("Acesso web: sessão revogada durante a requisição (origem {Origem}).", origem);
            if (endpoint.ExigeSessao)
            {
                await Results.Problem(statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(contexto);
                return;
            }
        }
        await proximo(contexto);
    }

    private static Task Eventos(HttpContext contexto, DistribuidorDeEventosWeb distribuidor, CofreDoAcessoWeb cofre,
        OpcoesDosEventosWeb opcoes, IHostApplicationLifetime ciclo) =>
        TransmissaoDeEventosWeb.TransmitirAsync(contexto, SessaoDe(contexto.User)!, distribuidor, cofre, opcoes,
            Auditoria(contexto), ciclo.ApplicationStopping);

    private static IResult Antiforgery(HttpContext contexto, IAntiforgery antiforgery) =>
        Results.Json(new TokenAntiforgeryDto(antiforgery.GetAndStoreTokens(contexto).RequestToken!));

    private static async Task<IResult> EntrarAsync(HttpContext contexto, CofreDoAcessoWeb cofre, IAntiforgery antiforgery,
        CancellationToken cancellationToken)
    {
        var codigo = await LerCodigoAsync(contexto.Request, cancellationToken);
        if (codigo is null) return Results.Problem(statusCode: StatusCodes.Status400BadRequest);
        var origem = AutenticacaoDaCliRemota.Origem(contexto.Connection.RemoteIpAddress);
        var auditoria = Auditoria(contexto);

        // Usado, vencido, esgotado, inexistente ou errado: a mesma resposta, e a auditoria também não distingue.
        var emitida = cofre.Trocar(codigo);
        if (emitida is null)
        {
            auditoria.LogWarning("Acesso web: código de entrada recusado (origem {Origem}).", origem);
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized);
        }

        foreach (var antiga in emitida.Descartadas)
            auditoria.LogWarning("Acesso web: sessão {Sessao} revogada por passar de {Limite} sessões ativas.", antiga,
                ParametrosDoAcessoWeb.SessoesAtivas);
        auditoria.LogInformation("Acesso web: sessão {Sessao} criada (origem {Origem}).", emitida.Sessao.Id, origem);
        contexto.Response.Cookies.Append(CookieDaSessao, emitida.Token, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true,
            Expires = emitida.Sessao.Limite
        });
        Autenticado(contexto, emitida.Sessao);
        // O token antiforgery anônimo não vale para a sessão: o novo já vai ligado a ela.
        var tokens = antiforgery.GetAndStoreTokens(contexto);
        return Results.Json(new EntradaDto(Dto(emitida.Sessao, emitida.Sessao.Id), tokens.RequestToken!));
    }

    private static IResult SessaoAtual(HttpContext contexto, CofreDoAcessoWeb cofre)
    {
        var atual = SessaoDe(contexto.User)!;
        var sessao = cofre.Listar().FirstOrDefault(s => s.Id == atual);
        return sessao is null ? Results.Problem(statusCode: StatusCodes.Status401Unauthorized) : Results.Json(Dto(sessao, atual));
    }

    private static IResult Sair(HttpContext contexto, CofreDoAcessoWeb cofre)
    {
        var atual = SessaoDe(contexto.User)!;
        cofre.Revogar(atual);
        Auditoria(contexto).LogInformation("Acesso web: sessão {Sessao} encerrada pelo dono.", atual);
        contexto.Response.Cookies.Delete(CookieDaSessao, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/"
        });
        return Results.NoContent();
    }

    private static IResult Sessoes(HttpContext contexto, CofreDoAcessoWeb cofre)
    {
        var atual = SessaoDe(contexto.User);
        return Results.Json(cofre.Listar().Select(s => Dto(s, atual)).ToList());
    }

    private static IResult Revogar(string id, HttpContext contexto, CofreDoAcessoWeb cofre)
    {
        if (!cofre.Revogar(id)) return Results.Problem(statusCode: StatusCodes.Status404NotFound);
        Auditoria(contexto).LogInformation("Acesso web: sessão {Sessao} revogada pelo dono.", id);
        return Results.NoContent();
    }

    // Só {"codigo": "<texto>"}, até 1 KiB, em application/json. Qualquer outra forma é 400 (e a tentativa continua contada).
    private static async Task<string?> LerCodigoAsync(HttpRequest requisicao, CancellationToken cancellationToken)
    {
        if (!requisicao.HasJsonContentType() || requisicao.ContentLength is null or > TamanhoMaximoDoPedido) return null;
        var buffer = new byte[TamanhoMaximoDoPedido];
        var lidos = 0;
        int lido;
        while (lidos < buffer.Length &&
               (lido = await requisicao.Body.ReadAsync(buffer.AsMemory(lidos), cancellationToken)) > 0)
            lidos += lido;
        try
        {
            using var documento = JsonDocument.Parse(buffer.AsMemory(0, lidos));
            if (documento.RootElement.ValueKind != JsonValueKind.Object) return null;
            string? codigo = null;
            foreach (var propriedade in documento.RootElement.EnumerateObject())
            {
                if (propriedade.Name != "codigo" || codigo is not null ||
                    propriedade.Value.ValueKind != JsonValueKind.String)
                    return null;
                codigo = propriedade.Value.GetString();
            }
            return codigo;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Autenticou (sessão ou código): a tentativa reservada não conta contra a origem.
    private static void Autenticado(HttpContext contexto, SessaoDoDono sessao)
    {
        contexto.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, sessao.Id), new Claim(ClaimTypes.Name, "dono")], Esquema));
        if (contexto.Items.Remove(ChaveDaReserva, out var reservada) && reservada is ReservaDaOrigem reserva)
            contexto.RequestServices.GetRequiredKeyedService<LimiteDeTentativasDaCliRemota>(ChaveDoLimite)
                .Devolver(reserva.Origem, reserva.Reserva);
    }

    // O Id da sessão web, só se a identidade veio deste ramo (nunca de outro esquema).
    private static string? SessaoDe(ClaimsPrincipal usuario) =>
        usuario.Identities.FirstOrDefault(i => i.AuthenticationType == Esquema)?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    private static SessaoDto Dto(SessaoDoDono sessao, string? atual) =>
        new(sessao.Id, sessao.CriadaEm, sessao.RenovadaEm, sessao.ExpiraEm, sessao.Limite, sessao.Id == atual);

    internal static bool NoEscopo(HttpContext contexto) =>
        contexto.GetEndpoint()?.Metadata.GetMetadata<EndpointDoAcessoWeb>() is not null;

    private static bool Loopback(IPAddress? endereco) =>
        endereco is not null && IPAddress.IsLoopback(endereco.IsIPv4MappedToIPv6 ? endereco.MapToIPv4() : endereco);

    private static ILogger Auditoria(HttpContext contexto) =>
        contexto.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(CategoriaDeAuditoria);

    private const string ChaveDaReserva = "Dante.AcessoWeb.Reserva";

    private sealed record ReservaDaOrigem(string Origem, LimiteDeTentativasDaCliRemota.Reserva Reserva);

    private sealed class EndpointDoAcessoWeb(bool exigeSessao)
    {
        public static readonly EndpointDoAcessoWeb Publico = new(false);
        public static readonly EndpointDoAcessoWeb ComSessao = new(true);
        public bool ExigeSessao { get; } = exigeSessao;
    }

    private sealed class AcessoWebComposto;
}

public sealed record TokenAntiforgeryDto(string Token);

public sealed record SessaoDto(string Id, DateTimeOffset CriadaEm, DateTimeOffset RenovadaEm, DateTimeOffset ExpiraEm,
    DateTimeOffset Limite, bool Atual);

public sealed record EntradaDto(SessaoDto Sessao, string Antiforgery);
