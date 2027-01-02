using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Dante.Infrastructure.Agentes;

// Um escopo aleatório por lançamento, nunca o cgroup do Worker. systemd associa o bootstrap antes do exec.
// Estado = "barreira": o bootstrap está no scope, com o fd 3 apontando para o pipe de liberação deste lançamento
// (Barreira = "pipe:[inode]"), e ainda não executou a CLI.
internal sealed record DiagnosticoBootstrapLinux(int PidCliente, int PidBootstrap, int PidDoPidfd,
    DateTime InicioUtc, string Unidade, string Cgroup, string Estado, string Barreira = "", int DescritorDeEscrita = -1);

internal sealed class ContencaoSystemd(string unidade, string caminhoCgroup) : IContencaoDeAgente
{
    internal string CaminhoCgroup => caminhoCgroup;
    public string? Unidade => unidade;
    private const string Raiz = "/sys/fs/cgroup";

    // identificador: 32 hex que nomeiam a unidade (o sandbox do #341 usa o id do próprio estado, para a limpeza de órfãos
    // saber se a sessão ainda existe). propriedades: limites do scope, só no formato fixo de PropriedadeValida.
    internal static async Task<ProcessoContido> IniciarAsync(ProcessStartInfo agente, CancellationToken cancellationToken,
        Func<DiagnosticoBootstrapLinux, CancellationToken, Task>? antesDeLiberar = null, string? identificador = null,
        IReadOnlyList<string>? propriedades = null, Func<int, string[]>? lerCgroups = null, EntregaPorDescritor? entrega = null)
    {
        if (access(agente.FileName, 1) != 0)
            throw new AgentProcessStartException("Executável do agente inexistente ou sem permissão de execução.");
        if (!File.Exists(Raiz + "/cgroup.controllers"))
            throw new AgentProcessStartException("Contenção estrita exige cgroups v2 e systemd de usuário disponíveis.");
        identificador ??= Guid.NewGuid().ToString("N");
        if (!UnidadesDeContencaoSystemd.NomeValido("dante-agent-" + identificador + ".scope"))
            throw new AgentProcessStartException("Identificador da unidade de contenção inválido.");
        foreach (var propriedade in propriedades ?? [])
            if (!PropriedadeValida(propriedade))
                throw new AgentProcessStartException("Propriedade da unidade de contenção fora do formato permitido.");
        lerCgroups ??= static pid => File.ReadAllLines($"/proc/{pid}/cgroup");
        var unidade = $"dante-agent-{identificador}.scope";
        var identificadorHandshake = Guid.NewGuid().ToString("N");
        var tokenDeLiberacao = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        // O script é fixo. Executável e argumentos passam por "$@", nunca por interpolação shell.
        // A barreira (#381) é um pipe deste lançamento: o bootstrap abre a ponta de leitura e espera a liberação explícita
        // depois de confirmados cgroup + identidade. Não depende de SIGSTOP/SIGCONT nem do estado do processo, que sob
        // ptrace aparece como "t (tracing stop)" e nunca como "T".
        // Com entrega (#513, AD-170), o bootstrap abre também o pipe do conteúdo como fd 5, pelo mesmo caminho da barreira; o argv
        // leva só o número do descritor no lançador, nunca o conteúdo.
        var script = ScriptDoBootstrap(!agente.Environment.ContainsKey("XDG_RUNTIME_DIR"),
            !agente.Environment.ContainsKey("DBUS_SESSION_BUS_ADDRESS"), entrega is not null);
        var comando = new ProcessStartInfo("/usr/bin/systemd-run")
        {
            UseShellExecute = false, WorkingDirectory = agente.WorkingDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = agente.StandardInputEncoding,
            StandardOutputEncoding = agente.StandardOutputEncoding, StandardErrorEncoding = agente.StandardErrorEncoding
        };
        comando.Environment.Clear();
        foreach (var (nome, valor) in agente.Environment) comando.Environment[nome] = valor;
        AdicionarConexaoAoGerenciador(comando);
        foreach (var arg in new[] { "--user", "--scope", "--quiet", "--no-ask-password", "--expand-environment=no",
                     "--description=Agente DANTE isolado", "--unit=" + unidade,
                     "--property=KillMode=control-group", "--property=SendSIGKILL=yes",
                     "--property=TimeoutStopSec=3s" })
            comando.ArgumentList.Add(arg);
        foreach (var propriedade in propriedades ?? []) comando.ArgumentList.Add("--property=" + propriedade);
        using var barreira = BarreiraDeLiberacao.Criar();
        foreach (var arg in new[] { "--", "/usr/bin/bash", "-pc", script, "dante-bootstrap", identificadorHandshake,
                     Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     barreira.DescritorDeLeitura.ToString(System.Globalization.CultureInfo.InvariantCulture), ResumoDaLiberacao(tokenDeLiberacao) })
            comando.ArgumentList.Add(arg);
        if (entrega is not null)
            comando.ArgumentList.Add(entrega.DescritorDeLeitura.ToString(System.Globalization.CultureInfo.InvariantCulture));
        comando.ArgumentList.Add(agente.FileName);
        foreach (var arg in agente.ArgumentList) comando.ArgumentList.Add(arg);
        var processo = new Process { StartInfo = comando };
        ContencaoSystemd? contencao = null;
        var iniciado = false;
        var anunciado = false;
        var transferido = false;
        SafeFileHandle? pidfd = null;
        try
        {
            if (!processo.Start()) throw new AgentProcessStartException("Não foi possível iniciar o bootstrap contido.");
            iniciado = true;
            using var prazo = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            prazo.CancelAfter(TimeSpan.FromSeconds(5));
            // A primeira linha é exclusiva do bootstrap, antes de qualquer código da CLI. Não chega ao protocolo.
            var linhaHandshake = await processo.StandardOutput.ReadLineAsync(prazo.Token);
            var pidBootstrap = LerPidDoHandshake(linhaHandshake, identificadorHandshake);
            anunciado = true;
            // --scope usa exec. Igualdade é verificada por mensagem explícita, não presumida a partir de Start().
            // Outra implementação de systemd-run que crie PID distinto é recusada antes de liberar a CLI.
            if (pidBootstrap != processo.Id || processo.HasExited)
                throw new AgentProcessStartException("PID anunciado pelo bootstrap diverge do processo original do scope.");
            var inicioBootstrap = processo.StartTime;
            pidfd = new SafeFileHandle(pidfd_open(pidBootstrap, 0), ownsHandle: true);
            if (pidfd.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            var pidDoPidfd = int.Parse(File.ReadAllLines($"/proc/self/fdinfo/{pidfd.DangerousGetHandle().ToInt32()}")
                .Single(l => l.StartsWith("Pid:", StringComparison.Ordinal))[4..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            if (pidDoPidfd != pidBootstrap)
                throw new AgentProcessStartException("pidfd não corresponde ao bootstrap anunciado.");
            while (true)
            {
                prazo.Token.ThrowIfCancellationRequested();
                ValidarIdentidadeBootstrap(processo, pidBootstrap, inicioBootstrap);
                var cgroup = lerCgroups(pidBootstrap)
                    .SingleOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal))?[3..];
                // Na barreira: o fd 3 do bootstrap é o pipe deste lançamento (mesmo inode). Antes disso, ou com outro
                // alvo, segue esperando até o prazo; o bootstrap não tem como executar a CLI sem a liberação.
                // Com entrega, o fd 5 do bootstrap também precisa ser o pipe do conteúdo deste lançamento.
                var naBarreira = barreira.AbertaPor(pidBootstrap) && entrega?.AbertaPor(pidBootstrap) != false;
                if (naBarreira && cgroup is not null && cgroup.EndsWith("/" + unidade, StringComparison.Ordinal))
                {
                    var caminho = Path.GetFullPath(Raiz + cgroup);
                    if (!caminho.StartsWith(Raiz + "/", StringComparison.Ordinal))
                        throw new AgentProcessStartException("Caminho do cgroup inválido.");
                    contencao = new ContencaoSystemd(unidade, caminho);
                    if (contencao.EstaVazia()) throw new AgentProcessStartException("Bootstrap não está na contenção.");
                    var diagnostico = new DiagnosticoBootstrapLinux(processo.Id, pidBootstrap, pidDoPidfd,
                        inicioBootstrap.ToUniversalTime(), unidade, cgroup, "barreira", barreira.Alvo,
                        barreira.DescritorDeEscrita);
                    if (antesDeLiberar is not null) await antesDeLiberar(diagnostico, prazo.Token);
                    ValidarIdentidadeBootstrap(processo, pidBootstrap, inicioBootstrap);
                    if (!barreira.AbertaPor(pidBootstrap) || entrega?.AbertaPor(pidBootstrap) == false ||
                        !lerCgroups(pidBootstrap).Contains("0::" + cgroup))
                        throw new AgentProcessStartException("Barreira ou cgroup do bootstrap mudou antes da liberação.");
                    prazo.Token.ThrowIfCancellationRequested();
                    // Liberação explícita: só depois de todas as conferências. Fechar as duas pontas a seguir faz qualquer
                    // outra leitura ver EOF; a falha antes daqui fecha sem liberar (EOF no bootstrap, que sai sem exec).
                    barreira.Liberar(tokenDeLiberacao);
                    // O bootstrap já tem o pipe do conteúdo: a ponta do lançador fecha, e o conteúdo só sai pelo fd do bootstrap.
                    entrega?.Dispose();
                    var resultado = new ProcessoContido(processo, contencao, processo.StandardInput, processo.StandardOutput, processo.StandardError);
                    transferido = true;
                    return resultado;
                }
                await Task.Delay(20, prazo.Token);
            }
        }
        catch (Exception falha)
        {
            barreira.Dispose();
            entrega?.Dispose();
            var erroLimpeza = await LimpezaDaInicializacao.TentarAsync(falha,
                async token =>
                {
                    if (!iniciado || processo.HasExited) return;
                    if (pidfd is { IsInvalid: false })
                    {
                        var resultadoSinal = pidfd_send_signal(pidfd, 9, IntPtr.Zero, 0);
                        var erroSinal = resultadoSinal == 0 ? 0 : Marshal.GetLastPInvokeError();
                        if (resultadoSinal != 0 && !processo.HasExited)
                            throw new System.ComponentModel.Win32Exception(erroSinal,
                                "Falha ao sinalizar o bootstrap pela identidade original.");
                    }
                    else processo.Kill(); // Objeto original; nenhuma CLI foi liberada antes da identificação.
                    await processo.WaitForExitAsync(token);
                },
                async token =>
                {
                    if (iniciado) await PararUnidadeAsync(unidade, token);
                },
                async token =>
                {
                    if (!iniciado) return; // Process.Start falhou; nenhuma solicitação ao manager ocorreu.
                    // Stop pode ter resgatado uma falha anterior de sinal/espera; comprova também saída da raiz.
                    await ConfirmarUnidadeVaziaAsync(unidade, contencao, token);
                    await processo.WaitForExitAsync(token);
                });
            if (erroLimpeza is not null)
                throw new AgentProcessStartException("Inicialização/limpeza do scope " + unidade +
                    " falhou; consulte a falha original e as etapas de limpeza.",
                    erroLimpeza);
            if (falha is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException("Lançamento contido cancelado; raiz encerrada e contenção vazia confirmadas.", falha, cancellationToken);
            // O próprio bootstrap anunciado saiu porque não abriu o descritor da entrega (#513, AD-170), com o scope já confirmado
            // vazio: falha própria, que quem pediu a entrega trata. Qualquer outra saída ou falha segue como recusa da contenção.
            if (EntregaNaoAberta(entrega is not null, anunciado && processo.HasExited ? processo.ExitCode : null))
                throw new EntregaPorDescritorNaoAbertaException(falha);
            throw new AgentProcessStartException("Não foi possível estabelecer contenção systemd; lançamento recusado.", falha);
        }
        finally { barreira.Dispose(); pidfd?.Dispose(); if (!transferido) processo.Dispose(); }
    }

    // Limites aceitos do sandbox (#341): prazo, memória sem swap, número de tarefas e coleta da unidade que terminou em
    // falha (prazo ou OOM). Valores só numéricos ou fixos.
    internal static bool PropriedadeValida(string? propriedade) => propriedade is not null &&
        System.Text.RegularExpressions.Regex.IsMatch(propriedade, "^(RuntimeMaxSec=[0-9]{1,6}s|MemoryMax=[0-9]{1,15}|MemorySwapMax=0|TasksMax=[0-9]{1,6}|CollectMode=inactive-or-failed|OOMPolicy=continue)$");

    // Só o resumo é público no argv. A mensagem é revelada pelo lançador após validar o bootstrap.
    // Bash em modo privilegiado (-p) ignora BASH_ENV e funções exportadas, sem elevar privilégios.
    // Saída do bootstrap que não abriu o pipe da entrega como fd 5 (ScriptDoBootstrap). Nenhuma outra saída do bootstrap a usa, e
    // antes da liberação nenhum código do alvo roda.
    internal const int SaidaDaEntregaNaoAberta = 96;

    internal static bool EntregaNaoAberta(bool comEntrega, int? saidaDoBootstrap) =>
        comEntrega && saidaDoBootstrap == SaidaDaEntregaNaoAberta;

    internal static string ResumoDaLiberacao(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("liberar:" + token + "\n")));

    // Com entrega (#513, AD-170): o quinto argumento é o descritor do pipe do conteúdo no lançador, aberto como fd 5 logo depois da
    // barreira e mantido até o exec do alvo (o bwrap o lê com --file 5). A subshell do resumo não o herda.
    internal static string ScriptDoBootstrap(bool limparRuntime, bool limparBus, bool comEntrega = false) =>
        "printf '%s:%s\\n' \"$1\" \"$$\"; exec 3<\"/proc/$2/fd/$3\" || exit 97; " +
        (comEntrega ? "exec 5<\"/proc/$2/fd/$5\" || exit " + SaidaDaEntregaNaoAberta.ToString(System.Globalization.CultureInfo.InvariantCulture) + "; " : "") +
        "LC_ALL=C IFS= read -u 3 -r -d '' -n 73 -t 7 dante_liberacao || exit 98; " +
        "[ \"${#dante_liberacao}\" -eq 73 ] && [[ \"$dante_liberacao\" == $'liberar:'*$'\\n' ]] || exit 99; " +
        (comEntrega ? "dante_resumo=$(exec 3<&- 5<&-; exec /usr/bin/sha256sum" : "dante_resumo=$(exec 3<&-; exec /usr/bin/sha256sum") +
        " /proc/self/fd/4 4<<<${dante_liberacao%$'\n'}) || exit 99; " +
        "[ \"$dante_resumo\" = \"$4  /proc/self/fd/4\" ] || exit 99; " +
        "IFS= read -u 3 -r -d '' -n 1 -t 7 dante_extra; [ \"$?\" -eq 1 ] || exit 99; " +
        "exec 3<&-; unset dante_liberacao dante_resumo dante_extra; " + (comEntrega ? "shift 5; " : "shift 4; ") +
        (limparRuntime ? "unset XDG_RUNTIME_DIR; " : "") + (limparBus ? "unset DBUS_SESSION_BUS_ADDRESS; " : "") +
        "exec \"$@\"";

    internal static int LerPidDoHandshake(string? linha, string identificador)
    {
        var prefixo = identificador + ":";
        if (linha is null || !linha.StartsWith(prefixo, StringComparison.Ordinal) ||
            !int.TryParse(linha.AsSpan(prefixo.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            throw new AgentProcessStartException("Handshake do bootstrap ausente ou inválido; CLI não liberada.");
        return pid;
    }

    internal static void ValidarIdentidadeBootstrap(Process processo, int pidBootstrap, DateTime inicio)
    {
        if (processo.HasExited || ProcessTree.TryGetStartTime(pidBootstrap) != inicio)
            throw new AgentProcessStartException("Bootstrap encerrou ou sua identidade mudou antes da liberação.");
    }

    internal bool EstaVazia()
    {
        try
        {
            var linha = File.ReadAllLines(Path.Combine(caminhoCgroup, "cgroup.events"))
                .Single(l => l.StartsWith("populated ", StringComparison.Ordinal));
            return linha switch { "populated 0" => true, "populated 1" => false,
                _ => throw new IOException("Estado populated do cgroup inválido.") };
        }
        catch (IOException) when (FoiRemovido())
        {
            // Um cgroup removido pelo gerenciador só pode ter sido removido depois de ficar vazio.
            return true;
        }
    }

    private bool FoiRemovido()
    {
        try { _ = File.GetAttributes(caminhoCgroup); return false; }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Inclui ENODEV na leitura de cgroup.events aberto enquanto o manager remove o cgroup.
            // Não usa Directory.Exists: acesso negado/erro de I/O não pode parecer diretório ausente.
            _ = File.GetAttributes(Path.GetDirectoryName(caminhoCgroup)!);
            _ = File.GetAttributes(Raiz + "/cgroup.controllers");
            return true;
        }
    }

    public async Task EncerrarEConfirmarVaziaAsync(CancellationToken cancellationToken)
    {
        if (EstaVazia()) return;
        try { await ExecutarControleAsync(["stop", unidade], cancellationToken); }
        catch (IOException) when (EstaVazia()) { return; } // O último processo pode sair antes do pedido de stop.
        if (!EstaVazia()) throw new IOException("systemd concluiu a parada, mas o cgroup do agente ainda está ocupado.");
    }

    private static async Task PararUnidadeAsync(string unidade, CancellationToken token)
    {
        try { await ExecutarControleAsync(["stop", unidade], token); }
        catch (IOException erroStop)
        {
            // Unidade já removida não precisa de stop. Exige resposta positiva do manager, não erro genérico.
            string estado;
            try { estado = await ExecutarControleAsync(["show", unidade, "--property=LoadState", "--value"], token); }
            catch (Exception erroConsulta)
            {
                throw new AggregateException("Stop e consulta da unidade falharam.", erroStop, erroConsulta);
            }
            if (estado.Trim() != "not-found") throw;
        }
    }

    private static async Task ConfirmarUnidadeVaziaAsync(string unidade, ContencaoSystemd? contencao, CancellationToken token)
    {
        if (contencao is not null)
        {
            if (!contencao.EstaVazia()) throw new IOException("Scope " + unidade + " ainda populated após tentativa de stop.");
            return;
        }
        // Falhas anteriores ao handshake podem não ter capturado o caminho; consulta só a unidade exclusiva.
        var resposta = await ExecutarControleAsync(["show", unidade, "--property=LoadState", "--property=ActiveState", "--property=ControlGroup"], token);
        var campos = resposta.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('=', 2)).ToDictionary(p => p[0], p => p.Length == 2 ? p[1] : "");
        if (campos.GetValueOrDefault("LoadState") == "not-found") return;
        if (!campos.TryGetValue("ControlGroup", out var grupo)) throw new IOException("Manager não informou o cgroup da unidade.");
        if (grupo.Length == 0 && campos.GetValueOrDefault("ActiveState") is "inactive" or "failed") return;
        var caminho = Path.GetFullPath(Raiz + grupo);
        if (!grupo.EndsWith("/" + unidade, StringComparison.Ordinal) || !caminho.StartsWith(Raiz + "/", StringComparison.Ordinal))
            throw new IOException("Manager informou cgroup inesperado para a unidade exclusiva.");
        if (!new ContencaoSystemd(unidade, caminho).EstaVazia())
            throw new IOException("Scope " + unidade + " ainda populated após tentativa de stop.");
    }

    private static void AdicionarConexaoAoGerenciador(ProcessStartInfo comando)
    {
        // Só o bootstrap recebe a conexão ao gerenciador. Os valores acrescentados são removidos antes do exec.
        comando.Environment.TryAdd("XDG_RUNTIME_DIR", "/run/user/" + geteuid());
        comando.Environment.TryAdd("DBUS_SESSION_BUS_ADDRESS", "unix:path=" + comando.Environment["XDG_RUNTIME_DIR"] + "/bus");
    }

    internal static async Task<string> ExecutarControleAsync(string[] argumentos, CancellationToken token)
    {
        var start = new ProcessStartInfo("/usr/bin/systemctl")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        AdicionarConexaoAoGerenciador(start);
        start.ArgumentList.Add("--user");
        start.ArgumentList.Add("--no-ask-password");
        foreach (var arg in argumentos) start.ArgumentList.Add(arg);
        using var processo = Process.Start(start) ?? throw new IOException("Falha ao iniciar controle da contenção.");
        // Drenagem concorrente, sem publicar mensagens que possam conter dados do agente.
        var saida = processo.StandardOutput.ReadToEndAsync(token);
        var erro = processo.StandardError.ReadToEndAsync(token);
        try
        {
            await processo.WaitForExitAsync(token);
            await Task.WhenAll(saida, erro);
            if (processo.ExitCode != 0) throw new IOException("Controle da unidade de contenção falhou (código " + processo.ExitCode + ").");
            return await saida;
        }
        finally
        {
            if (!processo.HasExited) { processo.Kill(); await processo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)); }
        }
    }

