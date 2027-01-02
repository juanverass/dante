using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Agentes.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #512 (AD-169): leitura segura da referência do token de longa duração do Claude. Nenhum token real: o valor abaixo é de teste,
// e a renovação do login é simulada.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
[Collection("FilaDuravel")]
public sealed class ReferenciaDoTokenDeLongaDuracaoTests : IDisposable
{
    private const string Token = "token-de-teste-512-nao-real";
    private static readonly DateTimeOffset Inicio = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Valida = $$"""{"token":"{{Token}}","venceEm":"2027-12-21T00:00:00Z"}""";
    private readonly string pasta = Directory.CreateTempSubdirectory("dante-ref-").FullName;
    private readonly RelogioManual relogio = new(Inicio);

    public void Dispose() => Directory.Delete(pasta, true);

    // ---- arquivo

    [Fact]
    public void ArquivoRegularDoUsuarioCom0600EhLido()
    {
        Assert.Null(ReferenciaDoTokenDeLongaDuracao.Ler(Referencia(Valida), out var lido));
        Assert.Equal(Token, lido!.Token);
        Assert.Equal(new DateTimeOffset(2027, 12, 21, 0, 0, 0, TimeSpan.Zero), lido.VenceEm);
        Assert.DoesNotContain(Token, lido.ToString());
    }

    // #513 (AD-170): barra final ou repetida não muda o arquivo lido; a conferência das montagens usa o mesmo caminho canônico.
    [Fact]
    public void BarraFinalOuRepetidaLeOMesmoArquivoDoCaminhoCanonico()
    {
        var caminho = Referencia(Valida);
        foreach (var forma in new[] { caminho + "/", caminho + "//", caminho.Replace("/", "//", StringComparison.Ordinal) })
        {
            Assert.Equal(caminho, ReferenciaDoTokenDeLongaDuracao.Canonico(forma));
            Assert.Null(ReferenciaDoTokenDeLongaDuracao.Ler(forma, out var lido));
            Assert.Equal(Token, lido!.Token);
        }
        Assert.Null(ReferenciaDoTokenDeLongaDuracao.Canonico("relativo/ref.json"));
        Assert.Null(ReferenciaDoTokenDeLongaDuracao.Canonico("/a/../ref.json"));
    }

