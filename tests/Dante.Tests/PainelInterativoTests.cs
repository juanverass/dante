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
    public async Task ResumoDas24HorasCabeEm80Colunas()
    {
        // #478 (AD-153): o pior caso de números ainda cabe inteiro, sem corte, numa tela de 80 colunas.
        var worker = new WorkerFalso();
        worker.Responder("esteira-relatorio", new
        {
            medidoDesde = "2026-12-20T00:00:00+00:00", ociosoComTrabalho = 9999.94, horasIndisponiveis = 24.0,
            total = new { entregues = 999, paradas = 999 }
        });
        var painel = new PainelInterativo(worker.EnviarAsync, new TerminalFalso());
        await painel.AtualizarAsync(default);
        var esperado = "24 h: 999 entregues · 999 paradas · ocioso c/ trab. 9999,9 h · indisp. 24,0 h";
        Assert.Equal(esperado, painel.Estado.Resumo);
        Assert.Contains(worker.Comandos, c => c is ["esteira-relatorio"]);
        var tela = TelaDoPainel.Desenhar(painel.Estado, 80, 24);
        var semCor = tela.Select(l => System.Text.RegularExpressions.Regex.Replace(l, "\u001b\\[[0-9;]*m", "")).ToArray();
        Assert.All(semCor, l => Assert.True(l.Length <= 80, $"{l.Length} > 80"));
        Assert.Equal((" " + esperado).PadRight(80), semCor[2]);

        // Lido uma vez por minuto, não a cada tecla; sem relatório (Worker antigo, recusa), a linha fica vazia.
        var pedidos = worker.Comandos.Count(c => c[0] == "esteira-relatorio");
        await painel.AtualizarAsync(default);
        Assert.Equal(pedidos, worker.Comandos.Count(c => c[0] == "esteira-relatorio"));
        worker.Recusar("esteira-relatorio", "comando desconhecido");
        Assert.Equal("", await new DadosDoPainel(worker.EnviarAsync).ResumoAsync(default));
        worker.Responder("esteira-relatorio", new { medidoDesde = (string?)null });
        Assert.Equal("24 h: sem medição", await new DadosDoPainel(worker.EnviarAsync).ResumoAsync(default));
        worker.Fora = true;
        await painel.AtualizarAsync(default);
        Assert.Equal("", painel.Estado.Resumo);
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
        worker.Responder("operacao-propor", new { id = "1f0c9a52-0000-4000-8000-000000000002", hash = Hash, alias = "@app" });
        worker.Responder("autorizacao-confirmar", new { });
        var terminal = new TerminalFalso();
        var painel = new PainelInterativo(worker.EnviarAsync, terminal);
        await painel.TratarAsync(Tecla('1'), default);
        Assert.Contains("pronto para autorizar", painel.Estado.Atual!.Colunas);

        foreach (var r in new[] { "eng", "4", "2", "todas", "nao" }) terminal.Respostas.Enqueue(r);
        await painel.TratarAsync(Tecla('a'), default);
        Assert.Equal(["operacao-propor", "@app", "eng", "4", "2", "todas"], worker.Comandos.Last(c => c[0] == "operacao-propor"));
        Assert.Contains(Hash, Assert.Single(terminal.Textos));
        Assert.DoesNotContain(worker.Comandos, c => c[0] == "autorizacao-confirmar");

        foreach (var r in new[] { "eng", "4", "2", "todas", Hash[..12] }) terminal.Respostas.Enqueue(r);
        await painel.TratarAsync(Tecla('a'), default);
        Assert.Equal(Hash, worker.Comandos.Last(c => c[0] == "autorizacao-confirmar")[2]);
        // Desistir no meio não envia nada.
        var antes = worker.Comandos.Count(c => c[0] == "operacao-propor");
        terminal.Respostas.Enqueue("eng");
        terminal.Respostas.Enqueue(null);
        await painel.TratarAsync(Tecla('a'), default);
        Assert.Equal(antes, worker.Comandos.Count(c => c[0] == "operacao-propor"));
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

    // #410 (AD-135): ao vivo, a tela só é consultada com evento, reconexão ou a segurança; caída a conexão, consulta na hora e
    // volta ao período curto. Se a consulta falhar, a tela esvazia: nada de dado velho apresentado como atual.
    [Fact]
    public async Task ComEventosConsultaSoQuandoPrecisaECaidaNaoMostraDadoVelho()
    {
        var worker = new WorkerFalso();
        worker.Responder("execucoes", new[] { new { codigo = "E1", estado = "EmExecucao" } });
        var relogio = new EventosAoVivoTests.RelogioFalso(DateTimeOffset.UnixEpoch);
        var eventos = new EventosDoPainel((_, _, _) => throw new IOException());
        var painel = new PainelInterativo(worker.EnviarAsync, new TerminalFalso(), eventos: eventos, relogio: relogio);
        await painel.TratarAsync(Tecla('4'), default);
        int Consultas() => worker.Comandos.Count(c => c[0] == "esteira");
        var antes = Consultas();

        // Sem conexão ainda: período curto.
        await painel.AoTempoAsync(default);
        Assert.Equal(antes, Consultas());
        relogio.Avancar(PainelInterativo.Atualizacao);
        await painel.AoTempoAsync(default);
        Assert.Equal(antes + 1, Consultas());

        // Conectou: consulta uma vez (o que mudou fora dela não veio por evento) e depois só com evento.
        await eventos.ReceberAsync(Quadro(5), default);
        await painel.AoTempoAsync(default);
        Assert.Equal(antes + 2, Consultas());
        Assert.True(painel.Estado.AoVivo);
        Assert.Contains(TelaDoPainel.Desenhar(painel.Estado, 100, 30), l => l.Contains("ao vivo"));
        relogio.Avancar(PainelInterativo.Atualizacao * 3);
        await painel.AoTempoAsync(default);
        Assert.Equal(antes + 2, Consultas());
        await eventos.ReceberAsync(Quadro(6), default);
        await painel.AoTempoAsync(default);
        Assert.Equal(antes + 2, Consultas());
        await eventos.ReceberAsync(Quadro(7, new { sequencia = 7 }), default);
        await painel.AoTempoAsync(default);
        Assert.Equal(antes + 3, Consultas());
        Assert.Equal(7, eventos.Cursor);
        relogio.Avancar(PainelInterativo.SegurancaAoVivo);
        await painel.AoTempoAsync(default);
        Assert.Equal(antes + 4, Consultas());

        // Caiu junto com o Worker: consulta na hora, falha, e a tela esvazia e deixa de dizer ao vivo.
        eventos.Cair();
        worker.Fora = true;
        await painel.AoTempoAsync(default);
        Assert.False(painel.Estado.AoVivo);
        Assert.False(painel.Estado.Conectado);
        Assert.Empty(painel.Estado.Linhas);
        var tela = TelaDoPainel.Desenhar(painel.Estado, 100, 30);
        Assert.DoesNotContain(tela, l => l.Contains("ao vivo") || l.Contains("E1"));
        Assert.Contains(tela, l => l.Contains("Sem resposta do Worker"));

        // Caída só a conexão de eventos: a consulta imediata traz o dado atual, e segue o período curto.
        worker.Fora = false;
        await eventos.ReceberAsync(Quadro(7), default);
        await painel.AoTempoAsync(default);
        Assert.Single(painel.Estado.Linhas);
        var vivo = Consultas();
        eventos.Cair();
        await painel.AoTempoAsync(default);
        Assert.Equal(vivo + 1, Consultas());
        relogio.Avancar(PainelInterativo.Atualizacao);
        await painel.AoTempoAsync(default);
        Assert.Equal(vivo + 2, Consultas());
    }

    // #512 (AD-169): o aviso da credencial da conta (referência do token de longa duração recusada ou perto do vencimento) aparece
    // no cabeçalho, junto da ocupação da conta.
    [Fact]
    public async Task AvisoDaCredencialDaContaApareceNoCabecalho()
    {
        var worker = new WorkerFalso();
        var painel = new PainelInterativo(worker.EnviarAsync, new TerminalFalso());
        worker.Responder("esteira", new { habilitada = true, contas = new object[]
        {
            new { conta = "Claude", sessoesAtivas = 0, sessoesSimultaneas = 2, avisoDaCredencial = "token de longa duração vence em 3 dias (2026-12-28)" },
            new { conta = "Codex", sessoesAtivas = 0, sessoesSimultaneas = 1 }
        } });
        await painel.AtualizarAsync(default);
        Assert.Equal("Claude 0/2 (token de longa duração vence em 3 dias (2026-12-28)) · Codex 0/1", painel.Estado.Contas);
    }

    // Sem resposta do Worker, nada do cabeçalho anterior fica: nem a ocupação das contas e o estado da esteira, nem a hora da
    // última atualização.
    [Fact]
    public async Task QuedaLimpaOCabecalhoEAHoraDaUltimaAtualizacao()
    {
        var worker = new WorkerFalso();
        var painel = new PainelInterativo(worker.EnviarAsync, new TerminalFalso());
        worker.Responder("esteira", new { habilitada = false, contas = new[] { new { conta = "Claude", sessoesAtivas = 2, sessoesSimultaneas = 3 } } });
        await painel.AtualizarAsync(default);
        Assert.Contains("Claude", painel.Estado.Contas);
        Assert.NotNull(painel.Estado.AtualizadoEm);
        var hora = painel.Estado.AtualizadoEm!.Value.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains(TelaDoPainel.Desenhar(painel.Estado, 100, 30), l => l.Contains("esteira desligada") && l.Contains("2/3"));

        worker.Fora = true;
        await painel.AtualizarAsync(default);
        Assert.Equal("", painel.Estado.Contas);
        Assert.Null(painel.Estado.AtualizadoEm);
        var tela = TelaDoPainel.Desenhar(painel.Estado, 100, 30);
        Assert.DoesNotContain(tela, l => l.Contains("Claude") || l.Contains("esteira desligada") || l.Contains(hora));
        Assert.Contains(tela, l => l.Contains("Sem resposta do Worker"));
    }

    // Navegando sem parar (uma tecla atrás da outra, nunca o prazo vencendo), a queda da conexão ainda tira o "ao vivo" e
    // leva à consulta na hora.
    [Fact]
    public async Task TeclasSeguidasNaoEscondemAQuedaDaConexao()
    {
        var worker = new WorkerFalso();
        worker.Responder("projetos", Enumerable.Range(1, 5).Select(i => new { alias = $"p{i}" }).ToArray());
        var queda = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventos = new EventosDoPainel(async (_, receber, token) =>
        {
            await receber(Quadro(1), token);
            await queda.Task.WaitAsync(token);
            throw new IOException("caiu");
        }, TimeSpan.FromMinutes(5));
        int Consultas() => worker.Comandos.Count(c => c[0] == "esteira");
        var terminal = new TerminalDeTeclasSeguidas(eventos, queda, Consultas);
        var painel = new PainelInterativo(worker.EnviarAsync, terminal, eventos: eventos);

        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await painel.ExecutarAsync(limite.Token);
        Assert.Equal(TerminalDeTeclasSeguidas.Total, terminal.Teclas);
        // Ao vivo antes da queda; da primeira tela depois dela em diante, nenhuma diz ao vivo, e a consulta veio na hora.
        Assert.True(terminal.TelaDaQueda > 0);
        Assert.Contains(terminal.Telas[..terminal.TelaDaQueda], t => t.Any(l => l.Contains("ao vivo")));
        Assert.All(terminal.Telas[terminal.TelaDaQueda..], t => Assert.DoesNotContain(t, l => l.Contains("ao vivo")));
        Assert.True(terminal.ConsultasDepoisDaQueda > terminal.ConsultasNaQueda);
        Assert.False(painel.Estado.AoVivo);
    }

    [Fact]
    public async Task EventosReconectamComOUltimoCursorRecebido()
    {
        var pedidos = new List<string[]>();
        using var fim = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var eventos = new EventosDoPainel(async (args, receber, token) =>
        {
            pedidos.Add(args);
            if (pedidos.Count == 1)
            {
                await receber(Quadro(9), token);
                await receber(Quadro(12, new { sequencia = 12 }), token);
                throw new IOException("caiu");
            }
            if (pedidos.Count == 2) return new RespostaDaSupervisao(3, Erro: "Eventos ao vivo indisponíveis.");
            await fim.CancelAsync();
            throw new OperationCanceledException(token);
        }, TimeSpan.FromMilliseconds(10));

        await eventos.ExecutarAsync(fim.Token);
        Assert.Equal([[], ["12"], ["12"]], pedidos);
        Assert.False(eventos.AoVivo);
        Assert.True(eventos.ConsumirNovidade());
        Assert.False(eventos.ConsumirNovidade());
        await Assert.ThrowsAsync<InvalidDataException>(() => eventos.ReceberAsync(ProtocoloDaSupervisao.Dados(new { eventos = 1 }), default));
    }

    private static JsonElement Quadro(long cursor, params object[] eventos) => ProtocoloDaSupervisao.Dados(new { cursor, eventos });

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

    // Sempre com tecla na hora: setas para baixo, a queda no meio, e "q" no fim.
    private sealed class TerminalDeTeclasSeguidas(EventosDoPainel eventos, TaskCompletionSource queda, Func<int> consultas)
        : ITerminalDoPainel
    {
        public const int Total = 12;
        private const int Queda = 5;
        public int Teclas { get; private set; }
        public List<IReadOnlyList<string>> Telas { get; } = [];
        public int TelaDaQueda { get; private set; } = -1;
        public int ConsultasNaQueda { get; private set; } = -1;
        public int ConsultasDepoisDaQueda { get; private set; } = -1;
        public (int Largura, int Altura) Tamanho => (100, 30);

        public async Task<ConsoleKeyInfo?> TeclaAsync(TimeSpan prazo, CancellationToken cancellationToken)
        {
            Teclas++;
            if (Teclas == 1) await Esperar(() => eventos.AoVivo, cancellationToken);
            if (Teclas == Queda)
            {
                queda.TrySetResult();
                await Esperar(() => !eventos.AoVivo, cancellationToken);
                TelaDaQueda = Telas.Count;
                ConsultasNaQueda = consultas();
            }
            if (Teclas == Queda + 1) ConsultasDepoisDaQueda = consultas();
            return Teclas >= Total ? Tecla('q') : new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false);
        }

        private static async Task Esperar(Func<bool> condicao, CancellationToken cancellationToken)
        {
            while (!condicao()) await Task.Delay(10, cancellationToken);
        }

        public string? Perguntar(string pergunta) => null;
        public void Desenhar(IReadOnlyList<string> linhas) => Telas.Add(linhas);
        public void MostrarTexto(string titulo, string texto) { }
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
