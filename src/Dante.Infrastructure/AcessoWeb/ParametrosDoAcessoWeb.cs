using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Dante.Infrastructure.AcessoWeb;

// Recusa da seção AcessoWeb (#405, AD-136): a mensagem cita só a chave, nunca o valor.
public sealed class AcessoWebInvalidoException(string mensagem) : Exception(mensagem);

// Seção AcessoWeb (#405, AD-136), lida igual pela WebApi e pela CLI local do host. Desligada por padrão: sem
// Habilitado=true, nada é composto nem lido. Exemplo por variável de ambiente:
//   AcessoWeb__Habilitado=true
//   AcessoWeb__Diretorio=/var/lib/dante/acesso-web        (absoluto; 700, só do usuário do serviço)
//   AcessoWeb__ValidadeDoCodigoEmMinutos=5                (opcional, 1 a 15)
//   AcessoWeb__TentativasPorCodigo=5                      (opcional, 1 a 10)
//   AcessoWeb__InatividadeDaSessaoEmMinutos=720           (opcional, 5 a 10080)
//   AcessoWeb__DuracaoMaximaDaSessaoEmHoras=168           (opcional, 1 a 720)
//   AcessoWeb__TentativasNaoAutenticadasPorMinuto=10      (opcional, 1 a 600; limite por origem da AD-88)
public sealed record ParametrosDoAcessoWeb(
    string Diretorio,
    TimeSpan ValidadeDoCodigo,
    int TentativasPorCodigo,
    TimeSpan InatividadeDaSessao,
    TimeSpan DuracaoMaximaDaSessao,
    int TentativasNaoAutenticadasPorMinuto)
{
    public const string Secao = "AcessoWeb";

    // Sessões ativas ao mesmo tempo. A mais antiga é revogada (com auditoria) quando uma nova passa do limite.
    public const int SessoesAtivas = 10;

    public static bool Habilitado(IConfiguration configuracao) =>
        bool.TryParse(configuracao[$"{Secao}:Habilitado"], out var habilitado) && habilitado;

    public static ParametrosDoAcessoWeb DaConfiguracao(IConfiguration configuracao)
    {
        ArgumentNullException.ThrowIfNull(configuracao);
        var secao = configuracao.GetSection(Secao);
        var diretorio = secao["Diretorio"];
        if (string.IsNullOrWhiteSpace(diretorio) || !Path.IsPathFullyQualified(diretorio))
            throw new AcessoWebInvalidoException($"{Secao}:Diretorio deve ser um caminho absoluto.");

        var validade = Inteiro(secao, "ValidadeDoCodigoEmMinutos", 5, 1, 15);
        var tentativas = Inteiro(secao, "TentativasPorCodigo", 5, 1, 10);
        var inatividade = Inteiro(secao, "InatividadeDaSessaoEmMinutos", 720, 5, 10080);
        var maxima = Inteiro(secao, "DuracaoMaximaDaSessaoEmHoras", 168, 1, 720);
        var porOrigem = Inteiro(secao, "TentativasNaoAutenticadasPorMinuto", 10, 1, 600);
        if (TimeSpan.FromMinutes(inatividade) > TimeSpan.FromHours(maxima))
            throw new AcessoWebInvalidoException(
                $"{Secao}:InatividadeDaSessaoEmMinutos não pode passar de {Secao}:DuracaoMaximaDaSessaoEmHoras.");
        return new ParametrosDoAcessoWeb(Path.GetFullPath(diretorio), TimeSpan.FromMinutes(validade), tentativas,
            TimeSpan.FromMinutes(inatividade), TimeSpan.FromHours(maxima), porOrigem);
    }

    private static int Inteiro(IConfigurationSection secao, string chave, int padrao, int minimo, int maximo)
    {
        var valor = secao[chave];
        if (valor is null) return padrao;
        if (!int.TryParse(valor, NumberStyles.None, CultureInfo.InvariantCulture, out var lido) || lido < minimo ||
            lido > maximo)
            throw new AcessoWebInvalidoException($"{Secao}:{chave} deve estar entre {minimo} e {maximo}.");
        return lido;
    }
}
