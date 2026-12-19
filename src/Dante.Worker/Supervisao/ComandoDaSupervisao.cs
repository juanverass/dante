using System.Globalization;
using Dante.Application.Execucoes;
using Dante.Application.Supervisao;

namespace Dante.Worker.Supervisao;

// AD-104: leitura roda em paralelo (com limite); alteração roda uma por vez, na ordem de chegada.
internal enum TipoDeComandoDaSupervisao
{
    Leitura,
    Alteracao
}

// O que um comando recebe: o nome usado, só os argumentos depois dele e o escopo de DI do pedido.
internal sealed record ChamadaDaSupervisao(
    string Nome,
    string[] Argumentos,
    uint Uid,
    ProprietarioDaExecucao Dono,
    IServiceProvider Servicos);

// Aridade é o número de argumentos depois do nome, entre o mínimo e o máximo.
internal sealed record ComandoDaSupervisao(
    string Nome,
    TipoDeComandoDaSupervisao Tipo,
    int MinimoDeArgumentos,
    int MaximoDeArgumentos,
    Func<ChamadaDaSupervisao, CancellationToken, Task<RespostaDaSupervisao>> Executar)
{
    internal static ComandoDaSupervisao Leitura(string nome, int aridade,
        Func<ChamadaDaSupervisao, CancellationToken, Task<RespostaDaSupervisao>> executar) =>
        new(nome, TipoDeComandoDaSupervisao.Leitura, aridade, aridade, executar);

    internal static ComandoDaSupervisao Alteracao(string nome, int aridade,
        Func<ChamadaDaSupervisao, CancellationToken, Task<RespostaDaSupervisao>> executar) =>
        new(nome, TipoDeComandoDaSupervisao.Alteracao, aridade, aridade, executar);
}

// Um módulo declara os comandos da sua área. Comando novo entra no módulo, não num despacho central.
internal interface IModuloDaSupervisao
{
    IEnumerable<ComandoDaSupervisao> Comandos();
}

// Conversões e respostas comuns aos módulos; as mensagens são as do contrato atual da CLI.
internal static class ArgumentosDaSupervisao
{
    internal static string[] Lista(string texto) =>
        texto.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static string Alias(string texto) => texto.Length is >= 2 and <= 65 && texto[0] == '@' &&
        texto[1..].All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? texto.ToLowerInvariant()
        : throw new ArgumentException("Informe o repositório como @alias.");

    internal static int Numero(string texto) => int.TryParse(texto, NumberStyles.None, CultureInfo.InvariantCulture,
        out var numero) && numero > 0 ? numero : throw new ArgumentException("Número de Issue ou PR inválido.");

    internal static Guid Id(string texto) => Guid.TryParseExact(texto, "D", out var id) && id != Guid.Empty
        ? id : throw new ArgumentException("Informe o UUID completo.");

    internal static string Hash(string texto, bool completo = false) =>
        (completo ? texto.Length == 40 : texto.Length is >= 12 and <= 64) && texto.All(char.IsAsciiHexDigit)
            ? texto : throw new ArgumentException("Hash inválido.");

    internal static RespostaDaSupervisao Ok<T>(T dados) => new(0, ProtocoloDaSupervisao.Dados(dados));
    internal static RespostaDaSupervisao Recusar(string erro, int codigo = 3) => new(codigo, Erro: erro);
}
