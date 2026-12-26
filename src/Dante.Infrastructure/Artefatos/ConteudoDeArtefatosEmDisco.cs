using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Dante.Application.Artefatos;

namespace Dante.Infrastructure.Artefatos;

// Conteúdo dos artefatos versionados (#425, AD-109) em ~/.dante/artefatos/<2 primeiros do hash>/<hash>, só do usuário do
// host (diretórios 0700, arquivos 0600). Fica fora de ~/.dante/artifacts, que o Worker varre na partida: aqui nada é
// apagado por conta própria. Nunca segue link: um link no lugar de um diretório ou de um arquivo recusa a operação, e a
// remoção de um link apaga só o link. Criar a instância não toca no disco; o diretório nasce na primeira entrega.
public sealed class ConteudoDeArtefatosEmDisco : IConteudoDeArtefatos
{
    private const UnixFileMode SoDoDonoDiretorio = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode SoDoDonoArquivo = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly Regex FormatoDoHash = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    // Uma trava por primeiro byte do hash, por raiz, compartilhada por todas as instâncias do processo (ReservarAsync).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim[]> Travas =
        new(StringComparer.Ordinal);

    public ConteudoDeArtefatosEmDisco(string? raiz = null)
    {
        raiz ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dante", "artefatos");
        if (!Path.IsPathFullyQualified(raiz)) throw new ArgumentException("O diretório dos artefatos deve ter path absoluto.");
        Raiz = Path.GetFullPath(raiz);
    }

    public string Raiz { get; }

    public async Task GravarAsync(string sha256, ReadOnlyMemory<byte> conteudo, CancellationToken cancellationToken = default)
    {
        var destino = Caminho(sha256);
        var diretorio = CriarDiretorio(Path.GetDirectoryName(destino)!);
        if (Existente(sha256, conteudo.Length) is { } atual && atual.LongLength == conteudo.Length &&
            Convert.ToHexStringLower(SHA256.HashData(atual)) == sha256)
        {
            // Reaproveitado: a data renovada mantém o arquivo fora do alcance da carência da limpeza.
            File.SetLastWriteTimeUtc(destino, DateTime.UtcNow);
            return;
        }
        // Ausente, alterado no disco, ou link, hard link ou entrada especial no lugar: grava ao lado e troca pelo nome do
        // hash numa operação só. A troca substitui a entrada do diretório, sem seguir link nem tocar no que ela apontava.
        var temporario = Path.Combine(diretorio, $"{sha256}.{Guid.NewGuid():N}.part");
        try
        {
            var opcoes = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) opcoes.UnixCreateMode = SoDoDonoArquivo;
            await using (var arquivo = new FileStream(temporario, opcoes))
            {
                await arquivo.WriteAsync(conteudo, cancellationToken);
                await arquivo.FlushAsync(cancellationToken);
                arquivo.Flush(flushToDisk: true);
            }
            File.Move(temporario, destino, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporario)) File.Delete(temporario);
        }
    }

    public Task<byte[]?> LerAsync(string sha256, long tamanhoMaximo, CancellationToken cancellationToken = default)
    {
        var caminho = Caminho(sha256);
        ConferirDiretorios(Path.GetDirectoryName(caminho)!);
        if (new FileInfo(caminho).LinkTarget is not null)
            throw new InvalidOperationException("Link no lugar do conteúdo do artefato.");
        if (!Directory.Exists(Raiz)) return Task.FromResult<byte[]?>(null);
        // Pelo kernel, a partir da raiz: nenhum link, só arquivo comum com um link físico, o mesmo inode do início ao fim, e
        // no máximo um byte além do registrado (maior que isso já não confere).
        return Task.FromResult(LeituraConfinadaDeArtefato.Ler(Raiz, Relativo(sha256), tamanhoMaximo));
    }

    public Task<IReadOnlyList<string>> ListarAnterioresAAsync(DateTimeOffset instante, CancellationToken cancellationToken = default)
    {
        var raiz = new DirectoryInfo(Raiz);
        if (!raiz.Exists || raiz.LinkTarget is not null) return Task.FromResult<IReadOnlyList<string>>([]);
        var encontrados = new List<string>();
        foreach (var subdiretorio in raiz.EnumerateDirectories())
        {
            if (subdiretorio.LinkTarget is not null) continue;
            foreach (var arquivo in subdiretorio.EnumerateFiles())
                if (FormatoDoHash.IsMatch(arquivo.Name) && arquivo.Name.StartsWith(subdiretorio.Name, StringComparison.Ordinal) &&
                    arquivo.LastWriteTimeUtc < instante.UtcDateTime)
                    encontrados.Add(arquivo.Name);
        }
        return Task.FromResult<IReadOnlyList<string>>(encontrados);
    }

    public Task<bool> ApagarAsync(string sha256, CancellationToken cancellationToken = default)
    {
        var caminho = Caminho(sha256);
        ConferirDiretorios(Path.GetDirectoryName(caminho)!);
        var info = new FileInfo(caminho);
        if (!info.Exists && info.LinkTarget is null) return Task.FromResult(false);
        // Um link é apagado como link, sem seguir.
        info.Delete();
        return Task.FromResult(true);
    }

    public async Task<IAsyncDisposable> ReservarAsync(string sha256, CancellationToken cancellationToken = default)
    {
        _ = Caminho(sha256);
        var trava = Travas.GetOrAdd(Raiz, _ => Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray())[
            Convert.ToByte(sha256[..2], 16)];
        await trava.WaitAsync(cancellationToken);
        return new Reserva(trava);
    }

    private sealed class Reserva(SemaphoreSlim trava) : IAsyncDisposable
    {
        private int liberada;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref liberada, 1) == 0) trava.Release();
            return ValueTask.CompletedTask;
        }
    }

    // O conteúdo atual pelo hash, lido confinado; nulo se ausente ou se o que está no lugar não é um arquivo comum aceitável.
    private byte[]? Existente(string sha256, long tamanho)
    {
        try { return LeituraConfinadaDeArtefato.Ler(Raiz, Relativo(sha256), tamanho); }
        catch (InvalidOperationException) { return null; }
    }

    private static string Relativo(string sha256) => sha256[..2] + "/" + sha256;

    private string Caminho(string sha256)
    {
        if (sha256 is null || !FormatoDoHash.IsMatch(sha256)) throw new ArgumentException("SHA-256 inválido.");
        return Path.Combine(Raiz, sha256[..2], sha256);
    }

    private string CriarDiretorio(string diretorio)
    {
        foreach (var caminho in new[] { Raiz, diretorio })
        {
            if (new DirectoryInfo(caminho).LinkTarget is not null)
                throw new InvalidOperationException("Link no diretório dos artefatos.");
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(caminho);
            else Directory.CreateDirectory(caminho, SoDoDonoDiretorio);
        }
        ConferirDiretorios(diretorio);
        return diretorio;
    }

    private void ConferirDiretorios(string diretorio)
    {
        if (new DirectoryInfo(Raiz).LinkTarget is not null || new DirectoryInfo(diretorio).LinkTarget is not null)
            throw new InvalidOperationException("Link no diretório dos artefatos.");
    }
}
