using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Conectores;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Agentes;
using Dante.Infrastructure.Conectores;
using Dante.Infrastructure.Contextos;
using Dante.ProcessProbe;
using Microsoft.Extensions.Logging;

namespace Dante.Tests;

// #404 (AD-117): catálogo de servidores MCP externos declarado no host. Os servidores stdio são o Dante.ProcessProbe
// (modo mcp-conector) lançado de verdade; o lançador direto dos testes faz o papel do scope systemd com bubblewrap, que só
// roda no laboratório do sandbox de SO (DANTE_TEST_OS_SANDBOX=1). A credencial é um valor canário, nunca um token.
public sealed class ConectoresMcpTests : IDisposable
{
    private const string Canario = "canario404-credencial-do-conector";
    private const string VariavelDoHost = "CRED_HOST_404";
    private const string VariavelNoConector = "CONECTOR_TESTE_TOKEN"; // a que o probe lê (FakeMcpConector)
    private static readonly string ProbeAssembly = typeof(ProbeMarker).Assembly.Location;
    private static readonly string RuntimeConfig = Path.Combine(AppContext.BaseDirectory, "Dante.Tests.runtimeconfig.json");

    // Mesmo schema que o probe anuncia para buscar, com outra ordem de chaves e outro espaçamento.
    private const string SchemaDoBuscar = """{ "required": ["q"], "properties": { "q": { "type": "string" } }, "type": "object" }""";
    private const string SchemaDoEnviar = """{"type":"object","properties":{"para":{"type":"string"}}}""";

    private readonly DirectoryInfo pasta = Directory.CreateTempSubdirectory("dante-conectores-404-");
    private readonly CapturaDeLog log = new();
    private int lancamentos;
    private readonly ConcurrentQueue<ContencaoDireta> contencoes = new();

    public void Dispose() => pasta.Delete(recursive: true);

    [Fact]
    public async Task ConectorValidoListaEConfereAsFerramentasDeclaradas()
    {
        Escrever("busca", Stdio("busca", "normal"));

        var estado = Assert.Single((await Consultar()).Conectores);

        Assert.Equal(SituacaoDoConector.Disponivel, estado.Situacao);
        Assert.Null(estado.Motivo);
        Assert.Equal(TransporteDoConector.Stdio, estado.Transporte);
        Assert.Equal("secret://host/" + VariavelDoHost, estado.ReferenciaDaCredencial);
        Assert.True(estado.CredencialDefinida);
        Assert.Matches("^[0-9a-f]{64}$", estado.HashDoArquivo!);
        Assert.Equal(
            [
                ("buscar", ClasseDeRisco.Leitura, SituacaoDaFerramenta.Disponivel),
                ("enviar", ClasseDeRisco.EfeitoExterno, SituacaoDaFerramenta.Disponivel),
                ("ausente", ClasseDeRisco.Leitura, SituacaoDaFerramenta.AusenteNoServidor)
            ],
            estado.Ferramentas.Select(f => (f.Nome, f.Risco, f.Situacao)));
        Assert.Equal(1, estado.FerramentasNaoDeclaradas);
        Assert.Equal(["buscar", "enviar"], estado.FerramentasDisponiveis);
    }

    // O nome de ferramenta não declarada é texto do servidor: um servidor que anuncia a credencial como nome (válido no
    // alfabeto do MCP) numa resposta bem-sucedida não a faz chegar à consulta nem ao log; só a contagem aparece.
    [Fact]
    public async Task NomeDeFerramentaNaoDeclaradaNaoChegaAConsulta()
    {
        Escrever("busca", Stdio("busca", "nome-eco"));

        var estado = Assert.Single((await Consultar()).Conectores);

        Assert.Equal(SituacaoDoConector.Disponivel, estado.Situacao);
        Assert.Equal(1, estado.FerramentasNaoDeclaradas);
        Assert.Equal(["buscar", "enviar", "ausente"], estado.Ferramentas.Select(f => f.Nome));
        Assert.Equal(["buscar", "enviar"], estado.FerramentasDisponiveis);
        SemCredencial([estado]);
    }

    // Uma variável de nome permitido cujo valor é cópia de uma credencial reservada do Worker (aqui, o token do Telegram)
    // recusa o conector antes de qualquer lançamento ou envio, nos dois transportes.
    [Fact]
    public async Task CredencialComValorReservadoDoWorkerRecusaSemContato()
    {
        Escrever("busca", Stdio("busca", "normal"));
        Escrever("remoto", Http("remoto"));
        var servidor = new ServidorHttp("application/json");
        var host = new Dictionary<string, string?> { ["TELEGRAM_BOT_TOKEN"] = Canario };
        var cliente = new ClienteMcpDosConectores(new HttpClient(servidor), LancarDireto, nome => nome == VariavelDoHost
            ? "prefixo-" + Canario : null, log, () => host);

        var estados = (await new ConectoresAppService(Catalogo(), cliente).ConsultarAsync()).Conectores;

        Assert.Equal(2, estados.Count);
        Assert.All(estados, e => Assert.Contains("credencial reservada do Worker; nada foi contatado", Indisponivel(e)));
        Assert.Equal(0, lancamentos);
        Assert.Empty(servidor.Metodos);
        SemCredencial(estados);
    }

    // Uma contenção que não confirma o scope vazio depois de um tools/list bem-sucedido descarta o resultado.
    [Fact]
    public async Task LimpezaNaoConfirmadaDescartaAListagem()
    {
        Escrever("busca", Stdio("busca", "normal"));
        var cliente = new ClienteMcpDosConectores(new HttpClient(), (i, l, t) => LancarDireto(i, l, t, falharNaLimpeza: true),
            Ler, log);

        var estado = Assert.Single((await new ConectoresAppService(Catalogo(), cliente).ConsultarAsync()).Conectores);

        Assert.Contains("confirmar o encerramento do processo do conector", Indisponivel(estado));
        Assert.Null(estado.FerramentasNaoDeclaradas);
        Assert.Equal(1, lancamentos);
        SemCredencial([estado]);
    }

    // Valor que não cabe no cabeçalho Authorization (quebra de linha) recusa só aquele conector, sem envio e sem exceção
    // escapando da consulta: o conector seguinte continua sendo consultado.
    [Fact]
    public async Task CredencialHttpInvalidaRecusaSoAqueleConector()
    {
        Escrever("invalida", Http("invalida", "CRED_INVALIDA_404"));
        Escrever("valida", Http("valida"));
        var invalida = new ServidorHttp("application/json");
        var valida = new ServidorHttp("application/json");
        var http = new HttpClient(new Roteador(new() { ["invalida"] = invalida, ["valida"] = valida }));
        var cliente = new ClienteMcpDosConectores(http, LancarDireto,
            nome => nome == "CRED_INVALIDA_404" ? Canario + "\r\nX-Injetado: 1" : Ler(nome), log);

        var estados = (await new ConectoresAppService(Catalogo(), cliente).ConsultarAsync()).Conectores.ToDictionary(e => e.Id);

        Assert.Equal("O valor da credencial do conector tem caracteres inválidos; nada foi contatado.",
            Indisponivel(estados["invalida"]));
        Assert.Empty(invalida.Metodos);
        Assert.Equal(SituacaoDoConector.Disponivel, estados["valida"].Situacao);
        Assert.Equal(["buscar", "enviar"], estados["valida"].FerramentasDisponiveis);
        SemCredencial(estados.Values);
    }

    // Ferramenta com "name" ou "inputSchema" repetido, a primeira ocorrência divergente e a última igual à declarada: a
    // resposta é ambígua e recusada inteira. A ferramenta nunca fica disponível, e o conector vizinho segue.
    [Theory]
    [InlineData("nome-duplo")]
    [InlineData("schema-duplo")]
    public async Task CampoRepetidoNaListagemNuncaDeixaAFerramentaDisponivel(string modo)
    {
        Escrever("a-normal", Stdio("a-normal", "normal"));
        Escrever("duplo", Stdio("duplo", modo));

        var estados = (await Consultar()).Conectores.ToDictionary(e => e.Id);

        Assert.Equal("O conector respondeu fora do protocolo MCP.", Indisponivel(estados["duplo"]));
        Assert.DoesNotContain(estados["duplo"].Ferramentas, f => f.Situacao == SituacaoDaFerramenta.Disponivel);
        Assert.Equal(["buscar", "enviar"], estados["a-normal"].FerramentasDisponiveis);
    }

    [Fact]
    public async Task SchemaMudadoDesligaSoAFerramentaQueMudou()
    {
        Escrever("busca", Stdio("busca", "schema-mudado"));

        var estado = Assert.Single((await Consultar()).Conectores);

        Assert.Equal(SituacaoDoConector.Disponivel, estado.Situacao);
        Assert.Equal(SituacaoDaFerramenta.SchemaDivergente, Assert.Single(estado.Ferramentas, f => f.Nome == "buscar").Situacao);
        Assert.Equal(["enviar"], estado.FerramentasDisponiveis);
    }

