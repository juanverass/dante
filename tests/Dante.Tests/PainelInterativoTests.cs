using System.Text.Json;
using Dante.Application.Supervisao;
using Dante.Cli.Painel;

namespace Dante.Tests;

// #369 (AD-100): o painel é só um cliente da supervisão. Aqui, sem Worker: desenho, teclas, confirmações e recusas. Contra os
// comandos reais, RoteiroPelaFilaEndToEndTests.Painel.
public sealed class PainelInterativoTests
{
    private const string Hash = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

    [Theory]
    [InlineData(80, 24)]
    [InlineData(40, 8)]
    [InlineData(200, 60)]
    public void DesenhoCabeNoTerminalENaoObedeceAoTextoDeFora(int largura, int altura)
    {
        var hostil = "\u001b[2J\u001b]0;x\u0007titulo\r\n\u202etexto " + new string('x', 300);
        var linhas = Enumerable.Range(0, 50).Select(i => new LinhaDoPainel($"@p{i}", [$"@p{i}", hostil, hostil, hostil, hostil, hostil], default)).ToArray();
        foreach (var secao in Enum.GetValues<SecaoDoPainel>())
        {
            var tela = TelaDoPainel.Desenhar(new EstadoDoPainel { Secao = secao, Linhas = linhas, Selecionada = 49, Aviso = hostil, Contas = hostil },
                largura, altura);
            Assert.True(tela.Count <= altura, $"{tela.Count} linhas em {altura}");
            Assert.Contains(tela, l => l.StartsWith("\u001b[7m @p"));
            foreach (var linha in tela)
            {
                // Só as cores do próprio painel; nada do texto vira sequência, quebra ou inversão de direção.
                var semCor = System.Text.RegularExpressions.Regex.Replace(linha, "\u001b\\[[0-9;]*m", "");
                Assert.DoesNotContain(semCor, c => char.IsControl(c) || c == '\u202e');
                Assert.True(semCor.Length <= largura, $"{semCor.Length} > {largura}");
            }
        }
    }

    [Fact]
    public async Task AprovarExigeOHashDigitadoESoExecutaDepoisDeAprovado()
    {
        var worker = new WorkerFalso();
        worker.Responder("acoes", new[] { new { id = "1f0c9a52-0000-4000-8000-000000000001", estado = "Pendente", descricao = "Abrir PR", hash = Hash, alvo = "@app" } });
        var terminal = new TerminalFalso();
        var painel = new PainelInterativo(worker.EnviarAsync, terminal);
        await painel.TratarAsync(Tecla('5'), default);
        Assert.Equal("Ação", painel.Estado.Atual!.Colunas[0]);

        foreach (var digitado in new[] { null, "", Hash[..11], "000000000000" })
        {
            terminal.Respostas.Enqueue(digitado);
            await painel.TratarAsync(Tecla('a'), default);
        }
        Assert.DoesNotContain(worker.Comandos, c => c[0] is "aprovar" or "executar");

        terminal.Respostas.Enqueue(Hash[..12].ToUpperInvariant());
        worker.Recusar("aprovar", "O pedido expirou.");
        await painel.TratarAsync(Tecla('a'), default);
        Assert.Equal("O pedido expirou.", painel.Estado.Aviso);
        Assert.DoesNotContain(worker.Comandos, c => c[0] == "executar");

        terminal.Respostas.Enqueue(Hash[..12]);
        worker.Responder("aprovar", new { });
        worker.Responder("executar", new { });
        await painel.TratarAsync(Tecla('a'), default);
        Assert.Equal(["aprovar", "executar"], worker.Comandos.Where(c => c[0] is "aprovar" or "executar").TakeLast(2).Select(c => c[0]));
        Assert.Equal(Hash, worker.Comandos.Last(c => c[0] == "aprovar")[2]);
    }

    [Fact]
    public async Task AutorizacaoPropostaSoValeDepoisDeMostradaEConfirmada()
    {
        var worker = new WorkerFalso();
        worker.Responder("projetos", new[] { new { alias = "@app", validacao = true } });
        worker.Responder("autorizacao-propor", new { id = "1f0c9a52-0000-4000-8000-000000000002", hash = Hash, alias = "@app" });
        worker.Responder("autorizacao-confirmar", new { });
        var terminal = new TerminalFalso();
        var painel = new PainelInterativo(worker.EnviarAsync, terminal);
        await painel.TratarAsync(Tecla('1'), default);
        Assert.Contains("pronto para autorizar", painel.Estado.Atual!.Colunas);

        foreach (var r in new[] { "eng", "2", "5", "7", "todas", "nao" }) terminal.Respostas.Enqueue(r);
        await painel.TratarAsync(Tecla('a'), default);
        Assert.Equal(["autorizacao-propor", "@app", "eng", "2", "5", "7", "todas"], worker.Comandos.Last(c => c[0] == "autorizacao-propor"));
        Assert.Contains(Hash, Assert.Single(terminal.Textos));
        Assert.DoesNotContain(worker.Comandos, c => c[0] == "autorizacao-confirmar");

        foreach (var r in new[] { "eng", "2", "5", "7", "todas", Hash[..12] }) terminal.Respostas.Enqueue(r);
        await painel.TratarAsync(Tecla('a'), default);
        Assert.Equal(Hash, worker.Comandos.Last(c => c[0] == "autorizacao-confirmar")[2]);
        // Desistir no meio não envia nada.
        var antes = worker.Comandos.Count(c => c[0] == "autorizacao-propor");
        terminal.Respostas.Enqueue("eng");
        terminal.Respostas.Enqueue(null);
        await painel.TratarAsync(Tecla('a'), default);
        Assert.Equal(antes, worker.Comandos.Count(c => c[0] == "autorizacao-propor"));
    }

