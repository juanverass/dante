using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Dante.Infrastructure.AcessoWeb;

// O estado do acesso web não pode ser usado (diretório ou arquivo inseguro, ilegível, corrompido ou travado). Quem chama
// recusa a operação; nada é recriado nem ignorado em silêncio. A mensagem nunca traz caminho, hash ou token.
public sealed class AcessoWebIndisponivelException(string motivo, Exception? causa = null) : Exception(motivo, causa);

// Sessão do dono como o host a conhece: só o Id público, nunca o token nem o hash.
public sealed record SessaoDoDono(string Id, DateTimeOffset CriadaEm, DateTimeOffset RenovadaEm, DateTimeOffset ExpiraEm,
    DateTimeOffset Limite);

// Sessão recém-criada: o token só existe aqui, para ir ao cookie da resposta. Descartadas são os Ids das sessões mais
// antigas revogadas porque a nova passou de SessoesAtivas (para a auditoria de quem chama).
public sealed record SessaoEmitida(SessaoDoDono Sessao, string Token, IReadOnlyList<string> Descartadas);

// Estado da autenticação do dono na interface web (#405, AD-136), num arquivo do host, sem banco e sem migration:
// * código de entrada: gerado no host pela CLI local (EmitirCodigo), curto (8 caracteres de um alfabeto de 32, sem
//   letras ambíguas), com validade e de uso único. Só um código vale por vez: emitir outro descarta o anterior. Cada
//   tentativa errada conta no código; ao atingir TentativasPorCodigo, ele é descartado. O contador
//   persistido é conferido antes do código: se o limite configurado baixou, o código já esgotado é descartado sem aceitar. Usado, vencido, descartado,
//   inexistente ou errado têm a mesma resposta (null): quem chama não tem como dizer qual foi o caso;
// * sessão: token opaco de 256 bits (dweb_ + base64url) que só vai no cookie; no arquivo, só o SHA-256. Vale até a
//   inatividade e nunca além do limite absoluto desde a criação. Uso com menos de metade da inatividade restante
//   renova (grava). Revogar remove a entrada: a próxima autenticação, neste processo ou depois de reiniciar, não acha o
//   hash. Expiradas saem do arquivo a cada operação;
// * arquivo acesso-web.json no Diretorio, gravado por substituição atômica e sob uma trava de arquivo exclusiva, porque
//   a CLI e a WebApi são processos diferentes. No Unix, o diretório é 700 e o arquivo 600; link simbólico ou permissão
//   para grupo/outros recusam (fail-closed). Arquivo corrompido recusa; não é recriado.
public sealed class CofreDoAcessoWeb(ParametrosDoAcessoWeb parametros, TimeProvider relogio)
{
    public const string PrefixoDoToken = "dweb_";
    public const string NomeDoArquivo = "acesso-web.json";
    private const string NomeDaTrava = "acesso-web.lock";
    private const string Alfabeto = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int TamanhoDoCodigo = 8;