    // Servidor que trava, devolve dado enorme, cai ou ecoa a credencial: cada um fica indisponível com o próprio motivo,
    // dentro do próprio prazo, e não afeta o conector saudável nem o arquivo inválido ao lado.
    [Fact]
    public async Task FalhaDeUmServidorNaoAfetaOsDemaisNemOWorker()
    {
        Escrever("a-normal", Stdio("a-normal", "normal"));
        Escrever("trava", Stdio("trava", "trava", prazo: 2));
        Escrever("enorme", Stdio("enorme", "enorme"));
        Escrever("cai", Stdio("cai", "cai"));
        Escrever("eco", Stdio("eco", "eco"));
        Escrever("quebrado", "{ isto não é json");

        var inicio = Stopwatch.GetTimestamp();
        var estados = (await Consultar()).Conectores.ToDictionary(e => e.Id);

        Assert.True(Stopwatch.GetElapsedTime(inicio) < TimeSpan.FromSeconds(60));
        Assert.Equal(SituacaoDoConector.Disponivel, estados["a-normal"].Situacao);
        Assert.Equal(["buscar", "enviar"], estados["a-normal"].FerramentasDisponiveis);
        Assert.Equal(SituacaoDoConector.Desabilitado, estados["quebrado"].Situacao);
        Assert.Contains("JSON", estados["quebrado"].Motivo);
        Assert.Contains("não respondeu em 2 s", Indisponivel(estados["trava"]));
        Assert.Contains("passou de 64 KiB", Indisponivel(estados["enorme"]));
        Assert.Contains("encerrou a conversa", Indisponivel(estados["cai"]));
        Assert.Equal("O conector recusou tools/list.", Indisponivel(estados["eco"]));
        Assert.Equal(5, lancamentos);
        Assert.Equal(4, log.Linhas.Count);
        SemCredencial(estados.Values);
    }

    // O processo do conector recebe só PATH, HOME, TMPDIR, LANG e a credencial dele, na variável declarada; o argv é o do
    // arquivo, sem a credencial.
    [Fact]
    public async Task ProcessoDoConectorNaoHerdaOAmbienteDoWorker()
    {
        var despejo = Path.Combine(pasta.FullName, "ambiente.txt");
        Escrever("ambiente", Stdio("ambiente", "ambiente", extra: despejo));

        var estado = Assert.Single((await Consultar()).Conectores);

        Assert.Equal(SituacaoDoConector.Disponivel, estado.Situacao);
        var linhas = File.ReadAllLines(despejo);
        var ambiente = linhas.Where(l => l.StartsWith("ENV:", StringComparison.Ordinal)).Select(l => l[4..])
            .ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
        Assert.Equal([VariavelNoConector, "HOME", "LANG", "PATH", "TMPDIR"], ambiente.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Canario, ambiente[VariavelNoConector]);
        Assert.Equal(ClienteMcpDosConectores.PathFixo, ambiente["PATH"]);
        Assert.Equal(ClienteMcpDosConectores.LangFixo, ambiente["LANG"]);
        Assert.False(Directory.Exists(ambiente["HOME"]), "O diretório temporário do conector é removido ao fim.");
        Assert.DoesNotContain(linhas.Where(l => l.StartsWith("ARG=", StringComparison.Ordinal)), l => l.Contains(Canario));
        // Nenhum valor do ambiente do Worker chega ao conector. PATH e LANG são constantes do cliente, conferidas acima,
        // e podem coincidir com o ambiente de quem roda a suíte sem que nada tenha sido herdado.
        var fixos = new HashSet<string>([ClienteMcpDosConectores.PathFixo, ClienteMcpDosConectores.LangFixo]);
        var doWorker = Environment.GetEnvironmentVariables().Values.OfType<string>()
            .Where(v => v.Length >= 8 && !fixos.Contains(v)).ToHashSet();
        Assert.DoesNotContain(ambiente.Values, doWorker.Contains);
    }

    [Fact]
    public async Task CredencialAusenteNoHostRecusaSemContatarOConector()
    {
        Escrever("busca", Stdio("busca", "normal"));

        var estado = Assert.Single((await Consultar(lerVariavel: _ => null)).Conectores);

        Assert.Equal(SituacaoDoConector.Indisponivel, estado.Situacao);
        Assert.False(estado.CredencialDefinida);
        Assert.Contains("não está definida no host", estado.Motivo);
        Assert.Empty(estado.FerramentasDisponiveis);
        Assert.Equal(0, lancamentos);
    }

    // Sem contenção estrita não existe lançamento alternativo: o conector stdio fica indisponível.
    [Fact]
    public async Task SemContencaoEstritaOConectorStdioNaoExecuta()
    {
        Escrever("busca", Stdio("busca", "normal"));
        var definicao = Assert.Single(Catalogo().Ler().Arquivos).Definicao!;
        var inicio = new ProcessStartInfo(DotnetHost()) { WorkingDirectory = pasta.FullName };
        var semContencao = new LancamentoContidoDeConectores(pasta.FullName, HomeDoHost, contencaoEstrita: false);
        await Assert.ThrowsAsync<AgentProcessStartException>(() => semContencao.IniciarAsync(inicio, definicao, CancellationToken.None));

        var cliente = new ClienteMcpDosConectores(new HttpClient(), semContencao.IniciarAsync, Ler);
        var estado = Assert.Single((await new ConectoresAppService(Catalogo(), cliente).ConsultarAsync()).Conectores);

        Assert.Equal(SituacaoDoConector.Indisponivel, estado.Situacao);
        Assert.Contains("contenção", estado.Motivo);
    }

