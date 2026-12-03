using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dante.Cli.Cadastro;

// Auditoria complementar do cadastro local (#373, DA1): o banco grava só id_do_autor, sem o canal, então cada operação
// que grava acrescenta duas linhas JSON (intenção antes da transação, resultado depois) em
// ~/.local/state/dante/cadastro-local.jsonl, com a origem "cli-local", o usuário do SO, o host, o autor escolhido, o
// destino (host:porta/database, sem usuário nem senha) e o alvo. Diretório 700 e arquivo 600, criados assim; um
// existente mais aberto, um link ou outro tipo de arquivo recusam o cadastro antes de qualquer gravação.
// Não é imutável nem prova criptográfica de identidade: é o registro local do que a CLI fez, para cruzar com o banco.
public sealed class AuditoriaDoCadastroLocal(string caminho, TimeProvider? relogio = null)
{
    public const string Formato = "dante.cadastro.auditoria/v1";
    public const string Origem = "cli-local";

    private const UnixFileMode SoDono = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DiretorioSoDono = SoDono | UnixFileMode.UserExecute;
    private const UnixFileMode Abertos = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                         UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public string Caminho { get; } = caminho;

    public static string PadraoNoHome(string home) => Path.Combine(home, ".local", "state", "dante", "cadastro-local.jsonl");

    // Uma operação gravada: a intenção e, depois, o resultado, com o mesmo id.
    public sealed record Operacao(Guid Id, string Nome, AutorDoCadastro Autor, DestinoDoCadastro Destino, JsonObject Alvo);

    public Operacao Intencao(string nome, AutorDoCadastro autor, DestinoDoCadastro destino, JsonObject alvo)
    {
        var operacao = new Operacao(Guid.NewGuid(), nome, autor, destino, alvo);
        Gravar(Linha(operacao, "intencao", null));
        return operacao;
    }

    public void Resultado(Operacao operacao, string situacao, int codigo, JsonObject? detalhe = null) =>
        Gravar(Linha(operacao, "resultado", new JsonObject
        {
            ["situacao"] = situacao,
            ["codigo"] = codigo,
            ["detalhe"] = detalhe
        }));

    private JsonObject Linha(Operacao operacao, string fase, JsonObject? resultado) => new()
    {
        ["formato"] = Formato,
        ["instante"] = relogio.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["origem"] = Origem,
        ["fase"] = fase,
        ["idDaOperacao"] = operacao.Id.ToString("D"),
        ["operacao"] = operacao.Nome,
        ["usuarioDoSo"] = Environment.UserName,
        ["uid"] = Uid(),
        ["host"] = Environment.MachineName,
        ["autor"] = new JsonObject { ["apelido"] = operacao.Autor.Apelido, ["id"] = operacao.Autor.Id },
        ["banco"] = operacao.Destino.ToString(),
        ["alvo"] = operacao.Alvo.DeepClone(),
        ["resultado"] = resultado
    };

    // Append com fsync: a linha está no disco antes de a CLI seguir. Falha aqui é falha do cadastro.
    private void Gravar(JsonObject linha)
    {
        if (OperatingSystem.IsWindows())
            throw new CadastroLocalRecusadoException("o cadastro local só roda no host Linux/Unix do D.A.N.T.E.");
        var diretorio = Path.GetDirectoryName(Caminho)!;
        try
        {
            if (!Directory.Exists(diretorio)) Directory.CreateDirectory(diretorio, DiretorioSoDono);
            var infoDoDiretorio = new DirectoryInfo(diretorio);
            if (infoDoDiretorio.LinkTarget is not null || (infoDoDiretorio.UnixFileMode & Abertos) != 0)
                throw Recusa();
            var arquivo = new FileInfo(Caminho);
            if (arquivo.Exists && (arquivo.LinkTarget is not null || (arquivo.UnixFileMode & Abertos) != 0))
                throw Recusa();
            using var fluxo = new FileStream(Caminho, new FileStreamOptions
            {
                Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read, UnixCreateMode = SoDono
            });
            if ((File.GetUnixFileMode(fluxo.SafeFileHandle) & Abertos) != 0) throw Recusa();
            var bytes = Encoding.UTF8.GetBytes(linha.ToJsonString(new JsonSerializerOptions { WriteIndented = false }) + "\n");
            fluxo.Write(bytes);
            fluxo.Flush(flushToDisk: true);
        }
        catch (Exception erro) when (erro is IOException or UnauthorizedAccessException)
        {
            throw new CadastroLocalRecusadoException("a auditoria local do cadastro não pôde ser gravada; nada foi " +
                "cadastrado por esta operação.");
        }
    }

    private CadastroLocalRecusadoException Recusa() => new("a auditoria local do cadastro precisa de diretório 700 e " +
        "arquivo 600 do próprio usuário, sem links; nada foi cadastrado por esta operação.");

    private static uint? Uid() => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? geteuid() : null;

    [DllImport("libc", SetLastError = false)]
    private static extern uint geteuid();
}