    [Fact]
    public void CadaTipoDeArquivoQueNaoEhRegularEhRecusado()
    {
        var link = Path.Combine(pasta, "link.json");
        File.CreateSymbolicLink(link, Referencia(Valida));
        Assert.Equal("é um link simbólico", Ler(link));

        var fifo = Path.Combine(pasta, "fifo");
        Assert.Equal(0, mkfifo(fifo, 0x180));
        Assert.Equal("é um FIFO", Ler(fifo));

        var socket = Path.Combine(pasta, "sock");
        using (var escuta = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            escuta.Bind(new UnixDomainSocketEndPoint(socket));
            Assert.Equal("é um socket", Ler(socket));
        }

        Assert.Equal("é um dispositivo", Ler("/dev/null"));

        var diretorio = Path.Combine(pasta, "dir");
        Directory.CreateDirectory(diretorio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal("é um diretório", Ler(diretorio));

        Assert.Equal("arquivo ausente", Ler(Path.Combine(pasta, "ausente.json")));
    }

    // Um link em qualquer diretório do caminho recusa, não só no último componente: /base/atalho/ref.json com atalho apontando para
    // outro diretório não chega ao arquivo regular 0600 do alvo.
    [Fact]
    public void LinkSimbolicoEmQualquerComponenteDoCaminhoEhRecusado()
    {
        var real = Path.Combine(pasta, "real");
        Directory.CreateDirectory(Path.Combine(real, "sub"));
        var alvo = Referencia(Valida, Path.Combine(real, "sub", "ref.json"));
        Assert.Equal("aceita", Ler(alvo));

        var atalho = Path.Combine(pasta, "atalho");
        Directory.CreateSymbolicLink(atalho, real);
        Assert.Equal("o caminho atravessa um link simbólico", Ler(Path.Combine(atalho, "sub", "ref.json")));
        var atalhoDoMeio = Path.Combine(real, "atalho-sub");
        Directory.CreateSymbolicLink(atalhoDoMeio, Path.Combine(real, "sub"));
        Assert.Equal("o caminho atravessa um link simbólico", Ler(Path.Combine(atalhoDoMeio, "ref.json")));
        // Link relativo também.
        var relativo = Path.Combine(pasta, "relativo");
        Directory.CreateSymbolicLink(relativo, "real/sub");
        Assert.Equal("o caminho atravessa um link simbólico", Ler(Path.Combine(relativo, "ref.json")));

        Assert.Equal("componente do caminho não é diretório", Ler(Path.Combine(alvo, "ref.json")));
        Assert.Equal("caminho com . ou ..", Ler(Path.Combine(real, "sub", "..", "sub", "ref.json")));
        Assert.Equal("caminho com . ou ..", Ler(real + "/./sub/ref.json"));
        Assert.Equal("caminho não é absoluto", Ler("ref.json"));
        Assert.Equal("arquivo ausente", Ler(Path.Combine(pasta, "nao-existe", "ref.json")));
    }

    // A libc recebe o caminho terminado em NUL: sem a recusa, /base/sub/..\0x/ref.json chegaria como /base/sub/../ref.json e
    // /base/ref.json\0x como /base/ref.json, ambos válidos. Os dois alvos existem e seriam aceitos; o caminho com NUL não.
    [Fact]
    public void CaminhoComCaractereNuloOuTextoInvalidoEhRecusado()
    {
        Directory.CreateDirectory(Path.Combine(pasta, "sub"));
        var alvo = Referencia(Valida, Path.Combine(pasta, "ref.json"));
        Assert.Equal("aceita", Ler(alvo));

        Assert.Equal("caminho com caractere nulo", Ler(Path.Combine(pasta, "sub") + "/..\0x/ref.json"));
        Assert.Equal("caminho com caractere nulo", Ler(alvo + "\0x"));
        Assert.Equal("caminho com caractere nulo", Ler(pasta + "/\0/ref.json"));
        Assert.Equal("caminho com texto inválido", Ler(pasta + "/\uD800/ref.json"));
        Assert.Equal("caminho com texto inválido", Ler(alvo + "\uDC00"));
    }

    // A regra do dono, pelos metadados que o statx devolve: arquivo regular 0600 de outro usuário é recusado. Testada com metadados
    // sintéticos para não exigir privilégio (criar arquivo de outro usuário pediria root).
    [Fact]
    public void ArquivoRegular0600DeOutroUsuarioEhRecusado()
    {
        const int regular0600 = 0x8000 | 0x180;
        Assert.Null(ReferenciaDoTokenDeLongaDuracao.Conferir(1000, regular0600, 64, 1000));
        Assert.Equal("não pertence ao usuário do Worker", ReferenciaDoTokenDeLongaDuracao.Conferir(0, regular0600, 64, 1000));
        Assert.Equal("não pertence ao usuário do Worker", ReferenciaDoTokenDeLongaDuracao.Conferir(1001, regular0600, 64, 1000));
        // O tipo é conferido antes do dono: um FIFO de outro usuário diz que é FIFO.
        Assert.Equal("é um FIFO", ReferenciaDoTokenDeLongaDuracao.Conferir(0, 0x1000 | 0x180, 0, 1000));
        Assert.Equal("permissão diferente de 0600", ReferenciaDoTokenDeLongaDuracao.Conferir(1000, 0x8000 | 0x9C0, 64, 1000));
        Assert.Equal($"arquivo maior que {ReferenciaDoTokenDeLongaDuracao.TamanhoMaximo} bytes",
            ReferenciaDoTokenDeLongaDuracao.Conferir(1000, regular0600, ReferenciaDoTokenDeLongaDuracao.TamanhoMaximo + 1, 1000));
    }

    [Fact]
    public void PermissaoDiferenteDe0600EArquivoGrandeSaoRecusados()
    {
        var aberta = Referencia(Valida);
        File.SetUnixFileMode(aberta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Assert.Equal("permissão diferente de 0600", Ler(aberta));
        File.SetUnixFileMode(aberta, UnixFileMode.UserRead);
        Assert.Equal("permissão diferente de 0600", Ler(aberta));

        var grande = Referencia(Valida.Replace(Token, new string('a', ReferenciaDoTokenDeLongaDuracao.TamanhoMaximo)));
        Assert.Equal($"arquivo maior que {ReferenciaDoTokenDeLongaDuracao.TamanhoMaximo} bytes", Ler(grande));
    }

    // Um FIFO 0600 sem escritor não pode prender a leitura nem a admissão da conta (achado da E75).
    [Fact]
    public async Task FifoSemEscritorEhRecusadoSemBloquearAAdmissao()
    {
        var fifo = Path.Combine(pasta, "referencia.json");
        Assert.Equal(0, mkfifo(fifo, 0x180));
        Assert.Equal("é um FIFO", Ler(fifo));

        var (contas, cli) = Contas(fifo, Credencial(Inicio.AddHours(3)));
        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Admitir(contas, true));
        Assert.StartsWith(ControleDeContas.AguardandoRenovacao, recusa.Message);
        Assert.Contains("é um FIFO", recusa.Message);
        Assert.Equal(0, cli.Execucoes);
    }

    // ---- JSON estrito

    [Theory]
    [InlineData("""{"token":"a","token":"b","venceEm":"2027-12-21T00:00:00Z"}""", "JSON com chave repetida")]
    [InlineData("""{"token":"a","tok\u0065n":"b","venceEm":"2027-12-21T00:00:00Z"}""", "JSON com chave repetida")]
    [InlineData("""{"token":"a","venceEm":"2027-12-21T00:00:00Z","x":[{"y":1,"y":2}]}""", "JSON com chave repetida")]
    [InlineData("""{"venceEm":"2027-12-21T00:00:00Z"}""", "campo token ausente")]
    [InlineData("""{"token":"a"}""", "campo venceEm ausente")]
    [InlineData("""{"token":512,"venceEm":"2027-12-21T00:00:00Z"}""", "campo token não é texto")]
    [InlineData("""{"token":"a","venceEm":1798243200000}""", "campo venceEm não é texto")]
    [InlineData("""{"token":"","venceEm":"2027-12-21T00:00:00Z"}""", "campo token vazio ou com espaço")]
    [InlineData("""{"token":"a b","venceEm":"2027-12-21T00:00:00Z"}""", "campo token vazio ou com espaço")]
    [InlineData("""{"token":"a","venceEm":"2027-12-21T00:00:00Z","outro":1}""", "JSON com campo desconhecido")]
    [InlineData("""["token"]""", "JSON não é um objeto")]
    [InlineData("""{"token":"a",}""", "JSON inválido")]
    [InlineData("""{"token":"a"/*x*/,"venceEm":"2027-12-21T00:00:00Z"}""", "JSON inválido")]
    [InlineData("", "JSON inválido")]
    public void JsonForaDoFormatoEhRecusado(string conteudo, string motivo) => Assert.Equal(motivo, Ler(Referencia(conteudo)));

    // Texto que não decodifica (substituto isolado por escape, bytes fora do UTF-8), em nome ou valor, em qualquer nível, recusa com
    // motivo próprio em vez de "leitura falhou" e sem citar o conteúdo.
    [Theory]
    [InlineData("""{"token":"abc\uD800def","venceEm":"2027-12-21T00:00:00Z"}""")]
    [InlineData("""{"token":"abc\uDC00","venceEm":"2027-12-21T00:00:00Z"}""")]
    [InlineData("""{"token":"a","venceEm":"2027-12-21T00:00:00Z\uD800"}""")]
    [InlineData("""{"tok\uD800en":"a","venceEm":"2027-12-21T00:00:00Z"}""")]
    [InlineData("""{"token":"a","venceEm":"2027-12-21T00:00:00Z","x":[{"y":"\uDBFF"}]}""")]
    public void EscapeUnicodeInvalidoEhRecusadoComMotivo(string conteudo) =>
        Assert.Equal("JSON com texto inválido (UTF-8 ou escape Unicode)", Ler(Referencia(conteudo)));

    [Fact]
    public void BytesForaDoUtf8SaoRecusadosComMotivo()
    {
        var inicio = "{\"token\":\"a"u8.ToArray();
        var fim = "\",\"venceEm\":\"2027-12-21T00:00:00Z\"}"u8.ToArray();
        foreach (byte[] invalido in new[] { new byte[] { 0xFF }, [0xC3], [0xED, 0xA0, 0x80], [0xC0, 0xAF] })
            Assert.Equal("JSON com texto inválido (UTF-8 ou escape Unicode)", Ler(Referencia([.. inicio, .. invalido, .. fim])));
    }

    // Na admissão, o mesmo motivo seguro vira espera da conta, sem o token.
    [Fact]
    public async Task EscapeInvalidoNoTokenViraEsperaComMotivoSeguro()
    {
        var referencia = Referencia($$"""{"token":"{{Token}}\uD800","venceEm":"2027-12-21T00:00:00Z"}""");
        var (contas, cli) = Contas(referencia, Credencial(Inicio.AddHours(3)));
        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Admitir(contas, true));
        Assert.Equal($"{ControleDeContas.AguardandoRenovacao} da conta Claude: referência do token de longa duração recusada: " +
            "JSON com texto inválido (UTF-8 ou escape Unicode)", recusa.Message);
        Assert.Equal(Inicio + ControleDeContas.ReleituraDaReferencia, recusa.DisponivelEm);
        Assert.DoesNotContain(Token, recusa.ToString());
        Assert.Equal(0, cli.Execucoes);
    }