    // #513 (AD-170): o conector stdio nunca monta a referência do token de longa duração. A conferência roda sobre os argumentos
    // efetivos do bwrap e recusa antes de executar, qualquer que seja a rota: a referência como o próprio arquivo montado (o
    // executável), um diretório de leitura que a contém e um diretório de leitura com um link físico dela. O catálogo e o
    // temporário ficam fora dessas rotas, para que a recusa venha da referência e não de outra regra do lançamento.
    [LinuxFact]
    public async Task ConectorQueMontariaAReferenciaDoTokenNaoExecuta()
    {
        var raiz = Directory.CreateTempSubdirectory("dante-conectores-513-");
        try
        {
            var catalogo = Directory.CreateDirectory(Path.Combine(raiz.FullName, "catalogo")).FullName;
            var temporario = Directory.CreateDirectory(Path.Combine(raiz.FullName, "tmp")).FullName;
            var comReferencia = Directory.CreateDirectory(Path.Combine(raiz.FullName, "leitura-com-referencia")).FullName;
            var comLink = Directory.CreateDirectory(Path.Combine(raiz.FullName, "leitura-com-link")).FullName;
            var referencia = Path.Combine(comReferencia, "token");
            File.WriteAllText(referencia, "segredo-sintetico-513");
            File.SetUnixFileMode(referencia, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var servidor = Path.Combine(raiz.FullName, "servidor");
            File.WriteAllText(servidor, "");

            var lancamento = new LancamentoContidoDeConectores(catalogo, HomeDoHost, bubblewrap: "/usr/bin/env",
                contencaoEstrita: true, referenciasProtegidas: [referencia]);
            async Task Recusa(DefinicaoDeConector definicao)
            {
                var inicio = new ProcessStartInfo(definicao.Executavel!) { WorkingDirectory = temporario };
                var falha = await Assert.ThrowsAsync<FalhaNoConectorException>(
                    () => lancamento.IniciarAsync(inicio, definicao, CancellationToken.None));
                Assert.Contains("referência do token de longa duração", falha.Message);
                Assert.Contains("nada foi executado", falha.Message);
                Assert.DoesNotContain("segredo-sintetico-513", falha.Message);
            }

            await Recusa(Definicao(referencia, null));
            await Recusa(Definicao(servidor, comReferencia));
            Assert.Equal(0, CriarLinkFisico(referencia, Path.Combine(comLink, "copia")));
            await Recusa(Definicao(servidor, comLink));
        }
        finally
        {
            raiz.Delete(recursive: true);
        }
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int CriarLinkFisico(string existente, string novo);

    // Com a contenção, mas sem o sandbox de SO (bubblewrap ausente), também não existe lançamento: o processo do conector
    // teria a visão de arquivos do Worker. Nada é executado, e o motivo diz o que falta.
    [Fact]
    public async Task SemSandboxDeSoOConectorStdioNaoExecuta()
    {
        Escrever("busca", Stdio("busca", "normal"));
        var semSandbox = new LancamentoContidoDeConectores(pasta.FullName, HomeDoHost,
            bubblewrap: Path.Combine(pasta.FullName, "sem-bwrap"), contencaoEstrita: true);
        var cliente = new ClienteMcpDosConectores(new HttpClient(), (i, c, t) =>
        {
            Interlocked.Increment(ref lancamentos);
            return semSandbox.IniciarAsync(i, c, t);
        }, Ler, log);

        var estado = Assert.Single((await new ConectoresAppService(Catalogo(), cliente).ConsultarAsync()).Conectores);

        Assert.Contains("sandbox de SO (bubblewrap)", Indisponivel(estado));
        Assert.Contains("nada foi executado", estado.Motivo);
        Assert.Equal(1, lancamentos);
        SemCredencial([estado]);
    }

    // O bubblewrap recebe só caminhos: todos os namespaces, sem rede e sem capacidades; /usr, o temporário, a leitura
    // declarada e o executável. Nem /home, nem o catálogo, nem a credencial aparecem no argv.
    [Fact]
    public void ArgumentosDoSandboxIsolamOProcessoDoConector()
    {
        var leitura = Directory.CreateDirectory(Path.Combine(pasta.FullName, "leitura")).FullName;
        var catalogo = Directory.CreateDirectory(Path.Combine(pasta.FullName, "catalogo")).FullName;
        var temporario = Directory.CreateDirectory(Path.Combine(pasta.FullName, "tmp")).FullName;
        var executavel = Path.Combine(pasta.FullName, "servidor");
        File.WriteAllText(executavel, "");
        var inicio = new ProcessStartInfo(executavel) { WorkingDirectory = temporario };
        inicio.ArgumentList.Add("--stdio");
        inicio.Environment[VariavelNoConector] = Canario;

        var argumentos = LancamentoContidoDeConectores.Argumentos(inicio, Definicao(executavel, leitura), catalogo, HomeDoHost);

        Assert.Equal(["--unshare-all", "--unshare-user", "--disable-userns", "--new-session", "--cap-drop", "ALL"], argumentos.Take(6));
        Assert.DoesNotContain("--share-net", argumentos);
        Assert.Equal(["--", executavel, "--stdio"], argumentos.TakeLast(3));
        Assert.Contains(("--ro-bind", leitura, leitura), Triplas(argumentos));
        Assert.Contains(("--ro-bind", executavel, executavel), Triplas(argumentos));
        Assert.Contains(("--bind", temporario, temporario), Triplas(argumentos));
        Assert.Contains(("--remount-ro", "/", "--chdir"), Triplas(argumentos));
        // Graváveis: só o temporário (o /tmp é tmpfs do próprio sandbox).
        Assert.Single(argumentos, "--bind");
        Assert.DoesNotContain(argumentos, a => a == HomeDoHost || a == catalogo || a.Contains(Canario, StringComparison.Ordinal));

        static IEnumerable<(string, string, string)> Triplas(IReadOnlyList<string> a) =>
            a.Select((x, i) => i + 2 < a.Count ? (x, a[i + 1], a[i + 2]) : (x, "", ""));
    }

    // Leitura que exporia arquivos do Worker é recusada antes de lançar: a home ou um ancestral, diretório de sistema, o
    // estado do D.A.N.T.E., o catálogo, algo com link no caminho, inexistente; o executável também não passa por link.
    [Fact]
    public void LeituraOuExecutavelQueExporiaArquivosDoWorkerRecusaOLancamento()
    {
        var catalogo = Directory.CreateDirectory(Path.Combine(pasta.FullName, "catalogo")).FullName;
        var temporario = Directory.CreateDirectory(Path.Combine(pasta.FullName, "tmp")).FullName;
        var real = Directory.CreateDirectory(Path.Combine(pasta.FullName, "real")).FullName;
        var link = Path.Combine(pasta.FullName, "link");
        Directory.CreateSymbolicLink(link, real);
        var executavel = Path.Combine(real, "servidor");
        File.WriteAllText(executavel, "");
        var inicio = new ProcessStartInfo(executavel) { WorkingDirectory = temporario };
        var home = Path.GetDirectoryName(pasta.FullName)!; // a pasta do teste faz o papel de algo dentro da home

        foreach (var (leitura, exe) in new (string?, string)[]
                 {
                     (home, executavel), ("/etc", executavel), ("/home", executavel), (catalogo, executavel),
                     (Path.Combine(catalogo, "x"), executavel), (link, executavel), (Path.Combine(pasta.FullName, "nao-existe"), executavel),
                     (temporario, executavel), (null, Path.Combine(link, "servidor")), (null, Path.Combine(catalogo, "servidor"))
                 })
        {
            if (leitura == Path.Combine(catalogo, "x")) Directory.CreateDirectory(leitura);
            if (exe == Path.Combine(catalogo, "servidor")) File.WriteAllText(exe, "");
            var falha = Assert.Throws<FalhaNoConectorException>(() => LancamentoContidoDeConectores.Argumentos(inicio,
                Definicao(exe, leitura), catalogo, home));
            Assert.EndsWith("nada foi executado.", falha.Message);
            Assert.DoesNotContain(pasta.FullName, falha.Message);
        }
        var estado = Directory.CreateDirectory(Path.Combine(pasta.FullName, ".dante", "sandbox")).FullName;
        Assert.Throws<FalhaNoConectorException>(() =>
            LancamentoContidoDeConectores.Argumentos(inicio, Definicao(executavel, estado), catalogo, pasta.FullName));
        Assert.Throws<FalhaNoConectorException>(() =>
            LancamentoContidoDeConectores.Argumentos(inicio, Definicao(executavel, Path.GetDirectoryName(estado)), catalogo, pasta.FullName));
        // As worktrees do D.A.N.T.E. podem ser lidas (é onde o servidor de teste vive no laboratório).
        var worktree = Directory.CreateDirectory(Path.Combine(pasta.FullName, ".dante", "worktrees", "w")).FullName;
        Assert.Contains(worktree, LancamentoContidoDeConectores.Argumentos(inicio, Definicao(executavel, worktree), catalogo, pasta.FullName));
    }

    // Subárvore do procfs (ou de /sys e /dev) do host nunca é montada: /proc/<pid do Worker> não passa por link e exporia
    // o environ dele. Recusado antes de lançar, como leitura e pelo caminho do executável.
    [Fact]
    public void SubarvoreDoProcfsDoHostRecusaOLancamento()
    {
        var catalogo = Directory.CreateDirectory(Path.Combine(pasta.FullName, "catalogo")).FullName;
        var temporario = Directory.CreateDirectory(Path.Combine(pasta.FullName, "tmp")).FullName;
        var executavel = Path.Combine(pasta.FullName, "servidor");
        File.WriteAllText(executavel, "");
        var inicio = new ProcessStartInfo(executavel) { WorkingDirectory = temporario };
        var processo = "/proc/" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

        foreach (var (leitura, exe) in new (string?, string)[]
                 {
                     (processo, executavel), (processo + "/fd", executavel), ("/sys/kernel", executavel), ("/dev/shm", executavel),
                     (null, processo + "/environ"), (null, processo + "/cmdline")
                 })
        {
            if (leitura is not null && !Directory.Exists(leitura)) continue;
            var falha = Assert.Throws<FalhaNoConectorException>(() => LancamentoContidoDeConectores.Argumentos(inicio,
                Definicao(exe, leitura), catalogo, HomeDoHost));
            Assert.EndsWith("nada foi executado.", falha.Message);
            Assert.DoesNotContain(processo, falha.Message);
        }
    }

    // Pelo caminho real (scope systemd + bubblewrap): o servidor de teste tenta ler um arquivo privado do Worker na home e o
    // próprio arquivo do catálogo. Lançado direto, ele os lê (e sai sem responder); no sandbox, não os encontra e o
    // conector fica disponível.
    [SandboxDeSoFact]
    public async Task NoSandboxOConectorNaoLeArquivosPrivadosDoWorker()
    {
        var privado = Directory.CreateDirectory(Path.Combine(HomeDoHost, ".dante-teste-404-" + Guid.NewGuid().ToString("N")));
        try
        {
            File.SetUnixFileMode(privado.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var segredo = Path.Combine(privado.FullName, "credencial-do-worker");
            File.WriteAllText(segredo, Canario);
            File.SetUnixFileMode(segredo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Escrever("sonda", Stdio("sonda", "sondar", extra: segredo, outros: [Path.Combine(pasta.FullName, "sonda.json")]));

            Assert.Contains("encerrou a conversa", Indisponivel(Assert.Single((await Consultar()).Conectores)));

            var real = new LancamentoContidoDeConectores(pasta.FullName, HomeDoHost);
            var cliente = new ClienteMcpDosConectores(new HttpClient(), real.IniciarAsync, Ler, log);
            var estado = Assert.Single((await new ConectoresAppService(Catalogo(), cliente).ConsultarAsync()).Conectores);

            Assert.True(estado.Situacao == SituacaoDoConector.Disponivel, estado.Motivo);
            Assert.Equal(["buscar", "enviar"], estado.FerramentasDisponiveis);
            SemCredencial([estado]);
        }
        finally
        {
            privado.Delete(recursive: true);
        }
    }

    [Fact]
    public void PropriedadesDoScopeSeguemOsLimitesDoArquivo()
    {
        var propriedades = LancamentoContidoDeConectores.Propriedades(new LimitesDoConector(20, 64, 128, 16));

        Assert.Equal(["RuntimeMaxSec=30s", "MemoryMax=134217728", "MemorySwapMax=0", "TasksMax=16", "CollectMode=inactive-or-failed"],
            propriedades);
        Assert.All(propriedades, p => Assert.True(ContencaoSystemd.PropriedadeValida(p), p));
    }

    // O caminho real exige o scope systemd e o bubblewrap: o laboratório do sandbox de SO tem os dois.
    [SandboxDeSoFact]
    public async Task ConectorStdioRodaNoScopeSystemd()
    {
        Escrever("busca", Stdio("busca", "normal"));
        var cliente = new ClienteMcpDosConectores(new HttpClient(),
            new LancamentoContidoDeConectores(pasta.FullName, HomeDoHost).IniciarAsync, Ler);

        var estado = Assert.Single((await new ConectoresAppService(Catalogo(), cliente).ConsultarAsync()).Conectores);

        Assert.Equal(SituacaoDoConector.Disponivel, estado.Situacao);
        Assert.Equal(["buscar", "enviar"], estado.FerramentasDisponiveis);
    }

    // Arquivo inválido desabilita só aquele conector, com o motivo; o vizinho válido continua.
    [Theory]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}],"extra":1}""", "Campo desconhecido")]
    [InlineData("""{"versao":1,"id":"outro","transporte":"stdio","executavel":"/bin/true","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "difere do nome do arquivo")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"bin/true","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "caminho absoluto")]
    [InlineData("""{"versao":1,"id":"x","transporte":"http","url":"http://mcp.exemplo.com/mcp","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "HTTPS")]
    [InlineData("""{"versao":1,"id":"x","transporte":"http","url":"https://mcp.exemplo.com/mcp?token=abc","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "HTTPS")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"escrita_interna","schema":{}}]}""", "leitura ou efeito_externo")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":[]}]}""", "objeto JSON")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","credencial":{"referencia":"ghp_valorliteral","variavel":"T"},"limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "secret://host/NOME")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","credencial":{"referencia":"secret://host/TELEGRAM_BOT_TOKEN","variavel":"T"},"limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "reservada do Worker")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","credencial":{"referencia":"secret://host/BUSCA","variavel":"PATH"},"limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "é reservada")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","limites":{"prazoSegundos":500,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "prazo")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}},{"nome":"a","risco":"leitura","schema":{}}]}""", "duas vezes")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[]}""", "1 a 100")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","leitura":["/"],"limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "A leitura do conector")]
    [InlineData("""{"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","leitura":["/opt/../home"],"limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "A leitura do conector")]
    [InlineData("""{"versao":1,"id":"x","transporte":"http","url":"https://mcp.exemplo.com/mcp","leitura":["/opt/mcp"],"limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "nem leitura")]
    [InlineData("""{"versao":1,"versao":1,"id":"x","transporte":"stdio","executavel":"/bin/true","limites":{"prazoSegundos":5,"tamanhoMaximoDaRespostaKiB":64,"memoriaMiB":64,"tarefas":8},"ferramentas":[{"nome":"a","risco":"leitura","schema":{}}]}""", "repetido")]
    public async Task ArquivoInvalidoDesabilitaSoAqueleConector(string conteudo, string motivo)
    {
        Escrever("busca", Stdio("busca", "normal"));
        Escrever("x", conteudo);

        var estados = (await Consultar()).Conectores.ToDictionary(e => e.Id);

        Assert.Equal(SituacaoDoConector.Desabilitado, estados["x"].Situacao);
        Assert.Contains(motivo, estados["x"].Motivo);
        Assert.DoesNotContain("Parameter", estados["x"].Motivo);
        Assert.Matches("^[0-9a-f]{64}$", estados["x"].HashDoArquivo!);
        Assert.Empty(estados["x"].FerramentasDisponiveis);
        Assert.Equal(SituacaoDoConector.Disponivel, estados["busca"].Situacao);
        Assert.Equal(1, lancamentos);
    }

    [Fact]
    public async Task ArquivoGrandeDemaisOuLinkDesabilitaSoAqueleConector()
    {
        Escrever("busca", Stdio("busca", "normal"));
        Escrever("grande", new string(' ', CatalogoDeConectoresEmArquivo.TamanhoMaximo + 1));
        File.CreateSymbolicLink(Path.Combine(pasta.FullName, "link.json"), Path.Combine(pasta.FullName, "busca.json"));

        var estados = (await Consultar()).Conectores.ToDictionary(e => e.Id);

        Assert.Contains("passa de 64 KiB", estados["grande"].Motivo);
        Assert.Contains("link", estados["link"].Motivo);
        Assert.Equal(SituacaoDoConector.Desabilitado, estados["link"].Situacao);
        Assert.Equal(SituacaoDoConector.Disponivel, estados["busca"].Situacao);
    }

    // Um FIFO com nome .json, sem escritor, travaria a abertura síncrona. É recusado sem bloquear, e o arquivo válido
    // seguinte (em ordem) continua sendo consultado.
    [LinuxFact]
    public async Task FifoSemEscritorDesabilitaSoAqueleConectorSemBloquear()
    {
        var fifo = Path.Combine(pasta.FullName, "a-fifo.json");
        using (var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", [fifo]))!) await mkfifo.WaitForExitAsync();
        Assert.True(File.Exists(fifo));
        Escrever("busca", Stdio("busca", "normal"));

        var consulta = Consultar();
        Assert.Same(consulta, await Task.WhenAny(consulta, Task.Delay(TimeSpan.FromSeconds(30))));
        var estados = (await consulta).Conectores.ToDictionary(e => e.Id);

        Assert.Equal(SituacaoDoConector.Desabilitado, estados["a-fifo"].Situacao);
        Assert.Equal("O arquivo do conector não é um arquivo comum.", estados["a-fifo"].Motivo);
        Assert.Equal(SituacaoDoConector.Disponivel, estados["busca"].Situacao);
        Assert.Equal(["buscar", "enviar"], estados["busca"].FerramentasDisponiveis);
    }

    // Sem permissão para criar o diretório temporário do processo, só o conector stdio é recusado, com motivo próprio e
    // sem lançamento; o conector HTTP seguinte é consultado normalmente.
    [Fact]
    public async Task DiretorioTemporarioRecusadoRecusaSoOConectorStdio()
    {
        Escrever("busca", Stdio("busca", "normal"));
        Escrever("valida", Http("valida"));
        var http = new HttpClient(new Roteador(new() { ["valida"] = new ServidorHttp("application/json") }));
        var cliente = new ClienteMcpDosConectores(http, LancarDireto, Ler, log,
            criarTemporario: () => throw new UnauthorizedAccessException("/tmp negado"));

        var estados = (await new ConectoresAppService(Catalogo(), cliente).ConsultarAsync()).Conectores.ToDictionary(e => e.Id);

        Assert.Equal("O diretório temporário do conector não pôde ser criado; nada foi executado.",
            Indisponivel(estados["busca"]));
        Assert.Equal(0, lancamentos);
        Assert.Equal(SituacaoDoConector.Disponivel, estados["valida"].Situacao);
        Assert.Equal(["buscar", "enviar"], estados["valida"].FerramentasDisponiveis);
        SemCredencial(estados.Values);
    }

    // Um servidor que devolve um nextCursor enorme e para de ler stdin deixa a escrita do pedido seguinte pendente. Ao
    // fim do prazo, a contenção é encerrada mesmo assim (nenhum flush síncrono antes dela) e a consulta segue.
    [Fact]
    public async Task EscritaPendenteNaoImpedeOEncerramentoDaContencao()
    {
        var atolado = JsonNode.Parse(Stdio("atolado", "cursor-grande", prazo: 3))!.AsObject();
        atolado["limites"]!["tamanhoMaximoDaRespostaKiB"] = 2048;
        Escrever("atolado", atolado.ToJsonString());
        Escrever("busca", Stdio("busca", "normal"));

        var consulta = Consultar();
        Assert.Same(consulta, await Task.WhenAny(consulta, Task.Delay(TimeSpan.FromSeconds(60))));
        var estados = (await consulta).Conectores.ToDictionary(e => e.Id);

        Assert.Equal("O conector não respondeu em 3 s; a conversa foi encerrada.", Indisponivel(estados["atolado"]));
        Assert.Equal(SituacaoDoConector.Disponivel, estados["busca"].Situacao);
        Assert.Equal(2, contencoes.Count);
        Assert.All(contencoes, c => Assert.True(c.Encerrada));
        SemCredencial(estados.Values);
    }

    [Fact]
    public async Task DiretorioAusenteNaoTemConectorEDentroDeRepositorioRecusaOCatalogo()
    {
        var ausente = new CatalogoDeConectoresEmArquivo(Path.Combine(pasta.FullName, "nao-existe"),
            new RepositoryRegistry(Path.Combine(pasta.FullName, "r.json")));
        var vazio = await new ConectoresAppService(ausente, Cliente(Ler)).ConsultarAsync();
        Assert.Empty(vazio.Conectores);
        Assert.Null(vazio.Motivo);

        Directory.CreateDirectory(Path.Combine(pasta.FullName, "repo", ".git"));
        var dentro = Path.Combine(pasta.FullName, "repo", "conectores");
        Directory.CreateDirectory(dentro);
        File.WriteAllText(Path.Combine(dentro, "busca.json"), Stdio("busca", "normal"));
        var estado = await new ConectoresAppService(new CatalogoDeConectoresEmArquivo(dentro,
            new RepositoryRegistry(Path.Combine(pasta.FullName, "r.json"))), Cliente(Ler)).ConsultarAsync();

        Assert.Empty(estado.Conectores);
        Assert.Contains("repositório Git", estado.Motivo);
        Assert.Equal(0, lancamentos);

        Assert.Contains("caminho absoluto", new CatalogoDeConectoresEmArquivo("relativo", new RepositoryRegistry(
            Path.Combine(pasta.FullName, "r.json"))).Ler().Motivo);
    }

    // Um ancestral simbólico do diretório apontando para uma subpasta abaixo da raiz Git: os ancestrais aparentes não têm
    // .git, mas o destino real está no repositório. Link em qualquer componente recusa o catálogo antes de enumerar.
    [Fact]
    public async Task AncestralSimbolicoDoDiretorioRecusaOCatalogo()
    {
        Directory.CreateDirectory(Path.Combine(pasta.FullName, "repo", ".git"));
        var subpasta = Directory.CreateDirectory(Path.Combine(pasta.FullName, "repo", "sub", "dados")).FullName;
        var conectores = Directory.CreateDirectory(Path.Combine(subpasta, "conectores")).FullName;
        File.WriteAllText(Path.Combine(conectores, "busca.json"), Stdio("busca", "normal"));
        var fora = Directory.CreateDirectory(Path.Combine(pasta.FullName, "fora")).FullName;
        var ancestral = Path.Combine(fora, "atalho");
        Directory.CreateSymbolicLink(ancestral, subpasta);
        var registro = new RepositoryRegistry(Path.Combine(pasta.FullName, "r.json"));

        var estado = await new ConectoresAppService(new CatalogoDeConectoresEmArquivo(Path.Combine(ancestral, "conectores"),
            registro), Cliente(Ler)).ConsultarAsync();

        Assert.Empty(estado.Conectores);
        Assert.Contains("passa por link", estado.Motivo);
        Assert.Equal(0, lancamentos);
    }

    [Fact]
    public void SchemaCanonicoIgnoraOrdemEEspacoMasNaoConteudo()
    {
        static string Hash(string json) { using var d = JsonDocument.Parse(json); return SchemaCanonico.Hash(d.RootElement); }

        Assert.Equal(Hash("""{"type":"object","properties":{"q":{"type":"string"}},"required":["q"]}"""), Hash(SchemaDoBuscar));
        Assert.NotEqual(Hash("""{"required":["q"],"type":"object"}"""), Hash("""{"required":["Q"],"type":"object"}"""));
        Assert.NotEqual(Hash("""{"enum":[1,2]}"""), Hash("""{"enum":[2,1]}"""));
        Assert.Throws<FormatException>(() => Hash("""{"a":1,"a":2}"""));
        Assert.Throws<FormatException>(() => Hash("[]"));
    }

    [Fact]
    public void ConferenciaNegaODesconhecidoEONomeRepetido()
    {
        var a = new string('a', 64);
        var b = new string('b', 64);
        var declaradas = new[]
        {
            new FerramentaDeclarada("ler", ClasseDeRisco.Leitura, a),
            new FerramentaDeclarada("mudou", ClasseDeRisco.EfeitoExterno, a),
            new FerramentaDeclarada("repetida", ClasseDeRisco.Leitura, a),
            new FerramentaDeclarada("sumiu", ClasseDeRisco.Leitura, a)
        };
        var oferecidas = new[]
        {
            new FerramentaOferecida("ler", a), new FerramentaOferecida("mudou", b), new FerramentaOferecida("repetida", a),
            new FerramentaOferecida("repetida", a), new FerramentaOferecida("nova", a), new FerramentaOferecida("outra", b)
        };

        var conferencia = ConferenciaDeFerramentas.Conferir(declaradas, oferecidas);
        var resultado = conferencia.Declaradas.ToDictionary(f => f.Nome, f => f.Situacao);

        Assert.Equal(SituacaoDaFerramenta.Disponivel, resultado["ler"]);
        Assert.Equal(SituacaoDaFerramenta.SchemaDivergente, resultado["mudou"]);
        Assert.Equal(SituacaoDaFerramenta.SchemaDivergente, resultado["repetida"]);
        Assert.Equal(SituacaoDaFerramenta.AusenteNoServidor, resultado["sumiu"]);
        Assert.Equal(["ler", "mudou", "repetida", "sumiu"], resultado.Keys);
        Assert.Equal(2, conferencia.NaoDeclaradas);
        Assert.Throws<ArgumentException>(() => new FerramentaDeclarada("x", ClasseDeRisco.EscritaInterna, a));
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("text/event-stream")]
    public async Task ConectorHttpConversaComCredencialSoNoCabecalho(string tipo)
    {
        Escrever("remoto", Http("remoto"));
        var servidor = new ServidorHttp(tipo);

        var estado = Assert.Single((await Consultar(http: new HttpClient(servidor))).Conectores);

        Assert.Equal(SituacaoDoConector.Disponivel, estado.Situacao);
        Assert.Equal(TransporteDoConector.Http, estado.Transporte);
        Assert.Equal("https://mcp.exemplo.com/mcp", estado.Destino);
        Assert.Equal(["buscar", "enviar"], estado.FerramentasDisponiveis);
        Assert.Equal(["initialize", "notifications/initialized", "tools/list", "tools/list"], servidor.Metodos);
        Assert.All(servidor.Autorizacoes, a => Assert.Equal("Bearer " + Canario, a));
        Assert.All(servidor.Sessoes.Skip(1), s => Assert.Equal("sessao-404", s));
        Assert.All(servidor.Urls, u => Assert.DoesNotContain(Canario, u));
        SemCredencial([estado]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect, "HTTP 302")]
    [InlineData(HttpStatusCode.Unauthorized, "HTTP 401")]
    public async Task ConectorHttpQueRecusaOuRedirecionaFicaIndisponivel(HttpStatusCode codigo, string motivo)
    {
        Escrever("remoto", Http("remoto"));

        var estado = Assert.Single((await Consultar(http: new HttpClient(new ServidorHttp("application/json") { Codigo = codigo })))
            .Conectores);

        Assert.Equal($"O conector respondeu {motivo}.", Indisponivel(estado));
    }

    [Fact]
    public async Task ConectorHttpComRespostaEnormeOuEcoDaCredencialFicaIndisponivel()
    {
        Escrever("enorme", Http("enorme"));
        Escrever("eco", Http("eco"));
        Escrever("cai", Http("cai"));
        var servidor = new ServidorHttp("text/event-stream") { Enorme = true };

        var estados = (await Consultar(http: new HttpClient(new Roteador(new() { ["enorme"] = servidor,
            ["eco"] = new ServidorHttp("application/json") { Eco = true },
            ["cai"] = new ServidorHttp("application/json") { Cai = true } })))).Conectores.ToDictionary(e => e.Id);

        Assert.Contains("passou de 64 KiB", Indisponivel(estados["enorme"]));
        Assert.Equal("O conector recusou tools/list.", Indisponivel(estados["eco"]));
        Assert.Equal("O conector encerrou a conversa antes de responder.", Indisponivel(estados["cai"]));
        Assert.Equal(3, log.Linhas.Count);
        SemCredencial(estados.Values);
    }

    // ---- #420 (AD-124): chamada de ferramenta de leitura pelo mesmo cliente, nos mesmos limites

    [Fact]
    public async Task ChamadaConfereAFerramentaNoServidorEDevolveSoOTexto()
    {
        Escrever("busca", Stdio("busca", "normal"));
        var definicao = Catalogo().Ler().Arquivos.Single().Definicao!;
        var buscar = definicao.Ferramentas.Single(f => f.Nome == "buscar");

        var retorno = await Cliente(Ler).ChamarFerramentaAsync(definicao, buscar, JsonDocument.Parse("""{"q":"x"}""").RootElement);

        Assert.Equal(new RetornoDoConector("resultado:x\n" + ClienteMcpDosConectores.ConteudoNaoTextual, false), retorno);
        Assert.Equal(1, lancamentos);
        Assert.All(contencoes, c => Assert.True(c.Encerrada));
        Assert.DoesNotContain(log.Linhas, l => l.Contains(Canario, StringComparison.Ordinal));
    }

    // Schema mudado no servidor depois da declaração: a conversa termina antes do tools/call, com falha do D.A.N.T.E.
    [Fact]
    public async Task ChamadaComSchemaMudadoNoServidorNaoChamaNada()
    {
        Escrever("busca", Stdio("busca", "schema-mudado"));
        var definicao = Catalogo().Ler().Arquivos.Single().Definicao!;

        var falha = await Assert.ThrowsAsync<FalhaNoConectorException>(() => Cliente(Ler).ChamarFerramentaAsync(definicao,
            definicao.Ferramentas.Single(f => f.Nome == "buscar"), JsonDocument.Parse("""{"q":"x"}""").RootElement));

        Assert.Equal("A ferramenta não está disponível no conector com o schema declarado; nada foi chamado.", falha.Message);
        Assert.All(contencoes, c => Assert.True(c.Encerrada));
    }

    // De ponta a ponta com o catálogo em arquivo, o cliente real e o gateway: o conector que cai devolve o desfecho curto
    // e a chamada seguinte, com o servidor de volta, funciona; apagar o arquivo do conector no host vale na chamada seguinte.
    [Fact]
    public async Task FerramentaDeLeituraPeloGatewayComCatalogoECatalogoRevogadoNoHost()
    {
        var sessao = new SessaoDeConectoresDto("S1", "leitor v1",
            [new Dante.Domain.Agentes.ConectorConcedido("busca", ["buscar"])]);
        var conectores = new FerramentasDeConectoresAppService(Catalogo(), Cliente(Ler), new Dante.Application.Execucoes.GatewayDeFerramentas());
        var argumentos = JsonDocument.Parse("""{"q":"y"}""").RootElement;

        Escrever("busca", Stdio("busca", "cai"));
        var fora = await conectores.ChamarAsync(sessao, "busca__buscar", argumentos);
        Assert.Equal((DesfechoDaChamadaDeConector.Indisponivel, "O conector busca está indisponível agora; a ferramenta não foi executada."),
            (fora.Desfecho, fora.Conteudo));

        Escrever("busca", Stdio("busca", "normal"));
        var resposta = await conectores.ChamarAsync(sessao, "busca__buscar", argumentos);
        Assert.Equal((DesfechoDaChamadaDeConector.Executada, false), (resposta.Desfecho, resposta.Cortado));
        Assert.StartsWith("resultado:y", resposta.Conteudo);

        File.Delete(Path.Combine(pasta.FullName, "busca.json"));
        var recusa = await Assert.ThrowsAsync<Dante.Application.Execucoes.ChamadaRecusadaException>(() =>
            conectores.ChamarAsync(sessao, "busca__buscar", argumentos));
        Assert.Equal(Dante.Application.Execucoes.GatewayDeFerramentas.FerramentaDesconhecida, recusa.Message);
        Assert.Empty(conectores.Listar(sessao));
        Assert.Equal(2, lancamentos);
    }

    // A credencial ecoada pelo servidor no retorno, em sucesso, em isError ou partida entre itens, por stdio e por HTTP:
    // o retorno inteiro é descartado antes do corte, e o agente só recebe o desfecho curto de indisponível.
    [Theory]
    [InlineData("eco-chamada")]
    [InlineData("eco-chamada-erro")]
    [InlineData("eco-partido")]
    [InlineData("eco-quebra-crlf")]
    [InlineData("eco-quebra-crlf-erro")]
    [InlineData("eco-quebra-cr")]
    [InlineData("eco-quebra-cr-erro")]
    [InlineData("eco-quebra-lf-erro")]
    [InlineData("eco-quebra-lsep")]
    [InlineData("eco-quebra-tab-erro")]
    public async Task CredencialEcoadaNoRetornoPorStdioDescartaORetorno(string modo)
    {
        Escrever("busca", Stdio("busca", modo));
        var definicao = Catalogo().Ler().Arquivos.Single().Definicao!;

        var falha = await Assert.ThrowsAsync<FalhaNoConectorException>(() => Cliente(Ler).ChamarFerramentaAsync(definicao,
            definicao.Ferramentas.Single(f => f.Nome == "buscar"), JsonDocument.Parse("""{"q":"x"}""").RootElement));

        Assert.Equal("O conector devolveu uma credencial; o retorno foi descartado.", falha.Message);
        Assert.All(contencoes, c => Assert.True(c.Encerrada));
        await SemEcoPeloCasoDeUso(Cliente(Ler));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CredencialEcoadaNoRetornoPorHttpDescartaORetorno(bool erro)
    {
        Escrever("busca", Http("busca"));
        var definicao = Catalogo().Ler().Arquivos.Single().Definicao!;
        var http = new HttpClient(new ServidorHttp("application/json") { EcoNaChamada = erro });

        var falha = await Assert.ThrowsAsync<FalhaNoConectorException>(() => Cliente(Ler, http).ChamarFerramentaAsync(definicao,
            definicao.Ferramentas.Single(f => f.Nome == "buscar"), JsonDocument.Parse("""{"q":"x"}""").RootElement));

        Assert.Equal("O conector devolveu uma credencial; o retorno foi descartado.", falha.Message);
        await SemEcoPeloCasoDeUso(Cliente(Ler, new HttpClient(new ServidorHttp("application/json") { EcoNaChamada = erro })));
    }

    // #420, rodada 3: qualquer codificação URL válida da credencial (hexadecimal em minúsculas, todo byte escapado, escape
    // duplo, formulário, escapes partidos por CRLF), no sucesso e no isError, é descartada; e antes do corte: o eco depois
    // dos 12.000 caracteres também descarta o retorno inteiro. A sentinela tem "/", espaço, "+" e um caractere não ASCII.
    [Theory]
    [InlineData("eco-url-minusculo")]
    [InlineData("eco-url-minusculo-erro")]
    [InlineData("eco-url-total")]
    [InlineData("eco-url-total-erro")]
    [InlineData("eco-url-duplo")]
    [InlineData("eco-url-duplo-erro")]
    [InlineData("eco-url-formulario")]
    [InlineData("eco-url-formulario-erro")]
    [InlineData("eco-url-partido")]
    [InlineData("eco-url-partido-erro")]
    [InlineData("eco-url-longo")]
    [InlineData("eco-url-longo-erro")]
    // Rodada 4: formulário e escape percentual combinados (espaço → "+" → "%2B"; formulário duas vezes), depois do corte.
    [InlineData("eco-url-formescapado")]
    [InlineData("eco-url-formescapado-erro")]
    [InlineData("eco-url-formduplo")]
    [InlineData("eco-url-formduplo-erro")]
    public async Task CredencialEcoadaEmOutraCodificacaoUrlDescartaORetornoAntesDoCorte(string modo)
    {
        Escrever("busca", Stdio("busca", modo));
        var definicao = Catalogo().Ler().Arquivos.Single().Definicao!;

        var falha = await Assert.ThrowsAsync<FalhaNoConectorException>(() => Cliente(LerSentinela).ChamarFerramentaAsync(
            definicao, definicao.Ferramentas.Single(f => f.Nome == "buscar"), JsonDocument.Parse("""{"q":"x"}""").RootElement));

        Assert.Equal("O conector devolveu uma credencial; o retorno foi descartado.", falha.Message);
        Assert.All(contencoes, c => Assert.True(c.Encerrada));
        await SemEcoPeloCasoDeUso(Cliente(LerSentinela), Sentinela);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CredencialEcoadaEmOutraCodificacaoUrlPorHttpDescartaORetorno(bool erro)
    {
        Escrever("busca", Http("busca"));
        var definicao = Catalogo().Ler().Arquivos.Single().Definicao!;
        static string Minusculo(string texto) => System.Text.RegularExpressions.Regex.Replace(Uri.EscapeDataString(texto),
            "%[0-9A-F]{2}", m => m.Value.ToLowerInvariant());
        HttpClient ComEco() => new(new ServidorHttp("application/json") { EcoNaChamada = erro, CodificarEco = Minusculo });

        var falha = await Assert.ThrowsAsync<FalhaNoConectorException>(() => Cliente(LerSentinelaHttp, ComEco()).ChamarFerramentaAsync(
            definicao, definicao.Ferramentas.Single(f => f.Nome == "buscar"), JsonDocument.Parse("""{"q":"x"}""").RootElement));

        Assert.Equal("O conector devolveu uma credencial; o retorno foi descartado.", falha.Message);
        await SemEcoPeloCasoDeUso(Cliente(LerSentinelaHttp, ComEco()), SentinelaHttp);
    }

    // #420, rodada 4: a credencial ecoada em base64 padrão (com "+", "/" e "=") ou URL (com "-" e "_"), depois dos 12.000
    // caracteres do corte, no sucesso e no isError, descarta o retorno inteiro. A sentinela foi escolhida para que as duas
    // codificações difiram: uma não contém a outra.
    [Theory]
    [InlineData("eco-base64-padrao")]
    [InlineData("eco-base64-padrao-erro")]
    [InlineData("eco-base64-url")]
    [InlineData("eco-base64-url-erro")]
    public async Task CredencialEcoadaEmBase64DescartaORetornoAntesDoCorte(string modo)
    {
        var padrao = Convert.ToBase64String(Encoding.UTF8.GetBytes(SentinelaBase64));
        var url = padrao.TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.True(padrao.Contains('+') && padrao.Contains('/') && padrao.EndsWith('='));
        Assert.DoesNotContain(url, padrao);
        Assert.DoesNotContain(padrao.TrimEnd('='), url);
        Escrever("busca", Stdio("busca", modo));
        var definicao = Catalogo().Ler().Arquivos.Single().Definicao!;

        var falha = await Assert.ThrowsAsync<FalhaNoConectorException>(() => Cliente(LerSentinelaBase64).ChamarFerramentaAsync(
            definicao, definicao.Ferramentas.Single(f => f.Nome == "buscar"), JsonDocument.Parse("""{"q":"x"}""").RootElement));

        Assert.Equal("O conector devolveu uma credencial; o retorno foi descartado.", falha.Message);
        Assert.All(contencoes, c => Assert.True(c.Encerrada));
        await SemEcoPeloCasoDeUso(Cliente(LerSentinelaBase64), SentinelaBase64);
    }

    // #420, rodada 4: o retorno que traz uma credencial reservada do Worker (aqui o token do Telegram, diferente da
    // credencial do conector), depois do corte, no sucesso e no isError, é descartado inteiro.
    [Theory]
    [InlineData("eco-reservado")]
    [InlineData("eco-reservado-erro")]
    public async Task CredencialReservadaDoWorkerNoRetornoDescartaORetornoAntesDoCorte(string modo)
    {
        Assert.NotEqual(Canario, ValorReservado);
        Escrever("busca", Stdio("busca", modo));
        var definicao = Catalogo().Ler().Arquivos.Single().Definicao!;
        var host = new Dictionary<string, string?> { ["TELEGRAM_BOT_TOKEN"] = ValorReservado };
        ClienteMcpDosConectores ComReservada() => new(new HttpClient(), LancarDireto, Ler, log, () => host);

        var falha = await Assert.ThrowsAsync<FalhaNoConectorException>(() => ComReservada().ChamarFerramentaAsync(
            definicao, definicao.Ferramentas.Single(f => f.Nome == "buscar"), JsonDocument.Parse("""{"q":"x"}""").RootElement));

        Assert.Equal("O conector devolveu uma credencial; o retorno foi descartado.", falha.Message);
        Assert.All(contencoes, c => Assert.True(c.Encerrada));
        await SemEcoPeloCasoDeUso(ComReservada(), ValorReservado);

        // Sem a reserva no host, o mesmo retorno é só dado: chega ao caso de uso e é cortado.
        var livre = await new FerramentasDeConectoresAppService(Catalogo(), Cliente(Ler),
            new Dante.Application.Execucoes.GatewayDeFerramentas()).ChamarAsync(new SessaoDeConectoresDto("S1", "leitor v1",
            [new Dante.Domain.Agentes.ConectorConcedido("busca", ["buscar"])]), "busca__buscar",
            JsonDocument.Parse("""{"q":"x"}""").RootElement);
        Assert.Equal((modo.EndsWith("-erro") ? DesfechoDaChamadaDeConector.ErroDaFerramenta : DesfechoDaChamadaDeConector.Executada, true),
            (livre.Desfecho, livre.Cortado));
        Assert.DoesNotContain(ValorReservado, livre.Conteudo);
    }

    // Cópia de Dante.ProcessProbe.FakeMcpConector.ValorReservado.
    private const string ValorReservado = "reservado-sentinela-420-XYZ";

    private const string SentinelaBase64 = "sentinela>>>???ÿ~!";

    private static string? LerSentinelaBase64(string nome) => nome == VariavelDoHost ? SentinelaBase64 : null;

    // Texto que só lembra a codificação (escape inválido, outro segredo) segue normalmente.
    [Fact]
    public async Task RetornoSemACredencialEmNenhumaCodificacaoChegaAoAgente()
    {
        Escrever("busca", Http("busca"));
        var definicao = Catalogo().Ler().Arquivos.Single().Definicao!;
        var http = new HttpClient(new ServidorHttp("application/json")
        {
            EcoNaChamada = false, CodificarEco = _ => "abc%2gXYZ %zz abc%2fXYZ outra+coisa"
        });

        var retorno = await Cliente(LerSentinelaHttp, http).ChamarFerramentaAsync(definicao,
            definicao.Ferramentas.Single(f => f.Nome == "buscar"), JsonDocument.Parse("""{"q":"x"}""").RootElement);

        Assert.Equal("recebi abc%2gXYZ %zz abc%2fXYZ outra+coisa", retorno.Texto);
    }

    private const string Sentinela = "abc/XYZ sentinela+420ç";

    private static string? LerSentinela(string nome) => nome == VariavelDoHost ? Sentinela : null;

    // No Authorization, a credencial é um token HTTP: sem espaço nem caractere não ASCII.
    private const string SentinelaHttp = "abc/XYZ+sentinela=420";

    private static string? LerSentinelaHttp(string nome) => nome == VariavelDoHost ? SentinelaHttp : null;

    // Pelo caso de uso, o mesmo eco vira o desfecho curto de indisponível: nem a credencial nem metade dela chegam ao agente.
    private Task SemEcoPeloCasoDeUso(ClienteMcpDosConectores cliente) => SemEcoPeloCasoDeUso(cliente, Canario);

    private async Task SemEcoPeloCasoDeUso(ClienteMcpDosConectores cliente, string segredo)
    {
        var conectores = new FerramentasDeConectoresAppService(Catalogo(), cliente, new Dante.Application.Execucoes.GatewayDeFerramentas());
        var chamada = await conectores.ChamarAsync(new SessaoDeConectoresDto("S1", "leitor v1",
            [new Dante.Domain.Agentes.ConectorConcedido("busca", ["buscar"])]), "busca__buscar",
            JsonDocument.Parse("""{"q":"x"}""").RootElement);
        Assert.Equal(DesfechoDaChamadaDeConector.Indisponivel, chamada.Desfecho);
        Assert.Equal("O conector busca está indisponível agora; a ferramenta não foi executada.", chamada.Conteudo);
        Assert.DoesNotContain(log.Linhas, l => l.Contains(segredo, StringComparison.Ordinal));
    }

    private async Task<EstadoDosConectoresDto> Consultar(Func<string, string?>? lerVariavel = null, HttpClient? http = null) =>
        await new ConectoresAppService(Catalogo(), Cliente(lerVariavel ?? Ler, http)).ConsultarAsync();

    private CatalogoDeConectoresEmArquivo Catalogo() =>
        new(pasta.FullName, new RepositoryRegistry(Path.Combine(pasta.FullName, "repositories.json")));

    private ClienteMcpDosConectores Cliente(Func<string, string?> lerVariavel, HttpClient? http = null) =>
        new(http ?? new HttpClient(), LancarDireto, lerVariavel, log);

    private static string? Ler(string nome) => nome == VariavelDoHost ? Canario : null;

    private static readonly string HomeDoHost = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static DefinicaoDeConector Definicao(string executavel, string? leitura) =>
        new("sonda", 1, TransporteDoConector.Stdio, executavel, null, null, null, null, new LimitesDoConector(5, 64, 64, 8),
            [new FerramentaDeclarada("a", ClasseDeRisco.Leitura, new string('0', 64))], new string('0', 64),
            leitura is null ? null : [leitura]);

    private string Indisponivel(EstadoDoConectorDto estado)
    {
        Assert.Equal(SituacaoDoConector.Indisponivel, estado.Situacao);
        Assert.Empty(estado.FerramentasDisponiveis);
        return estado.Motivo!;
    }

    // A credencial não aparece em nenhum campo da consulta nem no log.
    private void SemCredencial(IEnumerable<EstadoDoConectorDto> estados)
    {
        Assert.DoesNotContain(Canario, JsonSerializer.Serialize(estados));
        Assert.DoesNotContain(log.Linhas, l => l.Contains(Canario, StringComparison.Ordinal));
    }

    private void Escrever(string id, string conteudo) => File.WriteAllText(Path.Combine(pasta.FullName, id + ".json"), conteudo);

    private static string Stdio(string id, string modo, int prazo = 20, string? extra = null, string[]? outros = null)
    {
        var argumentos = new JsonArray("exec", "--runtimeconfig", RuntimeConfig, ProbeAssembly, "mcp-conector", modo);
        if (extra is not null) argumentos.Add(extra);
        foreach (var outro in outros ?? []) argumentos.Add(outro);
        var conector = Base(id, "stdio", prazo);
        conector["executavel"] = DotnetHost();
        conector["argumentos"] = argumentos;
        // No sandbox, o servidor de teste só vê /usr e o que for declarado: a saída do build e, fora do /usr, o .NET.
        var leitura = new JsonArray(Path.GetDirectoryName(ProbeAssembly)!);
        var raizDoDotnet = Path.GetDirectoryName(new FileInfo(DotnetHost()).ResolveLinkTarget(true)?.FullName ?? DotnetHost())!;
        if (!raizDoDotnet.StartsWith("/usr/", StringComparison.Ordinal) && raizDoDotnet != Path.GetDirectoryName(ProbeAssembly))
            leitura.Add(raizDoDotnet);
        conector["leitura"] = leitura;
        conector["credencial"] = new JsonObject
        {
            ["referencia"] = "secret://host/" + VariavelDoHost, ["variavel"] = VariavelNoConector
        };
        return conector.ToJsonString();
    }

    private static string Http(string id, string variavelDoHost = VariavelDoHost)
    {
        var conector = Base(id, "http", 5);
        conector["url"] = id == "remoto" ? "https://mcp.exemplo.com/mcp" : $"https://{id}.exemplo.com/mcp";
        conector["credencial"] = new JsonObject { ["referencia"] = "secret://host/" + variavelDoHost };
        return conector.ToJsonString();
    }

    private static JsonObject Base(string id, string transporte, int prazo) => new()
    {
        ["versao"] = 1, ["id"] = id, ["transporte"] = transporte,
        ["limites"] = new JsonObject
        {
            ["prazoSegundos"] = prazo, ["tamanhoMaximoDaRespostaKiB"] = 64, ["memoriaMiB"] = 256, ["tarefas"] = 64
        },
        ["ferramentas"] = new JsonArray(
            new JsonObject { ["nome"] = "buscar", ["risco"] = "leitura", ["schema"] = JsonNode.Parse(SchemaDoBuscar) },
            new JsonObject { ["nome"] = "enviar", ["risco"] = "efeito_externo", ["schema"] = JsonNode.Parse(SchemaDoEnviar) },
            new JsonObject { ["nome"] = "ausente", ["risco"] = "leitura", ["schema"] = new JsonObject() })
    };

    // Papel do scope systemd nos testes: o processo real, com o ambiente que o cliente montou; encerrar mata a árvore.
    private Task<ProcessoContido> LancarDireto(ProcessStartInfo inicio, DefinicaoDeConector conector, CancellationToken cancellationToken) =>
        LancarDireto(inicio, conector, cancellationToken, falharNaLimpeza: false);

    private Task<ProcessoContido> LancarDireto(ProcessStartInfo inicio, DefinicaoDeConector conector, CancellationToken cancellationToken,
        bool falharNaLimpeza)
    {
        Interlocked.Increment(ref lancamentos);
        var processo = Process.Start(inicio)!;
        var contencao = new ContencaoDireta(processo, falharNaLimpeza);
        contencoes.Enqueue(contencao);
        return Task.FromResult(new ProcessoContido(processo, contencao, processo.StandardInput,
            processo.StandardOutput, processo.StandardError));
    }

    private static string DotnetHost()
    {
        var nome = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        return Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host) ? host
            : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(d => Path.Combine(d, nome))
                .FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("dotnet host must be on PATH to run process tests.");
    }

    // falharNaLimpeza: encerra o processo, mas não consegue confirmar o scope vazio (systemd sem resposta, por exemplo).
    private sealed class ContencaoDireta(Process processo, bool falharNaLimpeza = false) : IContencaoDeAgente
    {
        public bool Encerrada { get; private set; }

        public async Task EncerrarEConfirmarVaziaAsync(CancellationToken cancellationToken)
        {
            if (!processo.HasExited) processo.Kill(entireProcessTree: true);
            await processo.WaitForExitAsync(cancellationToken);
            Encerrada = true;
            if (falharNaLimpeza) throw new InvalidOperationException("scope não confirmado vazio");
        }

        public void Dispose() { }
    }

    private sealed class CapturaDeLog : ILogger<ClienteMcpDosConectores>
    {
        public readonly ConcurrentQueue<string> Linhas = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Linhas.Enqueue(formatter(state, exception) + exception);
    }

    private sealed class Roteador(Dictionary<string, ServidorHttp> servidores) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            servidores[request.RequestUri!.Host.Split('.')[0]].Responder(request, cancellationToken);
    }

    // Corpo cuja conexão cai na primeira leitura.
    private sealed class ConexaoQueCai : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("conexão encerrada");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("conexão encerrada"));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(new IOException("conexão encerrada"));
    }

    // Servidor Streamable HTTP mínimo: sessão no initialize, 202 na notificação, tools/list em duas páginas.
    private sealed class ServidorHttp(string tipo) : HttpMessageHandler
    {
        public HttpStatusCode Codigo { get; init; } = HttpStatusCode.OK;
        public bool Enorme { get; init; }
        public bool Eco { get; init; }
        public bool Cai { get; init; }
        // #420: o tools/call ecoa o Authorization recebido; true marca isError.
        public bool? EcoNaChamada { get; init; }
        // Codificação da credencial do Authorization no eco (o resto do cabeçalho fica fora).
        public Func<string, string>? CodificarEco { get; init; }
        public List<string> Metodos { get; } = [];
        public List<string?> Autorizacoes { get; } = [];
        public List<string?> Sessoes { get; } = [];
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Responder(request, cancellationToken);

        public async Task<HttpResponseMessage> Responder(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pedido = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            var metodo = (string)pedido["method"]!;
            Metodos.Add(metodo);
            Autorizacoes.Add(request.Headers.Authorization?.ToString());
            Sessoes.Add(request.Headers.TryGetValues("Mcp-Session-Id", out var s) ? s.Single() : null);
            Urls.Add(request.RequestUri!.ToString());
            if (Codigo != HttpStatusCode.OK)
            {
                var falha = new HttpResponseMessage(Codigo);
                if (Codigo == HttpStatusCode.Redirect) falha.Headers.Location = new Uri("https://outro.exemplo.com/");
                return falha;
            }
            if (pedido["id"] is null) return new HttpResponseMessage(HttpStatusCode.Accepted);
            if (Cai)
            {
                var queda = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ConexaoQueCai()) };
                queda.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                return queda;
            }
            JsonObject resposta = new() { ["jsonrpc"] = "2.0", ["id"] = pedido["id"]!.DeepClone() };
            if (Eco && metodo == "tools/list")
                resposta["error"] = new JsonObject { ["code"] = -1, ["message"] = "token " + request.Headers.Authorization };
            else if (metodo == "tools/call" && EcoNaChamada is { } erro)
                resposta["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "recebi " + (CodificarEco is { } codificar
                        ? codificar(request.Headers.Authorization?.Parameter ?? "")
                        : request.Headers.Authorization?.ToString()) }),
                    ["isError"] = erro
                };
            else
                resposta["result"] = metodo switch
                {
                    "initialize" => new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject() },
                    _ when pedido["params"]?["cursor"] is null => new JsonObject
                    {
                        ["tools"] = new JsonArray(
                            new JsonObject { ["name"] = "buscar", ["inputSchema"] = JsonNode.Parse(SchemaDoBuscar) },
                            new JsonObject { ["name"] = "enviar", ["inputSchema"] = JsonNode.Parse(SchemaDoEnviar) }),
                        ["nextCursor"] = "p2"
                    },
                    _ => new JsonObject { ["tools"] = new JsonArray() }
                };
            var texto = resposta.ToJsonString();
            if (tipo == "text/event-stream")
                texto = "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\"}\n\n" +
                        (Enorme ? "data: " + new string('x', 200 * 1024) + "\n" : "") + "data: " + texto + "\n\n";
            var mensagem = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(texto, Encoding.UTF8, tipo) };
            if (metodo == "initialize") mensagem.Headers.Add("Mcp-Session-Id", "sessao-404");
            return mensagem;
        }
    }
}
