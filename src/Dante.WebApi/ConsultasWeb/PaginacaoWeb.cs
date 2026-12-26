using System.Globalization;
using System.Text;
using Dante.WebApi.EventosWeb;
using Microsoft.AspNetCore.WebUtilities;

namespace Dante.WebApi.ConsultasWeb;

// Posição de um item na ordem de uma listagem (#515, AD-137): Primeira, depois Segunda, depois Terceira (ordinal). Cada listagem
// monta a chave de forma que a ordem crescente seja a ordem exibida (a mais recente primeiro vira número negativo).
internal readonly record struct ChaveDaPagina(long Primeira, long Segunda, string Terceira) : IComparable<ChaveDaPagina>
{
    public int CompareTo(ChaveDaPagina outra)
    {
        var comparacao = Primeira.CompareTo(outra.Primeira);
        if (comparacao == 0) comparacao = Segunda.CompareTo(outra.Segunda);
        return comparacao != 0 ? comparacao : string.CompareOrdinal(Terceira, outra.Terceira);
    }
}

// Paginação por cursor: o cursor é a chave do último item entregue, opaca para o cliente (base64url de "v1:…"). A página seguinte
// começa no primeiro item depois dessa chave, então um item gravado ou removido entre duas páginas não faz outro se repetir nem
// sumir. Nada fica guardado no host.
internal static class PaginacaoWeb
{
    public const int LimitePadrao = 50;
    public const int LimiteMaximo = 100;
    private const string Versao = "v1";
    internal const int TamanhoMaximoDoCursor = 512;

    public static PaginaWebDto<T> Paginar<T>(IEnumerable<(T Item, ChaveDaPagina Chave)> itens, PedidoDePagina pedido)
    {
        var ordenados = itens.OrderBy(par => par.Chave).ToArray();
        var restantes = pedido.Depois is { } depois ? ordenados.Where(par => par.Chave.CompareTo(depois) > 0).ToArray() : ordenados;
        var pagina = restantes.Take(pedido.Limite).ToArray();
        var proximo = restantes.Length > pagina.Length ? Cursor(pagina[^1].Chave) : null;
        return new PaginaWebDto<T>(pagina.Select(par => par.Item).ToArray(), proximo);
    }

    internal static string Cursor(ChaveDaPagina chave) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(string.Join(':', Versao,
        chave.Primeira.ToString(CultureInfo.InvariantCulture), chave.Segunda.ToString(CultureInfo.InvariantCulture), chave.Terceira)));

    internal static ChaveDaPagina? LerCursor(string texto)
    {
        if (texto.Length is 0 or > TamanhoMaximoDoCursor || !texto.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return null;
        string decodificado;
        try
        {
            decodificado = new UTF8Encoding(false, true).GetString(WebEncoders.Base64UrlDecode(texto));
        }
        catch (Exception erro) when (erro is FormatException or DecoderFallbackException)
        {
            return null;
        }
        var partes = decodificado.Split(':', 4);
        if (partes is not [Versao, var primeira, var segunda, var terceira] || !Numero(primeira, out var a) ||
            !Numero(segunda, out var b) || terceira.Any(char.IsControl))
            return null;
        return new ChaveDaPagina(a, b, terceira);
    }

    // Só dígitos ASCII, com um sinal de menos opcional (as listagens da mais recente para a mais antiga usam número negativo).
    private static bool Numero(string texto, out long numero)
    {
        numero = 0;
        var negativo = texto.StartsWith('-');
        if (!FormaDosEventosWeb.TentarLerNumero(negativo ? texto[1..] : texto, out var absoluto)) return false;
        numero = negativo ? -absoluto : absoluto;
        return true;
    }
}

// O que a requisição pediu da página: o limite e, a partir da segunda página, a chave do último item já entregue.
internal sealed record PedidoDePagina(int Limite, ChaveDaPagina? Depois);
