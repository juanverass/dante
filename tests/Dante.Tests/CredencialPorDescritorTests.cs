using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;

namespace Dante.Tests;

// #513 (AD-170): o token de longa duração chega à sessão de escrita por descritor, sem nenhuma cópia em disco. Sem bubblewrap nem
// systemd: o pipe da entrega, o bootstrap real da AD-63 rodado pelo bash, os argumentos do bwrap e o lançador do sandbox com a
// contenção simulada. Só o segredo sintético; nenhum token real. A evidência com bwrap e systemd está em
// TokenDeLongaDuracaoNoSandboxRealTests (DANTE_TEST_OS_SANDBOX=1).
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class CredencialPorDescritorTests : IDisposable
{
    internal const string Segredo = "sk-ant-oat01-SINTETICO-513-nao-e-um-token";
    private static readonly TimeSpan Prazo = TimeSpan.FromSeconds(10);
    private readonly string raiz = Path.Combine(Path.GetTempPath(), "dcpd-" + Guid.NewGuid().ToString("N")[..8]);

    public CredencialPorDescritorTests() => Directory.CreateDirectory(raiz);

    public void Dispose() => EstadoDoSandbox.RemoverSemSeguirLinks(raiz);

    // ---- o pipe da entrega

    [LinuxFact]
    public void EntregaTemAsDuasPontasEmCloexecEEntregaOConteudoUmaVezComEof()
    {
        var conteudo = Encoding.UTF8.GetBytes("{\"x\":\"" + Segredo + "\"}");
        using var entrega = EntregaPorDescritor.Criar(conteudo);
        // Só a ponta de leitura sobrou no processo, em O_CLOEXEC: nenhum filho a herda. A de escrita já fechou.
        Assert.Single(DescritoresDoPipe(Environment.ProcessId, entrega.Alvo));
        Assert.True(Cloexec(entrega.DescritorDeLeitura));
        Assert.True(entrega.AbertaPor(Environment.ProcessId, entrega.DescritorDeLeitura));

        // Lido uma vez (o que o bwrap faz com --file), o pipe fica vazio: uma segunda leitura não devolve o conteúdo.
        Assert.Equal(conteudo, LerDoDescritor(entrega.DescritorDeLeitura));
        Assert.Empty(LerDoDescritor(entrega.DescritorDeLeitura));

        var descritor = entrega.DescritorDeLeitura;
        entrega.Dispose();
        Assert.False(entrega.AbertaPor(Environment.ProcessId, descritor));
    }

    [Fact]
    public void EntregaVaziaOuMaiorQueOLimiteEhRecusadaSemOConteudoNaMensagem()
    {
        Assert.Throws<AgentProcessStartException>(() => EntregaPorDescritor.Criar([]));
        var grande = Encoding.ASCII.GetBytes(Segredo + new string('x', EntregaPorDescritor.TamanhoMaximo));
        var recusa = Assert.Throws<AgentProcessStartException>(() => EntregaPorDescritor.Criar(grande));
        Assert.DoesNotContain(Segredo, recusa.Message);
    }

    // ---- o bootstrap real (bash), como o systemd-run o executa

    // O bootstrap abre o pipe como fd 5 pelo /proc do lançador e o alvo lê dali. O segredo nunca aparece no argv nem no ambiente do
    // bootstrap, e um processo lançado ao mesmo tempo pelo Worker (outro perfil, a validação, o servidor de ferramentas) não tem o pipe.
    [LinuxFact]
    public async Task BootstrapComEntregaPassaOConteudoSoPeloFd5()
    {
        var conteudo = Encoding.UTF8.GetBytes("{\"claudeAiOauth\":{\"accessToken\":\"" + Segredo + "\"}}");
        using var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar();
        using var entrega = EntregaPorDescritor.Criar(conteudo);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        using var bootstrap = Process.Start(Bootstrap(barreira, token, entrega, "/usr/bin/bash", "-c", "cat <&5"))!;
        Assert.Equal($"id:{bootstrap.Id}", await bootstrap.StandardOutput.ReadLineAsync().WaitAsync(Prazo));
        var limite = DateTime.UtcNow + Prazo;
        while (!barreira.AbertaPor(bootstrap.Id) || !entrega.AbertaPor(bootstrap.Id))
        {
            Assert.False(bootstrap.HasExited, "o bootstrap saiu antes de abrir a barreira e a entrega");
            Assert.True(DateTime.UtcNow < limite);
            await Task.Delay(10);
        }

        Assert.DoesNotContain(Segredo, Texto($"/proc/{bootstrap.Id}/cmdline"));
        Assert.DoesNotContain(Segredo, Texto($"/proc/{bootstrap.Id}/environ"));
        using (var outro = Process.Start(new ProcessStartInfo("/usr/bin/sleep", "5") { RedirectStandardOutput = true })!)
        {
            try
            {
                await Task.Delay(100);
                Assert.Empty(DescritoresDoPipe(outro.Id, entrega.Alvo));
            }
            finally
            {
                outro.Kill();
            }
        }

        barreira.Liberar(token);
        entrega.Dispose();
        var saida = await bootstrap.StandardOutput.ReadToEndAsync().WaitAsync(Prazo);
        await bootstrap.WaitForExitAsync().WaitAsync(Prazo);
        Assert.Equal(0, bootstrap.ExitCode);
        Assert.Equal(Encoding.UTF8.GetString(conteudo), saida);
    }

    // Sem entrega (leitura, revisão, validação, servidor de ferramentas), o bootstrap é o de sempre e o alvo não tem fd 5. Com entrega e
    // um descritor que não abre, o bootstrap sai sem executar o alvo.
    [LinuxFact]
    public async Task BootstrapSemEntregaNaoTemFd5EEntregaInacessivelNaoExecutaOAlvo()
    {
        Assert.DoesNotContain("fd/$5", ContencaoSystemd.ScriptDoBootstrap(true, true));
        var comEntrega = ContencaoSystemd.ScriptDoBootstrap(true, true, comEntrega: true);
        Assert.Contains("exec 5<\"/proc/$2/fd/$5\" || exit 96; ", comEntrega);
        Assert.Contains("$(exec 3<&- 5<&-; exec /usr/bin/sha256sum", comEntrega);
        Assert.EndsWith("shift 5; unset XDG_RUNTIME_DIR; unset DBUS_SESSION_BUS_ADDRESS; exec \"$@\"", comEntrega);

        using (var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar())
        {
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            using var bootstrap = Process.Start(Bootstrap(barreira, token, null, "/usr/bin/bash", "-c",
                "if [ -e /proc/self/fd/5 ]; then echo aberto; else echo fechado; fi"))!;
            Assert.Equal($"id:{bootstrap.Id}", await bootstrap.StandardOutput.ReadLineAsync().WaitAsync(Prazo));
            await EsperarAsync(() => barreira.AbertaPor(bootstrap.Id), bootstrap);
            barreira.Liberar(token);
            Assert.Equal("fechado\n", await bootstrap.StandardOutput.ReadToEndAsync().WaitAsync(Prazo));
        }

        var marcador = Path.Combine(raiz, "executou");
        using (var barreira = ContencaoSystemd.BarreiraDeLiberacao.Criar())
        using (var entrega = EntregaPorDescritor.Criar(Encoding.ASCII.GetBytes(Segredo)))
        {
            var inicio = Bootstrap(barreira, "0", entrega, "/usr/bin/bash", "-c", $"echo x > '{marcador}'");
            inicio.ArgumentList[7] = "987654";
            using var bootstrap = Process.Start(inicio)!;
            await bootstrap.StandardOutput.ReadToEndAsync().WaitAsync(Prazo);
            await bootstrap.WaitForExitAsync().WaitAsync(Prazo);
            // A saída própria do descritor não aberto, que a contenção distingue das demais (#513, AD-170).
            Assert.Equal(ContencaoSystemd.SaidaDaEntregaNaoAberta, bootstrap.ExitCode);
        }
        Assert.False(File.Exists(marcador));
    }

    // ---- argumentos do bubblewrap

    [Fact]
    public void EscritaComCredencialPorDescritorMontaTmpfsECopiaDoFd5DepoisDoHome()
    {
        var a = MontagemDoBubblewrap.Argumentos(Plano(ModoDoSandbox.Escrita, comCredencial: true), ["-p"]);
        var tmpfs = IndiceDe(a, "--tmpfs", AmbienteDoSandbox.DiretorioDaCredencialDoClaude);
        Assert.True(tmpfs > 1);
        Assert.Equal(["--perms", "0700"], a.Skip(tmpfs - 2).Take(2));
        var arquivo = IndiceDe(a, "--file", "5");
        Assert.Equal(["--perms", "0600", "--file", "5", AmbienteDoSandbox.DiretorioDaCredencialDoClaude + "/.credentials.json"],
            a.Skip(arquivo - 2).Take(5));
        Assert.True(tmpfs > IndiceDe(a, "--bind", "/e/id/home") && arquivo > tmpfs && arquivo < a.ToList().IndexOf("--remount-ro"));
        // O agente não herda o fd 5: o init o fecha antes do exec.
        Assert.StartsWith(MontagemDoBubblewrap.FechaADescritorDaCredencial, a[a.ToList().IndexOf("-c") + 1]);

        foreach (var modo in new[] { ModoDoSandbox.Leitura, ModoDoSandbox.LeituraIsolada })
            Assert.Throws<AgentProcessStartException>(() => MontagemDoBubblewrap.Argumentos(Plano(modo, comCredencial: true), []));
        // Sem a credencial por descritor, nada muda: nenhum --file nem tmpfs no diretório da configuração.
        var semCredencial = MontagemDoBubblewrap.Argumentos(Plano(ModoDoSandbox.Escrita, comCredencial: false), []);
        Assert.DoesNotContain("--file", semCredencial);
        Assert.DoesNotContain(AmbienteDoSandbox.DiretorioDaCredencialDoClaude, semCredencial);
        Assert.Equal(MontagemDoBubblewrap.InitSemRede, semCredencial[semCredencial.ToList().IndexOf("-c") + 1]);
    }

    [Fact]
    public void ReferenciaExigeODiretorioDeConfiguracaoDoTmpfs()
    {
        var perfil = OpcoesSandboxDeSo.PerfilDoClaude("/home/u") with { ReferenciaDoTokenDeLongaDuracao = "/home/u/ref.json" };
        perfil.Validar();
        (perfil with { Ambiente = new Dictionary<string, string>() }).Validar();
        Assert.Throws<ArgumentException>(() => (perfil with
        {
            Ambiente = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "/home/agente/outro" }
        }).Validar());
    }

    // ---- o lançador do sandbox, com a contenção simulada

    // Escrita com a referência: a contenção recebe o descritor com a credencial mínima do token e nada mais. Nenhum arquivo do estado
    // ou da worktree tem o segredo (nem o access token do host), e ele não aparece no argv nem no ambiente entregues ao systemd-run.
    [LinuxFact]
    public async Task EscritaRecebeOTokenSoPeloDescritorSemCopiaNoEstado()
    {
        var sessao = new Captura(raiz);
        var referencia = Referencia(DateTimeOffset.UtcNow.AddDays(300));
        var sandbox = Sandbox(Perfil(referencia), sessao.Iniciar);
        var falha = await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(Pedido(ModoDoSandbox.Escrita),
            new ProcessStartInfo(), CancellationToken.None));
        Assert.Equal("capturado", falha.Message);

        Assert.NotNull(sessao.Conteudo);
        var oauth = JsonNode.Parse(sessao.Conteudo!)!["claudeAiOauth"]!.AsObject();
        Assert.Equal(Segredo, oauth["accessToken"]!.GetValue<string>());
        Assert.Null(oauth["refreshToken"]);
        Assert.Equal(["accessToken", "expiresAt", "scopes"], oauth.Select(campo => campo.Key));
        // Só a própria referência do host tem o segredo: nenhuma cópia dele, e nenhuma do access token.
        Assert.Equal([referencia], sessao.ArquivosComSegredo);
        Assert.Empty(sessao.ArquivosComAccessToken);
        Assert.False(sessao.CredencialNoHome);
        Assert.DoesNotContain(sessao.Argumentos, argumento => argumento.Contains(Segredo, StringComparison.Ordinal));
        Assert.DoesNotContain(sessao.Ambiente.Values, valor => valor.Contains(Segredo, StringComparison.Ordinal));
        Assert.Contains(AmbienteDoSandbox.DiretorioDaCredencialDoClaude + "/.credentials.json", sessao.Argumentos);
        // A ponta do lançador fecha com o fim do lançamento, e o estado sai junto.
        Assert.False(sessao.Entrega!.AbertaPor(Environment.ProcessId, sessao.Entrega.DescritorDeLeitura));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(raiz, "e")));
        Assert.Equal([referencia], ArquivosCom(raiz, Segredo));
    }

    // Leitura (a revisão), leitura isolada e escrita sem a referência não recebem descritor: o access token do host vai ao HOME como na
    // AD-141, e o segredo não está em lugar nenhum que o sandbox monte.
    [LinuxTheory]
    [InlineData(ModoDoSandbox.Leitura, true)]
    [InlineData(ModoDoSandbox.LeituraIsolada, true)]
    [InlineData(ModoDoSandbox.Escrita, false)]
    public async Task OutrosPerfisNaoRecebemODescritor(ModoDoSandbox modo, bool comReferencia)
    {
        var sessao = new Captura(raiz);
        var referencia = Referencia(DateTimeOffset.UtcNow.AddDays(300));
        var sandbox = Sandbox(Perfil(comReferencia ? referencia : null), sessao.Iniciar);
        await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(Pedido(modo), new ProcessStartInfo(),
            CancellationToken.None));

        Assert.Null(sessao.Entrega);
        Assert.True(sessao.CredencialNoHome);
        Assert.DoesNotContain(sessao.ArquivosComSegredo, arquivo => arquivo != referencia);
        Assert.Contains(sessao.ArquivosComAccessToken, arquivo => arquivo.StartsWith(Path.Combine(raiz, "e"), StringComparison.Ordinal));
        Assert.DoesNotContain("--file", sessao.Argumentos);
        Assert.DoesNotContain(sessao.Argumentos, argumento => argumento.Contains(Segredo, StringComparison.Ordinal));
    }

    // Falha no preparo (referência que deixou de servir ou token que vence antes da sessão): nenhuma sessão abre, nada do estado é
    // criado, e nada cai no access token do host. O motivo é o seguro, sem o token.
    [LinuxTheory]
    [InlineData("ausente")]
    [InlineData("vencendo")]
    [InlineData("permissao")]
    public async Task FalhaNoPreparoNaoAbreSessaoNemCaiEmOutraEntrega(string caso)
    {
        var referencia = Referencia(caso == "vencendo" ? DateTimeOffset.UtcNow.AddMinutes(30) : DateTimeOffset.UtcNow.AddDays(300));
        if (caso == "ausente") File.Delete(referencia);
        if (caso == "permissao") File.SetUnixFileMode(referencia, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        var sessao = new Captura(raiz);
        var sandbox = Sandbox(Perfil(referencia), sessao.Iniciar);

        var falha = await Assert.ThrowsAsync<PreparoDaCredencialDoSandboxException>(() => sandbox.IniciarAsync(
            Pedido(ModoDoSandbox.Escrita), new ProcessStartInfo(), CancellationToken.None));
        Assert.StartsWith(PreparoDaCredencialDoSandboxException.Prefixo, falha.Message);
        Assert.Equal(PreparoDaCredencialDoSandboxException.Prefixo + falha.Motivo, falha.Message);
        Assert.Contains(caso switch
        {
            "ausente" => "arquivo ausente", "vencendo" => "vence em", _ => "permissão diferente de 0600"
        }, falha.Message);
        Assert.DoesNotContain(Segredo, falha.Message);
        Assert.False(sessao.Chamada);
        Assert.False(Directory.Exists(Path.Combine(raiz, "e")) && Directory.EnumerateFileSystemEntries(Path.Combine(raiz, "e")).Any());
        Assert.DoesNotContain(ArquivosCom(raiz, "acesso-513"), arquivo => arquivo != Path.Combine(raiz, "credencial.json"));

        // A tentativa seguinte refaz o preparo do zero: com a referência corrigida, a sessão recebe o descritor.
        File.Delete(referencia);
        Referencia(DateTimeOffset.UtcNow.AddDays(300), referencia);
        await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(Pedido(ModoDoSandbox.Escrita),
            new ProcessStartInfo(), CancellationToken.None));
        Assert.True(sessao.Chamada);
        Assert.Contains(Segredo, sessao.Conteudo);
    }

    // ---- a referência nunca é alcançável pelas montagens (#513, AD-170)

    // A referência original dentro do que o sandbox monta, pelos caminhos da evidência: na worktree (revisão e escrita), numa raiz
    // adicional, como link físico no cache do NuGet e como socket de um servidor de ferramentas. Nada é lançado, o estado sai, e o
    // perfil que usa a referência espera com o motivo; nenhum processo recebe o descritor.
    [LinuxTheory]
    [InlineData("worktree", ModoDoSandbox.Escrita)]
    [InlineData("worktree", ModoDoSandbox.Leitura)]
    [InlineData("raiz-adicional", ModoDoSandbox.Escrita)]
    [InlineData("link-fisico-no-cache", ModoDoSandbox.Escrita)]
    [InlineData("link-fisico-no-cache", ModoDoSandbox.Leitura)]
    [InlineData("socket-do-servidor", ModoDoSandbox.LeituraIsolada)]
    public async Task ReferenciaAlcancavelPelasMontagensNaoAbreSessao(string caso, ModoDoSandbox modo)
    {
        var trabalho = Directory.CreateDirectory(Path.Combine(raiz, "w")).FullName;
        var adicional = Directory.CreateDirectory(Path.Combine(raiz, "adicional")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(raiz, "nuget")).FullName;
        var referencia = Referencia(DateTimeOffset.UtcNow.AddDays(300), caso switch
        {
            "worktree" => Path.Combine(trabalho, "ref.json"),
            "raiz-adicional" => Path.Combine(adicional, "ref.json"),
            _ => null
        });
        if (caso == "link-fisico-no-cache") Assert.Equal(0, link(referencia, Path.Combine(cache, "pacote.json")));
        var sessao = new Captura(raiz);
        var sandbox = Sandbox(Perfil(referencia), sessao.Iniciar, cacheNuGet: cache);
        var pedido = Pedido(modo);
        if (caso == "raiz-adicional")
            pedido = pedido with { Sandbox = new PedidoDeSandboxDeSo(modo, [adicional]) };
        if (caso == "socket-do-servidor")
            pedido = pedido with
            {
                Sandbox = new PedidoDeSandboxDeSo(modo)
                {
                    Ferramentas = [new CanalDeFerramentaDoSandbox("dante_brain", new ServidorDeFerramentaDoSandbox("/usr/bin/cat", [])
                    {
                        Sockets = [new SocketDaSessao(referencia, "/tmp/brain")]
                    })]
                }
            };

        var falha = await Assert.ThrowsAsync<PreparoDaCredencialDoSandboxException>(() => sandbox.IniciarAsync(pedido,
            new ProcessStartInfo(), CancellationToken.None));
        Assert.Contains(caso == "link-fisico-no-cache" ? "tem outro nome (link físico)" : "é alcançável pela montagem", falha.Motivo);
        Assert.DoesNotContain(Segredo, falha.Message);
        Assert.False(sessao.Chamada);
        Assert.False(Directory.Exists(Path.Combine(raiz, "e")) && Directory.EnumerateFileSystemEntries(Path.Combine(raiz, "e")).Any());
    }

    // Referência configurada com barra final ou repetida: é o mesmo arquivo na leitura e na conferência. Dentro da worktree, nem a
    // escrita nem a leitura abrem sessão; fora dela, a escrita recebe o token pelo descritor e a leitura segue sem ele.
    [LinuxTheory]
    [InlineData("/", ModoDoSandbox.Escrita)]
    [InlineData("/", ModoDoSandbox.Leitura)]
    [InlineData("//", ModoDoSandbox.Escrita)]
    [InlineData("//", ModoDoSandbox.Leitura)]
    public async Task ReferenciaComBarraFinalEhOMesmoArquivoNaEscritaENaLeitura(string barra, ModoDoSandbox modo)
    {
        var trabalho = Directory.CreateDirectory(Path.Combine(raiz, "w")).FullName;
        var dentro = Referencia(DateTimeOffset.UtcNow.AddDays(300), Path.Combine(trabalho, "ref.json"));
        var sessao = new Captura(raiz);
        var falha = await Assert.ThrowsAsync<PreparoDaCredencialDoSandboxException>(() => Sandbox(Perfil(dentro + barra), sessao.Iniciar)
            .IniciarAsync(Pedido(modo), new ProcessStartInfo(), CancellationToken.None));
        Assert.Contains("é alcançável pela montagem " + trabalho, falha.Motivo);
        Assert.DoesNotContain(Segredo, falha.Message);
        Assert.False(sessao.Chamada);
        File.Delete(dentro);

        var fora = Referencia(DateTimeOffset.UtcNow.AddDays(300));
        sessao = new Captura(raiz);
        var capturada = await Assert.ThrowsAsync<AgentProcessStartException>(() => Sandbox(Perfil(fora + barra), sessao.Iniciar)
            .IniciarAsync(Pedido(modo), new ProcessStartInfo(), CancellationToken.None));
        Assert.Equal("capturado", capturada.Message);
        Assert.Equal([fora], sessao.ArquivosComSegredo);
        Assert.DoesNotContain(sessao.Argumentos, argumento => argumento.Contains(Segredo, StringComparison.Ordinal));
        if (modo == ModoDoSandbox.Escrita)
            Assert.Equal(Segredo, JsonNode.Parse(sessao.Conteudo!)!["claudeAiOauth"]!["accessToken"]!.GetValue<string>());
        else
            Assert.Null(sessao.Entrega);
    }

    // A referência do Claude alcançável pela sessão de outro provider: a sessão é recusada (não é espera da conta dele).
    [LinuxFact]
    public async Task ReferenciaDeOutroPerfilAlcancavelRecusaASessao()
    {
        var trabalho = Directory.CreateDirectory(Path.Combine(raiz, "w")).FullName;
        var referencia = Referencia(DateTimeOffset.UtcNow.AddDays(300), Path.Combine(trabalho, "ref.json"));
        var sessao = new Captura(raiz);
        var sandbox = Sandbox(Perfil(referencia), sessao.Iniciar, codex: new PerfilDeSandboxDoProvedor
        {
            NomeDoExecutavel = "codex", Limites = new LimitesDoSandbox(TimeSpan.FromHours(1), 1L << 30, 64)
        });
        var falha = await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(Pedido(ModoDoSandbox.Leitura) with
        {
            Agent = AgentKind.Codex
        }, new ProcessStartInfo(), CancellationToken.None));
        Assert.Contains("é alcançável pela montagem " + trabalho, falha.Message);
        Assert.False(sessao.Chamada);
    }

    // ---- o bootstrap que não abre o descritor

    // Só a saída própria do bootstrap com entrega é a falha do descritor; outra saída, ou a mesma sem entrega, é da contenção.
    [Theory]
    [InlineData(true, 96, true)]
    [InlineData(false, 96, false)]
    [InlineData(true, 97, false)]
    [InlineData(true, 98, false)]
    [InlineData(true, 99, false)]
    [InlineData(true, 137, false)]
    [InlineData(true, null, false)]
    public void SoASaidaDoDescritorNaoAbertoComEntregaEhFalhaDaEntrega(bool comEntrega, int? saida, bool esperado) =>
        Assert.Equal(esperado, ContencaoSystemd.EntregaNaoAberta(comEntrega, saida));

    // O descritor não chegou ao bootstrap: espera da conta com motivo seguro, nenhuma sessão, estado removido e a ponta do lançador
    // fechada. A tentativa seguinte prepara um pipe novo, do zero, com a credencial inteira.
    [LinuxFact]
    public async Task DescritorNaoAbertoPeloBootstrapViraEsperaENovaTentativaRefazOPreparo()
    {
        var referencia = Referencia(DateTimeOffset.UtcNow.AddDays(300));
        var entregas = new List<EntregaPorDescritor>();
        string? conteudo = null;
        var sandbox = Sandbox(Perfil(referencia), (inicio, identificador, propriedades, entrega, token) =>
        {
            entregas.Add(entrega!);
            if (entregas.Count == 1)
                throw new EntregaPorDescritorNaoAbertaException(new AgentProcessStartException("PID anunciado pelo bootstrap diverge."));
            conteudo = Encoding.UTF8.GetString(LerDoDescritor(entrega!.DescritorDeLeitura));
            throw new AgentProcessStartException("capturado");
        });

        var falha = await Assert.ThrowsAsync<PreparoDaCredencialDoSandboxException>(() => sandbox.IniciarAsync(
            Pedido(ModoDoSandbox.Escrita), new ProcessStartInfo(), CancellationToken.None));
        Assert.Equal("o descritor da credencial não chegou ao bootstrap da sessão", falha.Motivo);
        Assert.False(entregas[0].AbertaPor(Environment.ProcessId, entregas[0].DescritorDeLeitura));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(raiz, "e")));

        await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(Pedido(ModoDoSandbox.Escrita),
            new ProcessStartInfo(), CancellationToken.None));
        Assert.Equal(2, entregas.Count);
        Assert.NotSame(entregas[0], entregas[1]);
        Assert.Equal(Segredo, JsonNode.Parse(conteudo!)!["claudeAiOauth"]!["accessToken"]!.GetValue<string>());
    }

    // Outra falha da contenção, com ou sem entrega, continua recusa da sessão: não vira espera da conta.
    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutraFalhaDaContencaoNaoViraEspera(bool comReferencia)
    {
        var sandbox = Sandbox(Perfil(comReferencia ? Referencia(DateTimeOffset.UtcNow.AddDays(300)) : null),
            (inicio, identificador, propriedades, entrega, token) =>
                throw new AgentProcessStartException("Barreira ou cgroup do bootstrap mudou antes da liberação."));
        var falha = await Assert.ThrowsAsync<AgentProcessStartException>(() => sandbox.IniciarAsync(Pedido(ModoDoSandbox.Escrita),
            new ProcessStartInfo(), CancellationToken.None));
        Assert.Equal("Barreira ou cgroup do bootstrap mudou antes da liberação.", falha.Message);
    }

    // ---- apoio

    // Contenção falsa: confere, no instante em que o systemd-run seria chamado, o que o lançador entregou e o que existe em disco, lê
    // o descritor como o bwrap faria e recusa o lançamento.
    private sealed class Captura(string raiz)
    {
        public bool Chamada { get; private set; }
        public EntregaPorDescritor? Entrega { get; private set; }
        public string? Conteudo { get; private set; }
        public IReadOnlyList<string> Argumentos { get; private set; } = [];
        public IReadOnlyDictionary<string, string> Ambiente { get; private set; } = new Dictionary<string, string>();
        public IReadOnlyList<string> ArquivosComSegredo { get; private set; } = [];
        public IReadOnlyList<string> ArquivosComAccessToken { get; private set; } = [];
        public bool CredencialNoHome { get; private set; }

        public Task<ProcessoContido> Iniciar(ProcessStartInfo inicio, string identificador, IReadOnlyList<string> propriedades,
            EntregaPorDescritor? entrega, CancellationToken cancellationToken)
        {
            Chamada = true;
            Entrega = entrega;
            Argumentos = [inicio.FileName, .. inicio.ArgumentList];
            Ambiente = inicio.Environment.Where(par => par.Value is not null).ToDictionary(par => par.Key, par => par.Value!);
            ArquivosComSegredo = ArquivosCom(raiz, Segredo);
            ArquivosComAccessToken = ArquivosCom(raiz, "acesso-513").Where(arquivo => arquivo != Path.Combine(raiz, "credencial.json")).ToArray();
            CredencialNoHome = File.Exists(Path.Combine(raiz, "e", identificador, "home", ".claude", ".credentials.json"));
            if (entrega is not null) Conteudo = Encoding.UTF8.GetString(LerDoDescritor(entrega.DescritorDeLeitura));
            throw new AgentProcessStartException("capturado");
        }
    }

    private SandboxDeSo Sandbox(PerfilDeSandboxDoProvedor perfil, SandboxDeSo.IniciarContido iniciar, string? cacheNuGet = null,
        PerfilDeSandboxDoProvedor? codex = null)
    {
        var provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor> { [AgentKind.Claude] = perfil };
        if (codex is not null) provedores[AgentKind.Codex] = codex;
        return new(new OpcoesSandboxDeSo
        {
            RaizDoEstado = Path.Combine(raiz, "e"), Bubblewrap = "/usr/bin/env", Python = "/usr/bin/env", HomeDoHost = Path.Combine(raiz, "home"),
            CacheNuGet = cacheNuGet, Provedores = provedores
        }, new ResolvedorFixo("/usr/bin/true"), null, null, _ => Task.FromResult<IReadOnlyCollection<string>>([]), iniciarContido: iniciar);
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int link(string existente, string novo);

    private PerfilDeSandboxDoProvedor Perfil(string? referencia) => OpcoesSandboxDeSo.PerfilDoClaude(Path.Combine(raiz, "home")) with
    {
        Egress = [], OrigemDaCredencial = Credencial(), ReferenciaDoTokenDeLongaDuracao = referencia,
        Limites = new LimitesDoSandbox(TimeSpan.FromHours(1), 1L << 30, 64)
    };

    private AgentProcessRequest Pedido(ModoDoSandbox modo)
    {
        var trabalho = Path.Combine(raiz, "w");
        Directory.CreateDirectory(trabalho);
        return new AgentProcessRequest(AgentKind.Claude, trabalho, ["-p"], IsGeneral: modo == ModoDoSandbox.LeituraIsolada,
            Sandbox: new PedidoDeSandboxDeSo(modo));
    }

    private string Credencial()
    {
        var caminho = Path.Combine(raiz, "credencial.json");
        File.WriteAllText(caminho, new JsonObject
        {
            ["claudeAiOauth"] = new JsonObject
            {
                ["accessToken"] = "acesso-513", ["refreshToken"] = "refresh-513",
                ["expiresAt"] = DateTimeOffset.UtcNow.AddHours(8).ToUnixTimeMilliseconds(), ["scopes"] = new JsonArray("user:inference")
            }
        }.ToJsonString());
        return caminho;
    }

    private string Referencia(DateTimeOffset venceEm, string? caminho = null)
    {
        caminho ??= Path.Combine(raiz, "ref-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        File.WriteAllText(caminho, $"{{\"token\":\"{Segredo}\",\"venceEm\":\"{venceEm.UtcDateTime:yyyy-MM-ddTHH:mm:ss}Z\"}}");
        File.SetUnixFileMode(caminho, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return caminho;
    }

    private static PlanoDoSandbox Plano(ModoDoSandbox modo, bool comCredencial) => new("/h/versions/2.1.332", "claude", modo,
        modo == ModoDoSandbox.LeituraIsolada ? AmbienteDoSandbox.DiretorioIsolado : "/w/principal/E1", [], [], "/e/id", false, null, null,
        ComCredencialPorDescritor: comCredencial);

    private static int IndiceDe(IReadOnlyList<string> a, string opcao, string valor)
    {
        for (var i = 0; i + 1 < a.Count; i++)
            if (a[i] == opcao && a[i + 1] == valor) return i;
        return -1;
    }

    private static ProcessStartInfo Bootstrap(ContencaoSystemd.BarreiraDeLiberacao barreira, string token, EntregaPorDescritor? entrega,
        params string[] alvo)
    {
        var inicio = new ProcessStartInfo("/usr/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        inicio.Environment.Clear();
        inicio.Environment["PATH"] = "/usr/bin:/bin";
        foreach (var argumento in new[] { "-pc", ContencaoSystemd.ScriptDoBootstrap(false, false, entrega is not null), "dante-bootstrap", "id",
                     Environment.ProcessId.ToString(), barreira.DescritorDeLeitura.ToString(), ContencaoSystemd.ResumoDaLiberacao(token) })
            inicio.ArgumentList.Add(argumento);
        if (entrega is not null) inicio.ArgumentList.Add(entrega.DescritorDeLeitura.ToString());
        foreach (var argumento in alvo) inicio.ArgumentList.Add(argumento);
        return inicio;
    }

    private static async Task EsperarAsync(Func<bool> condicao, Process bootstrap)
    {
        var limite = DateTime.UtcNow + Prazo;
        while (!condicao())
        {
            Assert.False(bootstrap.HasExited);
            Assert.True(DateTime.UtcNow < limite);
            await Task.Delay(10);
        }
    }

    internal static byte[] LerDoDescritor(int descritor)
    {
        using var fluxo = new FileStream($"/proc/self/fd/{descritor}", FileMode.Open, FileAccess.Read);
        using var memoria = new MemoryStream();
        fluxo.CopyTo(memoria);
        return memoria.ToArray();
    }

    internal static IReadOnlyList<string> DescritoresDoPipe(int pid, string alvo) =>
        Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd").Where(fd =>
        {
            try { return new FileInfo(fd).LinkTarget == alvo; }
            catch (IOException) { return false; }
        }).ToArray();

    private static bool Cloexec(int descritor)
    {
        var flags = File.ReadLines($"/proc/self/fdinfo/{descritor}").Single(linha => linha.StartsWith("flags:", StringComparison.Ordinal));
        return (Convert.ToInt32(flags[6..].Trim(), 8) & 0x80000) != 0;
    }

    private static string Texto(string caminho) => Encoding.UTF8.GetString(File.ReadAllBytes(caminho)).Replace('\0', ' ');

    // Todo arquivo regular sob a raiz (sem seguir link) cujo conteúdo tem o texto.
    internal static IReadOnlyList<string> ArquivosCom(string raiz, string texto)
    {
        if (!Directory.Exists(raiz)) return [];
        var procurado = Encoding.UTF8.GetBytes(texto);
        var achados = new List<string>();
        var pendentes = new Stack<string>([raiz]);
        while (pendentes.Count > 0)
        {
            var diretorio = pendentes.Pop();
            IEnumerable<string> entradas;
            try { entradas = Directory.EnumerateFileSystemEntries(diretorio).ToArray(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entrada in entradas)
            {
                var info = new FileInfo(entrada);
                if (info.LinkTarget is not null) continue;
                if (info.Attributes.HasFlag(FileAttributes.Directory)) pendentes.Push(entrada);
                else if (info.Exists && Contem(entrada, procurado)) achados.Add(entrada);
            }
        }
        return achados;
    }

    internal static bool Contem(string arquivo, byte[] procurado)
    {
        try
        {
            using var fluxo = new FileStream(arquivo, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Options = FileOptions.None
            });
            if (!fluxo.CanSeek) return false;
            using var memoria = new MemoryStream();
            fluxo.CopyTo(memoria);
            return memoria.ToArray().AsSpan().IndexOf(procurado) >= 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