    public void Dispose() { }

    // Pipe de liberação de um lançamento (#381). As duas pontas nascem com O_CLOEXEC: nenhum processo filho as herda,
    // nem de outro lançamento concorrente. O bootstrap alcança a ponta de leitura por /proc/<lançador>/fd/<n>; a de
    // escrita fica só no lançador, então a morte dele é EOF para o bootstrap.
    internal sealed class BarreiraDeLiberacao : IDisposable
    {
        private readonly SafeFileHandle leitura;
        private readonly SafeFileHandle escrita;
        internal int DescritorDeLeitura { get; }
        internal int DescritorDeEscrita { get; }
        internal string Alvo { get; }

        private BarreiraDeLiberacao(int leitura, int escrita)
        {
            this.leitura = new SafeFileHandle(leitura, ownsHandle: true);
            this.escrita = new SafeFileHandle(escrita, ownsHandle: true);
            DescritorDeLeitura = leitura;
            DescritorDeEscrita = escrita;
            try
            {
                Alvo = new FileInfo($"/proc/self/fd/{leitura}").LinkTarget
                       ?? throw new AgentProcessStartException("Pipe de liberação sem identidade.");
                if (!Alvo.StartsWith("pipe:[", StringComparison.Ordinal))
                    throw new AgentProcessStartException("Descritor de liberação não é um pipe.");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal static BarreiraDeLiberacao Criar()
        {
            var fds = new int[2];
            if (pipe2(fds, OCloexec | ONonblock) != 0)
                throw new AgentProcessStartException("Não foi possível criar o pipe de liberação do bootstrap.");
            return new BarreiraDeLiberacao(fds[0], fds[1]);
        }

        // O bootstrap abriu o pipe DESTE lançamento como fd 3 (o mesmo inode).
        internal bool AbertaPor(int pid)
        {
            try { return new FileInfo($"/proc/{pid}/fd/3").LinkTarget == Alvo; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal void Liberar(string token)
        {
            var linha = Encoding.ASCII.GetBytes("liberar:" + token + "\n");
            // Menor que PIPE_BUF: escrita atômica. O_NONBLOCK impede que um pipe cheio paralise o lançador.
            if (write(escrita, linha, linha.Length) != linha.Length)
                throw new AgentProcessStartException("Não foi possível liberar o bootstrap.");
            Dispose();
        }

        public void Dispose()
        {
            escrita.Dispose();
            leitura.Dispose();
        }

        private const int OCloexec = 0x80000;
        private const int ONonblock = 0x800;
        [DllImport("libc", SetLastError = true)] private static extern int pipe2(int[] fds, int flags);
        [DllImport("libc", SetLastError = true)] private static extern nint write(SafeFileHandle fd, byte[] buffer, nint count);
    }
    [DllImport("libc", SetLastError = true)] private static extern int pidfd_open(int pid, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int pidfd_send_signal(SafeFileHandle pidfd, int sig, IntPtr info, uint flags);
    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] private static extern int access(string path, int mode);
}