    private static readonly UnixFileMode SoDoDono = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly UnixFileMode DiretorioDoDono = SoDoDono | UnixFileMode.UserExecute;
    private static readonly UnixFileMode GrupoEOutros = UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
        UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private static readonly Regex Token = new("^dweb_[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public ParametrosDoAcessoWeb Parametros => parametros;

    // Gera o código no host e guarda só o hash. O texto devolvido é o único lugar em que ele existe.
    public string EmitirCodigo()
    {
        var caracteres = RandomNumberGenerator.GetItems<char>(Alfabeto, TamanhoDoCodigo);
        var codigo = new string(caracteres);
        Alterar(estado =>
        {
            var agora = relogio.GetUtcNow();
            estado.Codigo = new CodigoGuardado(Hash(codigo), agora + parametros.ValidadeDoCodigo, 0);
            return true;
        });
        return $"{codigo[..4]}-{codigo[4..]}";
    }

    // Troca o código por uma sessão. Qualquer recusa é null, sem motivo.
    public SessaoEmitida? Trocar(string? informado)
    {
        var normalizado = Normalizar(informado);
        var apresentado = Convert.FromHexString(Hash(normalizado ?? ""));
        SessaoEmitida? emitida = null;
        Alterar(estado =>
        {
            var agora = relogio.GetUtcNow();
            var alterado = Podar(estado, agora);
            if (estado.Codigo is not { } codigo) return alterado;
            // O contador é persistido e o limite vem da configuração do processo atual: se o limite baixou entre
            // instâncias (ou o arquivo já traz falhas além dele), o código está esgotado antes de ser conferido.
            if (codigo.Falhas >= parametros.TentativasPorCodigo)
            {
                estado.Codigo = null;
                return true;
            }
            var confere = CryptographicOperations.FixedTimeEquals(apresentado, Convert.FromHexString(codigo.Hash));
            if (!confere || normalizado is null)
            {
                var falhas = codigo.Falhas + 1;
                estado.Codigo = falhas >= parametros.TentativasPorCodigo ? null : codigo with { Falhas = falhas };
                return true;
            }

            estado.Codigo = null;
            var token = PrefixoDoToken + Base64Url(RandomNumberGenerator.GetBytes(32));
            var guardada = new SessaoGuardada(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), Hash(token),
                agora, agora, Min(agora + parametros.InatividadeDaSessao, agora + parametros.DuracaoMaximaDaSessao),
                agora + parametros.DuracaoMaximaDaSessao);
            estado.Sessoes.Add(guardada);
            var descartadas = new List<string>();
            while (estado.Sessoes.Count > ParametrosDoAcessoWeb.SessoesAtivas)
            {
                var antiga = estado.Sessoes.MinBy(s => s.CriadaEm)!;
                estado.Sessoes.Remove(antiga);
                descartadas.Add(antiga.Id);
            }
            emitida = new SessaoEmitida(guardada.Publica(), token, descartadas);
            return true;
        });
        return emitida;
    }

    // A sessão do token, renovada se for o caso; null se o token não tiver a forma, não existir, tiver sido revogado ou
    // expirado. Equivale a Identificar seguido de Renovar, sob uma única trava.
    public SessaoDoDono? Autenticar(string? token) => Localizar(token, renovar: true);

    // A sessão do token, sem renovar: quem ainda vai conferir a requisição (a proteção contra requisição forjada na
    // WebApi) identifica primeiro e só renova (Renovar) depois de aceitá-la, para que uma alteração recusada não prolongue
    // a sessão.
    public SessaoDoDono? Identificar(string? token) => Localizar(token, renovar: false);

    // Renova a sessão do Id, se for o caso; null se ela não existir mais (revogada ou expirada entre a identificação e a
    // renovação).
    public SessaoDoDono? Renovar(string id)
    {
        SessaoDoDono? encontrada = null;
        Alterar(estado =>
        {
            var agora = relogio.GetUtcNow();
            var alterado = Podar(estado, agora);
            var indice = estado.Sessoes.FindIndex(s => string.Equals(s.Id, id, StringComparison.Ordinal));
            if (indice < 0) return alterado;
            alterado |= RenovarSeFor(estado, indice, agora);
            encontrada = estado.Sessoes[indice].Publica();
            return alterado;
        });
        return encontrada;
    }

    private SessaoDoDono? Localizar(string? token, bool renovar)
    {
        if (token is null || !Token.IsMatch(token)) return null;
        var apresentado = Convert.FromHexString(Hash(token));
        SessaoDoDono? encontrada = null;
        Alterar(estado =>
        {
            var agora = relogio.GetUtcNow();
            var alterado = Podar(estado, agora);
            var indice = estado.Sessoes.FindIndex(s =>
                CryptographicOperations.FixedTimeEquals(apresentado, Convert.FromHexString(s.Hash)));
            if (indice < 0) return alterado;
            if (renovar) alterado |= RenovarSeFor(estado, indice, agora);
            encontrada = estado.Sessoes[indice].Publica();
            return alterado;
        });
        return encontrada;
    }

    // Uso com menos de metade da inatividade restante renova, sem passar do limite absoluto.
    private bool RenovarSeFor(Estado estado, int indice, DateTimeOffset agora)
    {
        var sessao = estado.Sessoes[indice];
        if (sessao.ExpiraEm - agora >= parametros.InatividadeDaSessao / 2) return false;
        estado.Sessoes[indice] = sessao with
        {
            RenovadaEm = agora, ExpiraEm = Min(agora + parametros.InatividadeDaSessao, sessao.Limite)
        };
        return true;
    }

