using System.Globalization;
using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Dante.Application.Agentes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Infrastructure.Agentes.Sandbox;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Dante.WebApi.CliRemota;

// Endpoint remoto da CLI (#362, AD-87): GET /api/cli/v1/esteira/plano, somente leitura, sobre a mesma
// IPlanoDaEsteiraAppService.PlanejarAsync da CLI local, devolvendo o mesmo contrato dante.esteira.plano/v1.
// * Desabilitado por padrão: sem CliRemota:Habilitada=true, nem o endpoint nem o esquema de autenticação existem.
// * Limite antes de autenticar (#365, AD-88): toda requisição ao endpoint da CLI reserva uma tentativa da origem da
//   conexão (LimiteDeTentativasDaCliRemota); esgotada, 429 sem TLS, token, hash nem log por tentativa. Só autenticar
//   devolve.
// * Transporte: HTTPS, ou loopback (um proxy TLS local); o resto é recusado antes de avaliar o token. X-Forwarded-* não
//   é considerado.
// * Autenticação pelo token do cliente (AutenticacaoDaCliRemota); autorização pela permissão esteira.plano.ler e pelo
//   repositório pedido; limite de taxa por cliente autenticado; erros em ProblemDetails sem detalhe; no-store.
// * Escopo (#372): o esquema CliRemota é o único registrado, e o ASP.NET o torna padrão, então o UseAuthentication
//   global o chama em toda requisição. O limite e o handler valem só para a requisição cujo endpoint, selecionado pelo
//   roteamento (que o WebApplication põe no início do pipeline, antes do limite), é o do plano, marcado com
//   EndpointProtegido. Fora dele (/health, caminho inexistente sob /api/cli, método não mapeado) não há reserva de
//   tentativa, log nem hash: NoResult. Caixa e variações que o roteamento aceita caem no mesmo endpoint e no mesmo
//   limite; o que ele não casa nunca é servido. Um endpoint com a política da CLI sem o marcador: sem identidade, 401.
// * Gramática fechada: só repo, grupo, issue e sha, uma vez cada, nas regras do PlanoDaEsteiraJson.LerPedido.
public static class ConfiguracaoDaCliRemota
{
    public const string Rota = "/api/cli/v1/esteira/plano";
    public const string Esquema = "CliRemota";
    public const string Politica = "CliRemota.PlanoDaEsteira";
    public const string CategoriaDeAuditoria = "Dante.WebApi.CliRemota";

    private static readonly string[] Parametros = ["repo", "grupo", "issue", "sha"];

    public static bool Habilitada(IConfiguration configuracao) =>
        configuracao.GetValue<bool>($"{OpcoesDaCliRemota.Secao}:{nameof(OpcoesDaCliRemota.Habilitada)}");