    [Theory]
    [InlineData("23:59")]
    [InlineData("2027-12-21")]
    [InlineData("2027-12-21T23:59:00")]
    [InlineData("2027-12-21T23:59Z")]
    [InlineData("2027-12-21 23:59:00Z")]
    [InlineData("2027-12-21T00:00:00Z\\n")]
    [InlineData("2027-12-21T00:00:00Z\\r\\n")]
    [InlineData("2027-12-21T00:00:00Z ")]
    [InlineData(" 2027-12-21T00:00:00Z")]
    [InlineData("\\n2027-12-21T00:00:00Z")]
    [InlineData("2027-12-21T00:00:00+01:00\\n")]
    [InlineData("\u0662\u0660\u0662\u0667-12-21T00:00:00Z")]
    public void VenceEmSemDataHoraOuFusoEhRecusado(string venceEm) =>
        Assert.StartsWith("campo venceEm sem data, hora e fuso completos", Ler(Referencia($$"""{"token":"a","venceEm":"{{venceEm}}"}""")));

    [Theory]
    [InlineData("9999-12-31T23:59:59-14:00")]
    [InlineData("0001-01-01T00:00:00+01:00")]
    [InlineData("2027-13-01T00:00:00Z")]
    [InlineData("2027-02-30T00:00:00Z")]
    public void VenceEmForaDoIntervaloEhRecusado(string venceEm) =>
        Assert.Equal("campo venceEm fora do intervalo de datas válidas", Ler(Referencia($$"""{"token":"a","venceEm":"{{venceEm}}"}""")));