    public IReadOnlyList<SessaoDoDono> Listar()
    {
        IReadOnlyList<SessaoDoDono> sessoes = [];
        Alterar(estado =>
        {
            var alterado = Podar(estado, relogio.GetUtcNow());
            sessoes = estado.Sessoes.OrderBy(s => s.CriadaEm).Select(s => s.Publica()).ToList();
            return alterado;
        });
        return sessoes;
    }

    public bool Revogar(string id)
    {
        var removida = false;
        Alterar(estado =>
        {
            var alterado = Podar(estado, relogio.GetUtcNow());
            removida = estado.Sessoes.RemoveAll(s => string.Equals(s.Id, id, StringComparison.Ordinal)) > 0;
            return alterado || removida;
        });
        return removida;
    }

    public int RevogarTodas()
    {
        var quantas = 0;
        Alterar(estado =>
        {
            Podar(estado, relogio.GetUtcNow());
            quantas = estado.Sessoes.Count;
            estado.Sessoes.Clear();
            return true;
        });
        return quantas;
    }

    // Letras maiúsculas ou minúsculas, com hífen ou espaços opcionais; fora do alfabeto ou do tamanho, null (e ainda conta
    // como tentativa errada).
    private static string? Normalizar(string? informado)
    {
        if (informado is null || informado.Length > 32) return null;
        var limpo = new StringBuilder(TamanhoDoCodigo);
        foreach (var c in informado)
        {
            if (c is '-' or ' ') continue;
            var maiuscula = char.ToUpperInvariant(c);
            if (!Alfabeto.Contains(maiuscula)) return null;
            limpo.Append(maiuscula);
        }
        return limpo.Length == TamanhoDoCodigo ? limpo.ToString() : null;
    }

    private static bool Podar(Estado estado, DateTimeOffset agora)
    {
        var alterado = false;
        if (estado.Codigo is { } codigo && codigo.ExpiraEm <= agora)
        {
            estado.Codigo = null;
            alterado = true;
        }
        return estado.Sessoes.RemoveAll(s => s.ExpiraEm <= agora || s.Limite <= agora) > 0 || alterado;
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;

    private static string Hash(string valor) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(valor)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ---- arquivo ----

    private string Arquivo => Path.Combine(parametros.Diretorio, NomeDoArquivo);

    private void Alterar(Func<Estado, bool> operacao)
    {
        PrepararDiretorio();
        using var trava = Travar();
        var estado = Ler();
        if (operacao(estado)) Gravar(estado);
    }

    private void PrepararDiretorio()
    {
        try
        {
            if (!Directory.Exists(parametros.Diretorio))
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(parametros.Diretorio);
                else Directory.CreateDirectory(parametros.Diretorio, DiretorioDoDono);
            }
            var diretorio = new DirectoryInfo(parametros.Diretorio);
            if (diretorio.LinkTarget is not null ||
                (!OperatingSystem.IsWindows() && (diretorio.UnixFileMode & GrupoEOutros) != 0))
                throw new AcessoWebIndisponivelException(
                    "o diretório do acesso web não é só do dono (link simbólico ou permissão para grupo/outros; use 700).");
        }
        catch (Exception erro) when (erro is IOException or UnauthorizedAccessException)
        {
            throw new AcessoWebIndisponivelException("o diretório do acesso web não pode ser usado.", erro);
        }
    }