    [Fact]
    public async Task SemWorkerATelaEsvaziaENenhumaAcaoSai()
    {
        var worker = new WorkerFalso();
        worker.Responder("execucoes", new[] { new { codigo = "E1", estado = "EmExecucao" }, new { codigo = "E2", estado = "EmExecucao" } });
        var terminal = new TerminalFalso();
        var painel = new PainelInterativo(worker.EnviarAsync, terminal);
        await painel.TratarAsync(Tecla('4'), default);
        await painel.TratarAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false), default);
        Assert.Equal("E2", painel.Estado.Atual!.Chave);
        // A lista muda e a seleção continua no mesmo item.
        worker.Responder("execucoes", new[] { new { codigo = "E2", estado = "EmExecucao" } });
        await painel.AtualizarAsync(default);
        Assert.Equal("E2", painel.Estado.Atual!.Chave);

        terminal.Respostas.Enqueue("s");
        await painel.TratarAsync(Tecla('c'), default);
        Assert.DoesNotContain(worker.Comandos, c => c[0] == "cancelar");

        worker.Fora = true;
        await painel.AtualizarAsync(default);
        Assert.False(painel.Estado.Conectado);
        Assert.Empty(painel.Estado.Linhas);
        Assert.StartsWith("Canal local indisponível", painel.Estado.Aviso);
        terminal.Respostas.Enqueue("sim");
        await painel.TratarAsync(Tecla('c'), default);
        Assert.DoesNotContain(worker.Comandos, c => c[0] == "cancelar");
        Assert.Contains(TelaDoPainel.Desenhar(painel.Estado, 80, 24), l => l.Contains("Sem resposta do Worker"));
        worker.Fora = false;
        await painel.AtualizarAsync(default);
        Assert.Single(painel.Estado.Linhas);
        Assert.False(await painel.TratarAsync(Tecla('q'), default));
    }

    internal static ConsoleKeyInfo Tecla(char c) => new(c, char.IsAsciiLetter(c) ? Enum.Parse<ConsoleKey>(char.ToUpperInvariant(c).ToString())
        : ConsoleKey.D0 + (c - '0'), false, false, false);

    internal sealed class TerminalFalso : ITerminalDoPainel
    {
        public Queue<string?> Respostas { get; } = new();
        public Func<string, string?>? Responder { get; set; }
        public List<string> Textos { get; } = [];
        public (int Largura, int Altura) Tamanho => (100, 30);
        public Task<ConsoleKeyInfo?> TeclaAsync(TimeSpan prazo, CancellationToken cancellationToken) => Task.FromResult<ConsoleKeyInfo?>(Tecla('q'));
        public string? Perguntar(string pergunta) => Responder is { } r ? r(pergunta) : Respostas.Dequeue();
        public void Desenhar(IReadOnlyList<string> linhas) { }
        public void MostrarTexto(string titulo, string texto) => Textos.Add(texto);
    }

    private sealed class WorkerFalso
    {
        private readonly Dictionary<string, RespostaDaSupervisao> respostas = new()
        {
            ["esteira"] = new(0, ProtocoloDaSupervisao.Dados(new { habilitada = true, contas = new[] { new { conta = "Claude", sessoesAtivas = 1, sessoesSimultaneas = 3 } } }))
        };

        public List<string[]> Comandos { get; } = [];
        public bool Fora { get; set; }

        public void Responder<T>(string comando, T dados) => respostas[comando] = new(0, ProtocoloDaSupervisao.Dados(dados));
        public void Recusar(string comando, string erro) => respostas[comando] = new(3, Erro: erro);

        public Task<RespostaDaSupervisao> EnviarAsync(string[] comando, CancellationToken cancellationToken)
        {
            if (Fora) throw new IOException("Proprietário, tipo ou permissões inesperados no caminho do socket local.");
            Comandos.Add(comando);
            return Task.FromResult(respostas.GetValueOrDefault(comando[0]) ?? new(0, ProtocoloDaSupervisao.Dados(Array.Empty<int>())));
        }
    }
}