    [Fact]
    public void VenceEmComFusoDiferenteDeUtcEhAceito()
    {
        Assert.Null(ReferenciaDoTokenDeLongaDuracao.Ler(Referencia("""{"token":"a","venceEm":"2027-12-21T08:30:00.5-03:00"}"""), out var lido));
        Assert.Equal(new DateTimeOffset(2027, 12, 21, 11, 30, 0, 500, TimeSpan.Zero), lido!.VenceEm.ToUniversalTime());
    }

    // O vencimento do login do host fora do intervalo do DateTimeOffset não derruba a conferência (achado da E75).
    [Fact]
    public void ExpiresAtForaDoIntervaloRecusaAConferenciaSemExcecaoNaoTratada()
    {
        var origem = Path.Combine(pasta, "cred-fora.json");
        File.WriteAllText(origem, "{\"claudeAiOauth\":{\"accessToken\":\"acesso\",\"expiresAt\":" + long.MaxValue + "}}");
        var erro = Assert.Throws<CredencialDoSandboxInsuficienteException>(() => CredencialMinima.DoClaude(origem, Inicio, TimeSpan.Zero));
        Assert.Contains("fora do intervalo", erro.Message);
        Assert.Contains("fora do intervalo", Sandbox(null, origem, new CliFalsa()).Conferir(AgentKind.Claude)!.Motivo);
    }

    // ---- configuração

