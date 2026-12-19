using System.Globalization;
using Dante.Application.Execucoes;

namespace Dante.Infrastructure.Contextos;

// Espaço livre no sistema de arquivos de cada raiz de trabalho, lido na hora (#469, AD-148). Raiz que ainda não existe usa o ancestral
// que existe. Leitura que falha conta como falta: sem saber, nada começa.
internal sealed class EspacoEmDiscoDoHost(IReadOnlyList<(string Nome, string Caminho)> raizes, long minimoMiB,
    Func<string, long>? livres = null) : IEspacoDoHost
{
    private readonly Func<string, long> livres = livres ?? Livres;

    internal const long EsgotadoMiB = 1024;

    public string? Falta() => Abaixo(minimoMiB);

    public string? Esgotado() => Abaixo(Math.Min(minimoMiB, EsgotadoMiB));

    private string? Abaixo(long limiteMiB)
    {
        if (limiteMiB <= 0) return null;
        foreach (var (nome, caminho) in raizes)
        {
            long livre;
            try
            {
                livre = livres(caminho) / (1024 * 1024);
            }
            catch (Exception falha) when (falha is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return $"Sem espaço em disco conhecido para {nome}: a leitura falhou";
            }
            if (livre < limiteMiB) return $"Sem espaço em disco para {nome}: {GiB(livre)} GiB livres, mínimo {GiB(minimoMiB)} GiB";
        }
        return null;
    }

    private static string GiB(long mib) => (mib / 1024d).ToString("0.0", CultureInfo.GetCultureInfo("pt-BR"));

    private static long Livres(string caminho)
    {
        var existente = Path.GetFullPath(caminho);
        while (!Directory.Exists(existente)) existente = Path.GetDirectoryName(existente) ?? throw new IOException("Raiz sem ancestral.");
        return new DriveInfo(existente).AvailableFreeSpace;
    }
}