    // Depois de AddInfrastructure: o confinamento de escrita do host é o mesmo que o Worker e a CLI local conferem
    // (ComposicaoDoSandboxDeSo), para que o gate (c) do plano remoto seja o do local.
    public static IServiceCollection AddCliRemota(this IServiceCollection services, IConfiguration configuracao,
        string? homeDoHost = null)
    {
        if (!Habilitada(configuracao)) return services;

        services.AddSingleton<CliRemotaComposta>();
        services.TryAddSingleton(_ => new LimiteDeTentativasDaCliRemota(TimeProvider.System));
        services.AddOptions<OpcoesDaCliRemota>().Bind(configuracao.GetSection(OpcoesDaCliRemota.Secao)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<OpcoesDaCliRemota>, ConferenciaDaCliRemota>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, AutenticacaoDaCliRemota>(Esquema, null);
        services.AddAuthorization(opcoes => opcoes.AddPolicy(Politica, politica => politica
            .AddAuthenticationSchemes(Esquema)
            .RequireAuthenticatedUser()
            .RequireClaim(AutenticacaoDaCliRemota.ClaimDePermissao, ConferenciaDaCliRemota.PermissaoDoPlano)));
        services.AddRateLimiter(opcoes =>
        {
            opcoes.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            opcoes.AddPolicy(Politica, contexto => RateLimitPartition.GetFixedWindowLimiter(
                contexto.User.Identity?.Name ?? "", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = contexto.RequestServices.GetRequiredService<IOptionsMonitor<OpcoesDaCliRemota>>()
                        .CurrentValue.LimitePorMinuto,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                }));
        });

        var sandbox = ComposicaoDoSandboxDeSo.DaConfiguracao(configuracao,
            homeDoHost ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (sandbox is not null)
            services.Replace(ServiceDescriptor.Singleton(new ConfinamentoDeEscrita(sandbox.EscritaAutorizada)));
        return services;
    }

    // Decide pelo que foi composto, não por uma nova leitura da configuração: habilitada é decidido uma vez só.
    public static WebApplication UsarCliRemota(this WebApplication app)
    {
        if (app.Services.GetService<CliRemotaComposta>() is null) return app;

        app.UseWhen(NoEscopo, ramo => ramo.Use(
            async (contexto, proximo) =>
            {
                // Antes de qualquer outra conferência: o que passar daqui conta contra a origem até autenticar.
                var limite = contexto.RequestServices.GetRequiredService<LimiteDeTentativasDaCliRemota>();
                var origem = LimiteDeTentativasDaCliRemota.Particao(contexto.Connection.RemoteIpAddress);
                var reserva = limite.Reservar(origem, TentativasPermitidas(contexto));
                if (!reserva.Concedida)
                {
                    if (reserva.Avisar)
                        Auditoria(contexto).LogWarning(
                            "CLI remota: origem {Origem} esgotou as tentativas sem autenticação da janela; 429 até o fim dela.",
                            origem);
                    contexto.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    contexto.Response.Headers.RetryAfter =
                        Math.Max(1, (int)Math.Ceiling(reserva.TentarDepoisDe.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                    return;
                }
                contexto.Items[ChaveDaReserva] = new ReservaDaOrigem(origem, reserva);

                if (contexto.Request.IsHttps || Loopback(contexto.Connection.RemoteIpAddress))
                {
                    await proximo(contexto);
                    return;
                }
                Auditoria(contexto).LogWarning("CLI remota: requisição sem TLS fora de loopback recusada (origem {Origem}).",
                    AutenticacaoDaCliRemota.Origem(contexto.Connection.RemoteIpAddress));
                contexto.Response.StatusCode = StatusCodes.Status403Forbidden;
            }));
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapGet(Rota, PlanoAsync).WithMetadata(EndpointProtegido.Instancia).RequireAuthorization(Politica)
            .RequireRateLimiting(Politica)
            .WithName("PlanoDaEsteiraRemoto").WithSummary("Plano Sombra da esteira para a CLI remota (somente leitura).");
        return app;
    }

    private static async Task<IResult> PlanoAsync(HttpContext contexto, IPlanoDaEsteiraAppService planos,
        CancellationToken cancellationToken)
    {
        var consulta = contexto.Request.Query;
        if (consulta.Keys.Any(chave => !Parametros.Contains(chave, StringComparer.Ordinal)) ||
            consulta.Any(parametro => parametro.Value.Count != 1))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest);
        var pedido = PlanoDaEsteiraJson.LerPedido(Um("repo"), Um("grupo"), Um("issue"), Um("sha"));
        if (pedido is null) return Results.Problem(statusCode: StatusCodes.Status400BadRequest);

        var cliente = contexto.User.Identity?.Name ?? "-";
        if (!contexto.User.HasClaim(AutenticacaoDaCliRemota.ClaimDeRepositorio, pedido.Alias))
        {
            Auditoria(contexto).LogWarning("CLI remota: cliente {Cliente} sem permissão para {Repositorio}.", cliente,
                pedido.Alias);
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden);
        }

        var plano = await planos.PlanejarAsync(pedido, cancellationToken);
        Auditoria(contexto).LogInformation(
            "CLI remota: plano servido ao cliente {Cliente} ({Repositorio}, Issue {Issue}, situação {Situacao}, hash {Hash}).",
            cliente, pedido.Alias, pedido.Numero?.ToString() ?? "próxima", plano.Situacao, plano.HashDaIdentidade);
        contexto.Response.Headers.CacheControl = "no-store";
        return Results.Text(PlanoDaEsteiraJson.Serializar(plano), "application/json", Encoding.UTF8);

        string? Um(string nome) => consulta.TryGetValue(nome, out var valor) ? valor[0] : null;
    }

    // Lido a cada requisição, como os clientes; configuração inválida depois de recarregada aperta para uma tentativa
    // (a autenticação também a recusa).
    private static int TentativasPermitidas(HttpContext contexto)
    {
        try
        {
            return contexto.RequestServices.GetRequiredService<IOptionsMonitor<OpcoesDaCliRemota>>().CurrentValue
                .TentativasNaoAutenticadasPorMinuto;
        }
        catch (OptionsValidationException)
        {
            return 1;
        }
    }

    // O endpoint selecionado pelo roteamento é o protegido da CLI; sem endpoint (404) ou outro qualquer, fora do escopo.
    internal static bool NoEscopo(HttpContext contexto) =>
        contexto.GetEndpoint()?.Metadata.GetMetadata<EndpointProtegido>() is not null;

    private sealed class EndpointProtegido
    {
        public static readonly EndpointProtegido Instancia = new();
    }

    internal const string ChaveDaReserva = "Dante.CliRemota.Reserva";

    internal sealed record ReservaDaOrigem(string Origem, LimiteDeTentativasDaCliRemota.Reserva Reserva);

    private static bool Loopback(IPAddress? endereco) =>
        endereco is not null && IPAddress.IsLoopback(endereco.IsIPv4MappedToIPv6 ? endereco.MapToIPv4() : endereco);

    private sealed class CliRemotaComposta;

    private static ILogger Auditoria(HttpContext contexto) =>
        contexto.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(CategoriaDeAuditoria);
}