    private FileStream Travar()
    {
        var opcoes = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows()) opcoes.UnixCreateMode = SoDoDono;
        var caminho = Path.Combine(parametros.Diretorio, NomeDaTrava);
        for (var tentativa = 0; ; tentativa++)
        {
            try
            {
                return new FileStream(caminho, opcoes);
            }
            catch (IOException) when (tentativa < 250)
            {
                Thread.Sleep(20);
            }
            catch (Exception erro) when (erro is IOException or UnauthorizedAccessException)
            {
                throw new AcessoWebIndisponivelException("o estado do acesso web está travado por outro processo.", erro);
            }
        }
    }

    private Estado Ler()
    {
        try
        {
            var arquivo = new FileInfo(Arquivo);
            if (!arquivo.Exists && arquivo.LinkTarget is null) return new Estado { Versao = 1, Sessoes = [] };
            if (arquivo.LinkTarget is not null ||
                (!OperatingSystem.IsWindows() && (arquivo.UnixFileMode & GrupoEOutros) != 0))
                throw new AcessoWebIndisponivelException(
                    "o arquivo do acesso web não é só do dono (link simbólico ou permissão para grupo/outros; use 600).");
            using var fluxo = arquivo.OpenRead();
            var estado = JsonSerializer.Deserialize<Estado>(fluxo, Json);
            if (estado is null || estado.Versao != 1)
                throw new AcessoWebIndisponivelException("o arquivo do acesso web está em formato desconhecido.");
            if (!Integro(estado))
                throw new AcessoWebIndisponivelException("o arquivo do acesso web está corrompido.");
            return estado;
        }
        catch (JsonException erro)
        {
            throw new AcessoWebIndisponivelException("o arquivo do acesso web está corrompido.", erro);
        }
        catch (Exception erro) when (erro is IOException or UnauthorizedAccessException)
        {
            throw new AcessoWebIndisponivelException("o arquivo do acesso web não pode ser lido.", erro);
        }
    }

    // Um JSON sintaticamente válido ainda pode estar incompleto ou adulterado: campos obrigatórios ausentes, hash ou Id
    // fora da forma, datas incoerentes, Ids repetidos ou hashes de sessão repetidos
    // (o mesmo cookie autenticaria por mais de uma entrada e sobreviveria à revogação de uma delas) recusam a leitura antes de qualquer operação, e nada é regravado.
    private static bool Integro(Estado estado)
    {
        if (estado.Sessoes is null) return false;
        if (estado.Codigo is { } codigo &&
            (!HashValido(codigo.Hash) || codigo.ExpiraEm == default || codigo.Falhas < 0))
            return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sessao in estado.Sessoes)
        {
            if (sessao is null || sessao.Id is null || !IdValido(sessao.Id) || !ids.Add(sessao.Id) ||
                !HashValido(sessao.Hash) || !hashes.Add(sessao.Hash) || sessao.CriadaEm == default || sessao.RenovadaEm < sessao.CriadaEm ||
                sessao.ExpiraEm < sessao.RenovadaEm || sessao.Limite < sessao.ExpiraEm)
                return false;
        }
        return true;
    }

    private static bool HashValido(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower);

    private static bool IdValido(string id) => id.Length == 16 && id.All(char.IsAsciiHexDigitLower);

    private void Gravar(Estado estado)
    {
        var temporario = Arquivo + ".tmp";
        try
        {
            File.Delete(temporario);
            var opcoes = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) opcoes.UnixCreateMode = SoDoDono;
            using (var fluxo = new FileStream(temporario, opcoes))
            {
                JsonSerializer.Serialize(fluxo, estado, Json);
                fluxo.Flush(flushToDisk: true);
            }
            File.Move(temporario, Arquivo, overwrite: true);
        }
        catch (Exception erro) when (erro is IOException or UnauthorizedAccessException)
        {
            throw new AcessoWebIndisponivelException("o arquivo do acesso web não pode ser gravado.", erro);
        }
    }

    // Sem valores iniciais: um campo ausente no arquivo é recusado (JsonRequired), nunca preenchido por padrão.
    private sealed class Estado
    {
        [JsonRequired] public int Versao { get; set; }
        [JsonRequired] public CodigoGuardado? Codigo { get; set; }
        [JsonRequired] public List<SessaoGuardada> Sessoes { get; set; } = null!;
    }

    private sealed record CodigoGuardado(string Hash, DateTimeOffset ExpiraEm, int Falhas);

    private sealed record SessaoGuardada(string Id, string Hash, DateTimeOffset CriadaEm, DateTimeOffset RenovadaEm,
        DateTimeOffset ExpiraEm, DateTimeOffset Limite)
    {
        public SessaoDoDono Publica() => new(Id, CriadaEm, RenovadaEm, ExpiraEm, Limite);
    }
}
