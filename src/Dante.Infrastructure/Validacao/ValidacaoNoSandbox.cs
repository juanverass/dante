using System.Diagnostics;
using System.Text;
using Dante.Application.Execucoes;
using Dante.Application.SegurancaDoBrain;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Dante.Infrastructure.IntegracaoDeCodigo;
using Microsoft.Extensions.Logging;

namespace Dante.Infrastructure.Validacao;

// Build e testes do artefato em bubblewrap, dentro de um scope systemd por etapa (#369, AD-98), com os mesmos mecanismos do
// sandbox dos agentes (AD-63/AD-78). O código que roda aqui foi escrito por um agente e não é confiável:
// * sem rede (nem proxy), sem credencial, sem home, sem socket do host; /etc sintético; memória, tarefas e prazo no scope;
// * a worktree e o diretório Git comum entram só para leitura. A fonte é um clone novo na base, com os arquivos da worktree por
//   cima e sem os ignorados: um bin/ ou obj/ deixado pelo agente não participa;
// * o hash do artefato é conferido antes e depois: o que foi validado é o que o revisor e o gate veem;
// * quem decide é o código de saída de cada etapa, lido pelo host. A saída é só diagnóstico, cortada e redigida.
internal sealed class ValidacaoNoSandbox(ArquivosDaEsteira arquivos, IGerenciadorDeWorktrees worktrees, string raizDoEstado,
    string homeDoHost, int simultaneas = 1, ILogger<ValidacaoNoSandbox>? logger = null, string bubblewrap = "/usr/bin/bwrap",
    IEspacoDoHost? espaco = null, IReadOnlyList<string>? referenciasProtegidas = null)
    : IValidacaoDoArtefato
{
    internal const int LimiteDaSaida = 12_000;
    private static readonly TimeSpan FolgaDaSaida = TimeSpan.FromSeconds(2);
    private const string Fonte = "/trabalho/fonte";

    // Script fixo; a base vai como argumento. O índice fica na base, então o clean só remove o que o .gitignore do próprio
    // artefato ignora.
    private const string Preparo = """
        set -eu
        git clone --quiet --shared --no-checkout /repo.git /trabalho/fonte
        cd /trabalho/fonte
        git remote remove origin
        git checkout --quiet --detach "$1"
        git ls-files -z | xargs -0 -r rm -f --
        tar -C /worktree --exclude=.git -cf - . | tar -xf -
        git clean -fdXq
        """;

    // A fonte de uma árvore exata (#423, AD-134): o head publicado como HEAD e a árvore inteira no index e nos arquivos. Nada vem
    // da worktree nem é limpo: o que a árvore rastreia é o que roda, ignorado ou não.
    internal const string PreparoDaArvore = """
        set -eu
        git clone --quiet --shared --no-checkout /repo.git /trabalho/fonte
        cd /trabalho/fonte
        git remote remove origin
        test "$(git cat-file -t "$2")" = tree
        git checkout --quiet --detach "$1"
        git read-tree --reset -u "$2"
        """;

    private readonly SemaphoreSlim vagas = new(simultaneas, simultaneas);

    public bool Configurada(string alias)
    {
        try { return arquivos.Ler(alias, ConfiguracaoDaValidacao.Sufixo) is not null; }
        catch (InvalidDataException) { return true; }
    }

    public Task<ResultadoDaValidacaoDto> ValidarAsync(WorktreePlanejada worktree, string hashDoArtefato,
        CancellationToken cancellationToken = default) => ValidarAsync(worktree, hashDoArtefato, null, cancellationToken);

    public Task<ResultadoDaValidacaoDto> ValidarArvoreAsync(WorktreePlanejada worktree, string head, string arvore,
        string hashDoArtefato, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(arvore);
        if (!Sha1.IsMatch(head) || !Sha1.IsMatch(arvore))
            return Task.FromResult(new ResultadoDaValidacaoDto(SituacaoDaValidacao.Indisponivel, hashDoArtefato,
                Motivo: "O head ou a árvore do artefato estão fora da forma."));
        return ValidarAsync(worktree, hashDoArtefato, (head, arvore), cancellationToken);
    }

    private static readonly System.Text.RegularExpressions.Regex Sha1 = new("^[0-9a-f]{40}$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private async Task<ResultadoDaValidacaoDto> ValidarAsync(WorktreePlanejada worktree, string hashDoArtefato,
        (string Head, string Arvore)? arvore, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(worktree);
        ConfiguracaoDaValidacao configuracao;
        try
        {
            if (arquivos.Ler(worktree.Alias, ConfiguracaoDaValidacao.Sufixo) is not { } bytes)
                return new(SituacaoDaValidacao.NaoConfigurada, hashDoArtefato);
            configuracao = ConfiguracaoDaValidacao.Ler(bytes, homeDoHost);
        }
        catch (InvalidDataException falha)
        {
            return new(SituacaoDaValidacao.Indisponivel, hashDoArtefato, Motivo: falha.Message);
        }
        if (!OperatingSystem.IsLinux())
            return new(SituacaoDaValidacao.Indisponivel, hashDoArtefato, Motivo: "A validação em sandbox exige Linux.");
        await vagas.WaitAsync(cancellationToken);
        var inicio = Stopwatch.GetTimestamp();
        try
        {
            var resultado = await ExecutarAsync(worktree, hashDoArtefato, arvore, configuracao, cancellationToken);
            return resultado with { HashDaConfiguracao = configuracao.Hash, Duracao = Stopwatch.GetElapsedTime(inicio) };
        }
        catch (Exception falha) when (falha is AgentProcessStartException or WorktreeInvalidaException or IOException
                                          or UnauthorizedAccessException)
        {
            logger?.LogWarning("Validação do artefato indisponível ({ErrorType}).", falha.GetType().Name);
            return new(SituacaoDaValidacao.Indisponivel, hashDoArtefato, HashDaConfiguracao: configuracao.Hash,
                Motivo: falha is AgentProcessStartException or WorktreeInvalidaException ? falha.Message
                    : "Falha de arquivo ao preparar o sandbox da validação.");
        }
        finally
        {
            vagas.Release();
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private async Task<ResultadoDaValidacaoDto> ExecutarAsync(WorktreePlanejada worktree, string hash,
        (string Head, string Arvore)? arvore, ConfiguracaoDaValidacao configuracao, CancellationToken cancellationToken)
    {
        if (!File.Exists(bubblewrap)) throw new AgentProcessStartException($"Validação indisponível: bubblewrap ausente ({bubblewrap}).");
        if (espaco?.Falta() is { } falta) return new(SituacaoDaValidacao.Indisponivel, hash, Motivo: falta + ".");
        // Com a árvore, o conteúdo é o objeto: não há o que conferir na worktree aqui (o hash dela contra a base não é o do artefato).
        if (arvore is null && await HashAtualAsync(worktree, cancellationToken) != hash) return Mudou(hash);
        var raiz = CaminhosDoSandbox.RaizDeTrabalho(worktree.Caminho, homeDoHost, raizDoEstado);
        var git = CaminhosDoSandbox.DiretorioGitComum(raiz) ??
            throw new AgentProcessStartException("A worktree não aponta para um repositório Git.");
        var montagens = configuracao.Montagens.Select(m => m with { Origem = CaminhosDoSandbox.DiretorioReal(m.Origem, "Montagem da validação") })
            .ToArray();
        EstadoDoSandbox.LimparOrfaos(raizDoEstado, _ => false);
        using var estado = EstadoDoSandbox.Criar(raizDoEstado, geteuid(), getegid());
        try
        {
            Directory.CreateDirectory(Path.Combine(estado.Home, "home"));
            var prazo = DateTimeOffset.UtcNow.AddMinutes(configuracao.PrazoMinutos);
            var etapas = configuracao.Etapas.Prepend(arvore is { } fonte
                ? new EtapaDaValidacao("preparar", ["/usr/bin/bash", "-c", PreparoDaArvore, "preparar", fonte.Head, fonte.Arvore])
                : new EtapaDaValidacao("preparar", ["/usr/bin/bash", "-c", Preparo, "preparar", worktree.ShaBase]));
            foreach (var etapa in etapas)
            {
                var preparo = etapa.Nome == "preparar" && etapa.Comando[2] is Preparo or PreparoDaArvore;
                var resta = prazo - DateTimeOffset.UtcNow;
                if (resta <= TimeSpan.Zero) return Prazo(etapa.Nome, "");
                var (codigo, saida) = await RodarAsync(estado, raiz, git, montagens, configuracao, etapa, preparo,
                    preparo && arvore is null, resta, cancellationToken);
                if (codigo == 0) continue;
                // O preparo só usa Git e arquivos: falhar ali é do ambiente, não do artefato.
                if (preparo)
                    return new(SituacaoDaValidacao.Indisponivel, hash, etapa.Nome, "A fonte não pôde ser preparada.", Diagnostico(saida));
                // Com o disco no fim, compilador e testes falham por causa que não é do artefato (#469, AD-148). O estado desta validação
                // ainda está no disco aqui, então a leitura vê o que a etapa encontrou.
                if (espaco?.Esgotado() is { } esgotado)
                    return new(SituacaoDaValidacao.Indisponivel, hash, etapa.Nome, esgotado + ".");
                return codigo is null ? Prazo(etapa.Nome, saida)
                    : new(SituacaoDaValidacao.Reprovada, hash, etapa.Nome, $"A etapa terminou com código {codigo}.", Diagnostico(saida));
            }
            return arvore is not null || await HashAtualAsync(worktree, cancellationToken) == hash
                ? new(SituacaoDaValidacao.Aprovada, hash) : Mudou(hash);
        }
        finally
        {
            estado.Remover();
        }

        ResultadoDaValidacaoDto Prazo(string etapa, string saida) => new(SituacaoDaValidacao.Reprovada, hash, etapa,
            $"A validação passou do prazo de {configuracao.PrazoMinutos} min.", Diagnostico(saida));
    }

    // Código nulo: o scope foi encerrado pelo prazo.
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private async Task<(int? Codigo, string Saida)> RodarAsync(EstadoDoSandbox estado, string raiz, string git,
        IReadOnlyList<MontagemDaValidacao> montagens, ConfiguracaoDaValidacao configuracao, EtapaDaValidacao etapa, bool preparo,
        bool comWorktree, TimeSpan prazo, CancellationToken cancellationToken)
    {
        var inicio = new ProcessStartInfo(bubblewrap)
        {
            UseShellExecute = false, WorkingDirectory = estado.Caminho, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        inicio.Environment.Clear();
        foreach (var (nome, valor) in configuracao.Ambiente.Concat(Fixas)) inicio.Environment[nome] = valor;
        foreach (var argumento in Argumentos(estado.Caminho, raiz, git, montagens, etapa, preparo, comWorktree))
            inicio.ArgumentList.Add(argumento);
        // Antes de cada etapa, sobre as montagens dela (#513, AD-170): worktree, Git, bases e estado nunca alcançam a referência do
        // token de longa duração. Alcançável, a validação fica indisponível com o motivo e nada roda.
        if (AlcanceDaReferencia.Conferir(referenciasProtegidas ?? [], inicio.ArgumentList.ToArray()) is { } alcance)
            throw new AgentProcessStartException(alcance + "; validação recusada.");
        var limites = new LimitesDoSandbox(prazo < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : prazo,
            configuracao.MemoriaMiB * 1024L * 1024, configuracao.Tarefas);
        var contido = await ContencaoSystemd.IniciarAsync(inicio, cancellationToken, propriedades: limites.PropriedadesDoScope());
        var fim = new FimDaSaida(LimiteDaSaida);
        var venceu = false;
        try
        {
            contido.Entrada.Close();
            using var limite = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limite.CancelAfter(prazo + TimeSpan.FromSeconds(5));
            try
            {
                // O fim da etapa é a saída do processo principal. Um servidor que ela deixou para trás (o compilador do .NET, por
                // exemplo) mantém os canais abertos: o resto da saída ganha uma folga curta, e o scope inteiro é encerrado.
                using var folga = CancellationTokenSource.CreateLinkedTokenSource(limite.Token);
                var leitura = Task.WhenAll(fim.LerAsync(contido.Saida, folga.Token), fim.LerAsync(contido.Erro, folga.Token));
                await contido.Processo.WaitForExitAsync(limite.Token);
                folga.CancelAfter(FolgaDaSaida);
                try { await leitura; }
                catch (OperationCanceledException) when (!limite.IsCancellationRequested) { }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                venceu = true;
            }
        }
        finally
        {
            using var limpeza = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await contido.Contencao.EncerrarEConfirmarVaziaAsync(limpeza.Token);
            contido.Contencao.Dispose();
        }
        var codigo = venceu || !contido.Processo.HasExited ? (int?)null : contido.Processo.ExitCode;
        contido.Processo.Dispose();
        // O systemd encerra o scope no RuntimeMaxSec com SIGTERM: prazo, não resultado da etapa.
        return (codigo is 143 or 137 && fim.Decorrido >= prazo ? null : codigo, fim.Texto());
    }

    internal static IReadOnlyList<string> Argumentos(string estado, string raiz, string git, IReadOnlyList<MontagemDaValidacao> montagens,
        EtapaDaValidacao etapa, bool preparo) => Argumentos(estado, raiz, git, montagens, etapa, preparo, preparo);

    // comWorktree: o preparo da fonte por cima da worktree a monta só para leitura; o da árvore exata nem a vê.
    internal static IReadOnlyList<string> Argumentos(string estado, string raiz, string git, IReadOnlyList<MontagemDaValidacao> montagens,
        EtapaDaValidacao etapa, bool preparo, bool comWorktree)
    {
        var a = new List<string>
        {
            "--unshare-all", "--unshare-user", "--disable-userns", "--new-session", "--cap-drop", "ALL", "--ro-bind", "/usr", "/usr",
            "--symlink", "usr/bin", "/bin", "--symlink", "usr/sbin", "/sbin", "--symlink", "usr/lib", "/lib",
            "--symlink", "usr/lib64", "/lib64", "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp", "--dir", "/etc"
        };
        foreach (var caminho in new[] { "/etc/ssl", "/etc/ca-certificates", "/etc/dotnet", "/etc/alternatives", "/etc/ld.so.cache", "/etc/localtime" })
            a.AddRange(["--ro-bind-try", caminho, caminho]);
        foreach (var arquivo in new[] { "passwd", "group", "hosts", "nsswitch.conf" })
            a.AddRange(["--ro-bind", Path.Combine(estado, "etc", arquivo), "/etc/" + arquivo]);
        a.AddRange(["--bind", Path.Combine(estado, "home"), "/trabalho", "--ro-bind", git, "/repo.git"]);
        // As etapas do projeto não veem a worktree: só a fonte preparada.
        if (preparo && comWorktree) a.AddRange(["--ro-bind", raiz, "/worktree"]);
        foreach (var montagem in montagens) a.AddRange(["--ro-bind", montagem.Origem, montagem.Destino]);
        a.AddRange(["--remount-ro", "/", "--chdir", preparo ? "/trabalho" : Fonte, "--hostname", "validacao", "--"]);
        a.AddRange(etapa.Comando);
        return a;
    }

    internal static readonly IReadOnlyDictionary<string, string> Fixas = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["HOME"] = "/trabalho/home", ["USER"] = AmbienteDoSandbox.Usuario, ["LOGNAME"] = AmbienteDoSandbox.Usuario,
        ["PATH"] = "/usr/local/bin:/usr/bin:/bin", ["LANG"] = "C.UTF-8", ["TMPDIR"] = "/tmp", ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_TERMINAL_PROMPT"] = "0", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1",
        ["DOTNET_CLI_HOME"] = "/trabalho/home", ["MSBUILDDISABLENODEREUSE"] = "1"
    };

    private async Task<string> HashAtualAsync(WorktreePlanejada worktree, CancellationToken cancellationToken) =>
        (await worktrees.ResumirAlteracoesAsync(worktree, 0, cancellationToken)).Hash;

    private static ResultadoDaValidacaoDto Mudou(string hash) =>
        new(SituacaoDaValidacao.Indisponivel, hash, Motivo: "A worktree mudou durante a validação; o resultado não vale.");

    // Sem sequência de controle, e omitida inteira se parecer ter credencial.
    internal static string? Diagnostico(string saida)
    {
        var limpa = new string(saida.Where(c => c is '\n' or '\t' || !char.IsControl(c)).ToArray()).Trim();
        return limpa.Length == 0 ? null : ProtecaoDeSegredos.ContemSegredo(limpa) ? "(saída omitida: parece conter credencial)" : limpa;
    }

    [System.Runtime.InteropServices.DllImport("libc")] private static extern uint geteuid();
    [System.Runtime.InteropServices.DllImport("libc")] private static extern uint getegid();

    // Guarda só o fim do que a etapa escreveu nos dois canais, com memória limitada.
    private sealed class FimDaSaida(int limite)
    {
        private readonly StringBuilder texto = new();
        private readonly long inicio = Stopwatch.GetTimestamp();

        public TimeSpan Decorrido => Stopwatch.GetElapsedTime(inicio);

        public async Task LerAsync(StreamReader canal, CancellationToken cancellationToken)
        {
            var buffer = new char[4096];
            int lidos;
            while ((lidos = await canal.ReadAsync(buffer, cancellationToken)) > 0)
                lock (texto)
                {
                    texto.Append(buffer, 0, lidos);
                    if (texto.Length > limite * 2) texto.Remove(0, texto.Length - limite);
                }
        }

        public string Texto()
        {
            lock (texto) return texto.Length <= limite ? texto.ToString() : texto.ToString(texto.Length - limite, limite);
        }
    }
}
