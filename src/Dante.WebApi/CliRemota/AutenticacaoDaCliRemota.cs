using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Dante.WebApi.CliRemota;

// Autenticação do cliente remoto da CLI (#362, AD-87): "Authorization: Bearer dcli_…", comparado pelo SHA-256 com os
// hashes declarados em CliRemota:Clientes, em tempo constante e percorrendo todos os clientes. A configuração é relida
// a cada requisição, então um cliente revogado (ou removido) deixa de autenticar sem estado em memória. Nenhuma outra
// forma de credencial é aceita e não existe identidade anônima. A auditoria registra o motivo da recusa e a origem,
// nunca o token nem o hash. Toda recusa já foi contada contra a origem antes de chegar aqui (#365, AD-88); só o sucesso
// devolve a tentativa, então o custo de hash e de log de credenciais inválidas é limitado por origem.
internal sealed class AutenticacaoDaCliRemota(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, IOptionsMonitor<OpcoesDaCliRemota> configuracao)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string ClaimDePermissao = "dante:permissao";
    public const string ClaimDeRepositorio = "dante:repositorio";

    private static readonly Regex Token = new("^dcli_[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private ILogger Auditoria => Context.RequestServices.GetRequiredService<ILoggerFactory>()
        .CreateLogger(ConfiguracaoDaCliRemota.CategoriaDeAuditoria);

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Fora do endpoint protegido da CLI não há credencial a conferir (#372): sem identidade, sem log e sem hash.
        if (!ConfiguracaoDaCliRemota.NoEscopo(Context)) return Task.FromResult(AuthenticateResult.NoResult());
        var cabecalhos = Request.Headers.Authorization;
        if (cabecalhos.Count == 0) return Task.FromResult(Recusar("ausente", AuthenticateResult.NoResult()));
        var valor = cabecalhos.Count == 1 ? cabecalhos[0] : null;
        if (valor is null || !valor.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !Token.IsMatch(valor["Bearer ".Length..]))
            return Task.FromResult(Recusar("malformada"));

        OpcoesDaCliRemota opcoes;
        try
        {
            opcoes = configuracao.CurrentValue;
        }
        catch (OptionsValidationException)
        {
            Auditoria.LogError("CLI remota: configuração CliRemota inválida depois de recarregada; requisição recusada.");
            return Task.FromResult(AuthenticateResult.Fail("Configuração inválida."));
        }

        var apresentado = SHA256.HashData(Encoding.UTF8.GetBytes(valor["Bearer ".Length..]));
        (string Id, ClienteDaCliRemota Cliente)? encontrado = null;
        foreach (var (id, cliente) in opcoes.Clientes)
        {
            var declarado = Convert.FromHexString(cliente.HashDoToken!["sha256:".Length..]);
            if (CryptographicOperations.FixedTimeEquals(apresentado, declarado)) encontrado = (id, cliente);
        }
        if (encontrado is not { } achado) return Task.FromResult(Recusar("desconhecida"));
        if (achado.Cliente.Revogado) return Task.FromResult(Recusar("revogada", cliente: achado.Id));

        var claims = new List<Claim> { new(ClaimTypes.Name, achado.Id) };
        claims.AddRange(achado.Cliente.Permissoes.Select(p => new Claim(ClaimDePermissao, p)));
        claims.AddRange(achado.Cliente.Repositorios.Select(r => new Claim(ClaimDeRepositorio, r.ToLowerInvariant())));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        // Autenticou: a tentativa reservada antes do TLS (#365) não conta contra a origem.
        if (Context.Items.Remove(ConfiguracaoDaCliRemota.ChaveDaReserva, out var reservada) &&
            reservada is ConfiguracaoDaCliRemota.ReservaDaOrigem reserva)
            Context.RequestServices.GetRequiredService<LimiteDeTentativasDaCliRemota>().Devolver(reserva.Origem, reserva.Reserva);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }

    private AuthenticateResult Recusar(string motivo, AuthenticateResult? resultado = null, string? cliente = null)
    {
        Auditoria.LogWarning("CLI remota: credencial {Motivo} recusada (cliente {Cliente}, origem {Origem}).", motivo,
            cliente ?? "-", Origem(Context.Connection.RemoteIpAddress));
        return resultado ?? AuthenticateResult.Fail("Credencial recusada.");
    }

    internal static string Origem(IPAddress? endereco) => endereco?.ToString() ?? "-";
}