    [Fact]
    public void OpcaoSoValeParaOClaudeComCaminhoAbsoluto()
    {
        var lidas = OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("Provedores:Claude:ReferenciaDoTokenDeLongaDuracao", "/etc/dante/token.json")), "/home/u");
        Assert.Equal("/etc/dante/token.json", lidas.Provedores[AgentKind.Claude].ReferenciaDoTokenDeLongaDuracao);
        Assert.Null(OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("Provedores:Claude:PrazoMaximoMinutos", "45")), "/home/u")
            .Provedores[AgentKind.Claude].ReferenciaDoTokenDeLongaDuracao);

        var codex = Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(
            ("Provedores:Codex:NomeDoExecutavel", "codex"), ("Provedores:Codex:ReferenciaDoTokenDeLongaDuracao", "/etc/dante/token.json")), "/home/u"));
        Assert.Contains("só vale para o perfil do Claude", codex.Message);
        Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(
            ("Provedores:Claude:ReferenciaDoTokenDeLongaDuracao", "token.json")), "/home/u"));
        Assert.Throws<ArgumentException>(() => OpcoesSandboxDeSo.DaConfiguracao(Configuracao(("Provedores:Claude:Credencial", "Nenhuma"),
            ("Provedores:Claude:ReferenciaDoTokenDeLongaDuracao", "/etc/dante/token.json")), "/home/u"));
    }

    // ---- admissão, recuperação e painel

    // Sem a referência, a admissão e a renovação são as da AD-141: o login curto é renovado antes de despachar, e nada é avisado.
    [Fact]
    public async Task SemReferenciaAAdmissaoEARenovacaoSaoAsDaAd141()
    {
        var origem = Credencial(Inicio.AddMinutes(30));
        var cli = new CliFalsa { AoExecutar = () => GravarCredencial(origem, Inicio.AddHours(8), "acesso-novo") };
        var sandbox = Sandbox(null, origem, cli);
        var recusa = sandbox.Conferir(AgentKind.Claude)!;
        Assert.True(recusa.RenovavelNoHost);
        Assert.Contains("Renove o login no host", recusa.Motivo);
        Assert.Null(sandbox.Aviso(AgentKind.Claude));

        var contas = Contas(sandbox);
        using (await Admitir(contas, true)) { }
        Assert.Equal(1, cli.Execucoes);
        Assert.All(contas.Situacao(), c => Assert.Null(c.AvisoDaCredencial));
    }

    // Recusada, a referência vira espera da conta com o motivo, sem trocar o refresh token; corrigido o arquivo, a releitura no
    // intervalo limitado devolve a conta sozinha.
    [Fact]
    public async Task ReferenciaRecusadaEsperaSemRenovarEVoltaSozinhaQuandoCorrigida()
    {
        var referencia = Referencia("""{"token":"a","token":"b","venceEm":"2027-12-21T00:00:00Z"}""");
        var origem = Credencial(Inicio.AddMinutes(30));
        var (contas, cli) = Contas(referencia, origem, () => GravarCredencial(origem, Inicio.AddHours(8), "acesso-novo"));
        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Admitir(contas, true));
        Assert.Equal($"{ControleDeContas.AguardandoRenovacao} da conta Claude: referência do token de longa duração recusada: JSON com chave repetida",
            recusa.Message);
        Assert.Equal(Inicio + ControleDeContas.ReleituraDaReferencia, recusa.DisponivelEm);
        Assert.Equal(0, cli.Execucoes);
        Assert.Equal("referência do token de longa duração recusada: JSON com chave repetida",
            contas.Situacao().Single(c => c.Conta == AgentKind.Claude).AvisoDaCredencial);
        // Leitura e escrita sem credencial não dependem da referência.
        using (await Admitir(contas, false)) { }

        File.WriteAllText(referencia, Valida);
        relogio.Avancar(ControleDeContas.ReleituraDaReferencia);
        // Válida, vale a regra de sempre do login: renovado antes de despachar.
        using (await Admitir(contas, true)) { }
        Assert.Equal(1, cli.Execucoes);
    }

    // A referência trocada por uma inválida durante a renovação do login: a reconferência depois da troca também espera o minuto da
    // releitura (AD-169), não a reconsulta de 5 minutos, e não renova de novo.
    [Fact]
    public async Task ReferenciaTrocadaDuranteARenovacaoEsperaAReleitura()
    {
        var referencia = Referencia(Valida);
        var origem = Credencial(Inicio.AddMinutes(30));
        var (contas, cli) = Contas(referencia, origem, () =>
        {
            GravarCredencial(origem, Inicio.AddHours(8), "acesso-novo");
            File.WriteAllText(referencia, """{"token":"a"}""");
        });
        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Admitir(contas, true));
        Assert.Equal($"{ControleDeContas.AguardandoRenovacao} da conta Claude: referência do token de longa duração recusada: campo venceEm ausente",
            recusa.Message);
        Assert.Equal(Inicio + ControleDeContas.ReleituraDaReferencia, recusa.DisponivelEm);
        Assert.Equal(1, cli.Execucoes);

        File.WriteAllText(referencia, Valida);
        relogio.Avancar(ControleDeContas.ReleituraDaReferencia);
        using (await Admitir(contas, true)) { }
        Assert.Equal(1, cli.Execucoes);
    }

    // A mesma classe pelas três conferências do ControleDeContas: a primeira, a seguinte a uma renovação e a seguinte à leitura de
    // cota do host sem renovação própria. Recusa não renovável no host espera a releitura em todas.
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task ReconferenciaNaoRenovavelEsperaAReleituraEmQualquerCaminho(bool? renovacao)
    {
        var credencial = new CredencialEmSequencia(renovacao,
            new CredencialInsuficiente("login perto do vencimento", Inicio.AddMinutes(2)),
            new CredencialInsuficiente("referência do token de longa duração recusada: é um FIFO", null, RenovavelNoHost: false));
        var contas = Contas(credencial);
        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Admitir(contas, true));
        Assert.Equal($"{ControleDeContas.AguardandoRenovacao} da conta Claude: referência do token de longa duração recusada: é um FIFO", recusa.Message);
        Assert.Equal(Inicio + ControleDeContas.ReleituraDaReferencia, recusa.DisponivelEm);
        Assert.Equal(2, credencial.Conferencias);
    }

    // Validade conferida como a do login: a referência que vence antes da sessão espera; o painel avisa 15 dias antes.
    [Fact]
    public async Task ValidadeEAvisoDeVencimentoNoPainel()
    {
        var referencia = Referencia(Vencendo(Inicio.AddMinutes(30)));
        var (contas, cli) = Contas(referencia, Credencial(Inicio.AddHours(3)));
        var recusa = await Assert.ThrowsAsync<ContaIndisponivelException>(() => Admitir(contas, true));
        Assert.Contains("o token de longa duração vence em", recusa.Message);
        Assert.Equal(0, cli.Execucoes);

        File.WriteAllText(referencia, Vencendo(Inicio.AddDays(20)));
        Assert.Null(contas.Situacao().Single(c => c.Conta == AgentKind.Claude).AvisoDaCredencial);
        using (await Admitir(contas, true)) { }

        File.WriteAllText(referencia, Vencendo(Inicio.AddDays(15)));
        Assert.Equal("token de longa duração vence em 15 dias (2027-01-09)", contas.Situacao().Single(c => c.Conta == AgentKind.Claude).AvisoDaCredencial);
        File.WriteAllText(referencia, Vencendo(Inicio.AddHours(20)));
        Assert.Equal("token de longa duração vence em 1 dia (2026-12-26)", contas.Situacao().Single(c => c.Conta == AgentKind.Claude).AvisoDaCredencial);
        File.WriteAllText(referencia, Vencendo(Inicio.AddDays(-1)));
        Assert.Equal("token de longa duração vencido em 2026-12-24", contas.Situacao().Single(c => c.Conta == AgentKind.Claude).AvisoDaCredencial);
        Assert.Null(contas.Situacao().Single(c => c.Conta == AgentKind.Codex).AvisoDaCredencial);
    }

    // O token nunca aparece em log, motivo, exceção nem aviso, em nenhuma das recusas (o ledger: EsperaGravadaNoLedgerTemOMotivoESemOToken).
    [Fact]
    public async Task TokenNaoApareceEmLogMotivoExcecaoNemAviso()
    {
        var logger = new LoggerQueCaptura();
        var referencia = Path.Combine(pasta, "referencia.json");
        var sandbox = Sandbox(referencia, Credencial(Inicio.AddHours(3)), new CliFalsa(), logger);
        var contas = Contas(sandbox);
        var textos = new List<string>();
        string[] conteudos =
        [
            $$"""{"token":"{{Token}}","token":"{{Token}}","venceEm":"2027-12-21T00:00:00Z"}""",
            $$"""{"token":"{{Token}}","venceEm":"23:59"}""",
            $$"""{"token":"{{Token}}","venceEm":"9999-12-31T23:59:59-14:00"}""",
            $$"""{"token":"{{Token}}","venceEm":"2027-12-21T00:00:00Z","{{Token}}":1}""",
            $$"""{"token":"{{Token}}" "venceEm":"2027-12-21T00:00:00Z"}""",
            $$"""{"token":{{Token}},"venceEm":"2027-12-21T00:00:00Z"}""",
            Vencendo(Inicio.AddMinutes(10)),
            Vencendo(Inicio.AddDays(3))
        ];
        foreach (var conteudo in conteudos)
        {
            File.Delete(referencia);
            Referencia(conteudo, referencia);
            textos.Add(ReferenciaDoTokenDeLongaDuracao.Ler(referencia, out var lido) ?? lido!.ToString());
            textos.Add(sandbox.Conferir(AgentKind.Claude)?.Motivo ?? "");
            textos.Add(sandbox.Aviso(AgentKind.Claude) ?? "");
            try
            {
                using (await Admitir(contas, true)) { }
            }
            catch (ContaIndisponivelException exception)
            {
                textos.Add(exception.ToString());
            }
            relogio.Avancar(ControleDeContas.ReleituraDaReferencia);
        }
        Assert.NotEmpty(logger.Mensagens);
        Assert.All(textos.Concat(logger.Mensagens), texto => Assert.DoesNotContain(Token, texto));
    }

    // Pela fila (DANTE_TEST_POSTGRES): o executor admite a escrita do Claude com a referência recusada; o processador devolve o
    // trabalho com o motivo seguro no ledger (ultimo_erro), sem contar tentativa, e nenhuma tabela do banco guarda o token fictício.
    [PostgreSqlFact]
    public async Task EsperaGravadaNoLedgerTemOMotivoESemOToken()
    {
        await using var banco = await FilaAsync();
        // A fila fica no relógio do sistema, o mesmo do processador: o lease gravado pelo relógio manual (fixo no meio do dia) já
        // estaria vencido para o heartbeat depois desse horário, e a posse perdida descartaria a devolução. Conta e sandbox seguem
        // no relógio manual, que não fica atrás do relógio do sistema: a espera gravada (agora + ReleituraDaReferencia) precisa estar
        // no futuro para a fila. Atrás dele, ela já estaria vencida, o trabalho seria reivindicado de novo sem parar e o
        // encerramento do processador devolveria a reivindicação em andamento como "etapa sem resultado", apagando o motivo.
        var atraso = DateTimeOffset.UtcNow - relogio.GetUtcNow();
        if (atraso > TimeSpan.Zero) relogio.Avancar(atraso);
        await using var provider = Provider(banco.ConnectionString);
        var logger = new LoggerQueCaptura();
        var referencia = Referencia($$"""{"token":"{{Token}}","token":"{{Token}}","venceEm":"2027-12-21T00:00:00Z"}""");
        var contas = Contas(Sandbox(referencia, Credencial(relogio.GetUtcNow().AddHours(3)), new CliFalsa(), logger));
        var recusas = new List<string>();
        var executor = new ExecutorDeTeste(async (_, _, token) =>
        {
            try
            {
                using var vaga = await Task.Run(() => contas.OcuparAsync(AgentKind.Claude, true, conferirCota: false, token))
                    .WaitAsync(Limite, token);
            }
            catch (ContaIndisponivelException exception)
            {
                lock (recusas) recusas.Add(exception.ToString());
                throw;
            }
        });
        var processador = CriarProcessador(provider, Processador(), Rapidas, executor);
        await processador.StartAsync(CancellationToken.None);
        const string motivo = "referência do token de longa duração recusada: JSON com chave repetida";
        try
        {
            var chave = "referencia-" + Guid.NewGuid().ToString("N");
            await CriarAsync(provider, chave);
            await Eventually(async () => (await TrabalhoAsync(provider, chave)).UltimoErro?.Contains(motivo, StringComparison.Ordinal)
                == true, TimeSpan.FromSeconds(20));
            var trabalho = await TrabalhoAsync(provider, chave);
            Assert.Equal($"{ControleDeContas.AguardandoRenovacao} da conta Claude: {motivo}", trabalho.UltimoErro);
        }
        finally
        {
            await processador.StopAsync(CancellationToken.None);
        }
        // O ledger inteiro, todas as tabelas de todos os esquemas da aplicação, serializado como texto.
        await using var conexao = new Npgsql.NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new Npgsql.NpgsqlCommand("""
            SELECT coalesce(string_agg(query_to_xml(format('SELECT * FROM %I.%I', table_schema, table_name), true, false, '')::text, ''), '')
            FROM information_schema.tables
            WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog', 'information_schema')
            """, conexao);
        var ledger = (string)(await comando.ExecuteScalarAsync())!;
        Assert.Contains("JSON com chave repetida", ledger);
        Assert.DoesNotContain(Token, ledger);
        Assert.NotEmpty(recusas);
        Assert.All(recusas.Concat(logger.Mensagens), texto => Assert.DoesNotContain(Token, texto));
    }

    // Cada mudança da recusa vai ao log uma vez, com o motivo; a volta da referência também.
    [Fact]
    public void DiagnosticoNoLogSoQuandoAReferenciaMuda()
    {
        var logger = new LoggerQueCaptura();
        var referencia = Referencia("""{"token":"a"}""");
        var sandbox = Sandbox(referencia, Credencial(Inicio.AddHours(3)), new CliFalsa(), logger);
        sandbox.Conferir(AgentKind.Claude);
        sandbox.Conferir(AgentKind.Claude);
        File.WriteAllText(referencia, Valida);
        Assert.Null(sandbox.Conferir(AgentKind.Claude));
        Assert.Null(sandbox.Conferir(AgentKind.Claude));
        Assert.Equal(2, logger.Mensagens.Count);
        Assert.Contains("campo venceEm ausente", logger.Mensagens[0]);
        Assert.Contains("voltou a valer", logger.Mensagens[1]);
    }

    // ---- apoio

    // Toda leitura e toda admissão rodam em outra tarefa com tempo-limite: uma regressão que bloqueie (FIFO sem escritor) falha o
    // teste em vez de prender a suíte. A parte síncrona da admissão também fica dentro do Task.Run.
    private static readonly TimeSpan Limite = TimeSpan.FromSeconds(5);

    private static string Ler(string caminho)
    {
        var leitura = Task.Run(() => ReferenciaDoTokenDeLongaDuracao.Ler(caminho, out _) ?? "aceita");
        Assert.True(leitura.Wait(Limite), $"a leitura de {caminho} bloqueou");
        return leitura.Result;
    }

    private static Task<IDisposable> Admitir(ControleDeContas contas, bool escrita) =>
        Task.Run(() => contas.OcuparAsync(AgentKind.Claude, escrita, conferirCota: false, default)).WaitAsync(Limite);

    private string Referencia(string conteudo, string? caminho = null) => Referencia(System.Text.Encoding.UTF8.GetBytes(conteudo), caminho);

    private string Referencia(byte[] conteudo, string? caminho = null)
    {
        caminho ??= Path.Combine(pasta, "ref-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        using (var arquivo = new FileStream(caminho, new FileStreamOptions
               {
                   Mode = FileMode.CreateNew, Access = FileAccess.Write,
                   UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
               }))
            arquivo.Write(conteudo);
        return caminho;
    }

    private static string Vencendo(DateTimeOffset vence) =>
        $$"""{"token":"{{Token}}","venceEm":"{{vence.UtcDateTime:yyyy-MM-ddTHH:mm:ss}}Z"}""";

    private string Credencial(DateTimeOffset vence)
    {
        var caminho = Path.Combine(pasta, ".claude", ".credentials.json");
        Directory.CreateDirectory(Path.GetDirectoryName(caminho)!);
        GravarCredencial(caminho, vence, "acesso-antigo");
        return caminho;
    }

    private static void GravarCredencial(string caminho, DateTimeOffset vence, string acesso) =>
        File.WriteAllText(caminho, new JsonObject
        {
            ["claudeAiOauth"] = new JsonObject
            {
                ["accessToken"] = acesso, ["refreshToken"] = "refresh-de-teste", ["expiresAt"] = vence.ToUnixTimeMilliseconds(),
                ["scopes"] = new JsonArray("user:inference")
            }
        }.ToJsonString());

    private SandboxDeSo Sandbox(string? referencia, string origem, CliFalsa cli, ILogger? logger = null) => new(new OpcoesSandboxDeSo
    {
        RaizDoEstado = "/tmp/dante-sb", HomeDoHost = pasta,
        Provedores = new Dictionary<AgentKind, PerfilDeSandboxDoProvedor>
        {
            [AgentKind.Claude] = OpcoesSandboxDeSo.PerfilDoClaude(pasta) with
            {
                OrigemDaCredencial = origem, ReferenciaDoTokenDeLongaDuracao = referencia
            }
        }
    }, new ResolvedorFixo("/usr/bin/true"), relogio, logger, _ => Task.FromResult<IReadOnlyCollection<string>>([]),
        renovacao: new RenovacaoDoLoginDoClaude(executar: cli.ExecutarAsync));

    private (ControleDeContas Contas, CliFalsa Cli) Contas(string? referencia, string origem, Action? aoRenovar = null)
    {
        var cli = new CliFalsa { AoExecutar = aoRenovar };
        return (Contas(Sandbox(referencia, origem, cli)), cli);
    }

    private ControleDeContas Contas(ICredencialDoAgente credencial) =>
        new(new Dictionary<AgentKind, OpcoesDaConta> { [AgentKind.Claude] = new(2), [AgentKind.Codex] = new(1) }, new SemCota(),
            credencial, relogio);

    private static IConfiguration Configuracao(params (string Chave, string Valor)[] valores) =>
        new ConfigurationBuilder().AddInMemoryCollection(valores.Select(v => KeyValuePair.Create(v.Chave, (string?)v.Valor))).Build();

    // CLI do Claude simulada na renovação: conta as trocas e grava o login novo quando o teste pede.
    private sealed class CliFalsa
    {
        private int execucoes;
        public Action? AoExecutar { get; init; }
        public int Execucoes => execucoes;

        public Task<int> ExecutarAsync(ProcessStartInfo inicio, TimeSpan prazo, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref execucoes);
            AoExecutar?.Invoke();
            return Task.FromResult(AoExecutar is null ? 1 : 0);
        }
    }

    // Devolve as recusas na ordem dada e depois nada; a renovação responde o que o teste pede.
    private sealed class CredencialEmSequencia(bool? renovacao, params CredencialInsuficiente[] recusas) : ICredencialDoAgente
    {
        private int conferencias;
        public int Conferencias => conferencias;

        public CredencialInsuficiente? Conferir(AgentKind agente)
        {
            var i = Interlocked.Increment(ref conferencias) - 1;
            return i < recusas.Length ? recusas[i] : null;
        }

        public Task<bool?> RenovarAsync(AgentKind agente, CancellationToken cancellationToken) => Task.FromResult(renovacao);
    }

    // As admissões acima não conferem cota.
    private sealed class SemCota : IUsageQuotaReader
    {
        public Task<UsageReport> ReadAsync(AgentKind agent, CancellationToken cancellationToken = default) =>
            throw new UsageQueryException(UsageQueryFailure.Timeout, "sem leitura");
    }

    private sealed class LoggerQueCaptura : ILogger
    {
        public List<string> Mensagens { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Mensagens) Mensagens.Add(formatter(state, exception) + exception);
        }
    }

    [DllImport("libc", SetLastError = true)] private static extern int mkfifo(string path, uint mode);
}
