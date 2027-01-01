using System.Text;
using System.Text.RegularExpressions;
using Dante.Application.Planilhas;

namespace Dante.Infrastructure.Planilhas;

// Instantâneos dos pedidos de escrita das execuções automáticas (#430, AD-130) em ~/.dante/planilhas/pedidos/<sha256>.json (0600), um
// arquivo por conteúdo, gravado de forma atômica. Quem lê confere o hash do conteúdo; aqui só se guarda e se devolve.
public sealed partial class InstantaneosDePedidosDePlanilhaEmArquivo(string diretorio) : IInstantaneosDePedidosDePlanilha
{
    private const int MaximoDoConteudo = 1_000_000;

    public string Diretorio => Path.Combine(diretorio, "pedidos");

    public async Task GuardarAsync(string hash, string conteudo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conteudo);
        var caminho = Caminho(hash);
        var bytes = Encoding.UTF8.GetBytes(conteudo);
        if (bytes.Length > MaximoDoConteudo) throw new ArgumentException("Instantâneo grande demais.", nameof(conteudo));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Diretorio);
        else Directory.CreateDirectory(Diretorio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temporario = caminho + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var stream = new FileStream(temporario, options))
                await stream.WriteAsync(bytes, cancellationToken);
            File.Move(temporario, caminho, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporario)) File.Delete(temporario);
        }
    }

    public async Task<string?> ObterAsync(string hash, CancellationToken cancellationToken = default)
    {
        var caminho = Caminho(hash);
        if (!File.Exists(caminho)) return null;
        var info = new FileInfo(caminho);
        if (info.Length > MaximoDoConteudo) return null;
        return await File.ReadAllTextAsync(caminho, Encoding.UTF8, cancellationToken);
    }

    // Só o hash vira nome de arquivo: nada fora do diretório dos pedidos é lido ou gravado.
    private string Caminho(string hash) => hash is not null && Sha256().IsMatch(hash)
        ? Path.Combine(Diretorio, hash + ".json")
        : throw new ArgumentException("Hash de instantâneo inválido.", nameof(hash));

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256();
}
