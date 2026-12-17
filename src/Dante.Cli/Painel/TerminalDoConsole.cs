using System.Text;

namespace Dante.Cli.Painel;

// Console real do painel: tela alternativa (o histórico do terminal volta como estava), cursor escondido e redesenho por linha.
internal sealed class TerminalDoConsole : ITerminalDoPainel, IDisposable
{
    private readonly TextWriter saida = Console.Out;

    public TerminalDoConsole()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        saida.Write("\u001b[?1049h\u001b[?25l\u001b[2J");
        saida.Flush();
    }

    public (int Largura, int Altura) Tamanho
    {
        get
        {
            try { return (Console.WindowWidth, Console.WindowHeight); }
            catch (IOException) { return (80, 24); }
        }
    }

    public async Task<ConsoleKeyInfo?> TeclaAsync(TimeSpan prazo, CancellationToken cancellationToken)
    {
        for (var ate = DateTime.UtcNow + prazo; DateTime.UtcNow < ate;)
        {
            if (Console.KeyAvailable) return Console.ReadKey(intercept: true);
            await Task.Delay(40, cancellationToken);
        }
        return null;
    }

    public string? Perguntar(string pergunta)
    {
        var (largura, altura) = Tamanho;
        saida.Write($"\u001b[{altura};1H\u001b[2K\u001b[1m {TelaDoPainel.Limpar(pergunta)}\u001b[0m\u001b[?25h");
        saida.Flush();
        try
        {
            var texto = new StringBuilder();
            while (true)
            {
                var tecla = Console.ReadKey(intercept: true);
                if (tecla.Key == ConsoleKey.Escape) return null;
                if (tecla.Key == ConsoleKey.Enter) return texto.ToString();
                if (tecla.Key == ConsoleKey.Backspace)
                {
                    if (texto.Length == 0) continue;
                    texto.Length--;
                    saida.Write("\b \b");
                }
                else if (!char.IsControl(tecla.KeyChar) && texto.Length < 400)
                {
                    texto.Append(tecla.KeyChar);
                    if (pergunta.Length + texto.Length + 2 < largura) saida.Write(tecla.KeyChar);
                }
                saida.Flush();
            }
        }
        finally
        {
            saida.Write("\u001b[?25l");
        }
    }

    public void Desenhar(IReadOnlyList<string> linhas)
    {
        var tela = new StringBuilder("\u001b[H");
        for (var i = 0; i < linhas.Count; i++) tela.Append(linhas[i]).Append("\u001b[K").Append(i < linhas.Count - 1 ? "\r\n" : "");
        saida.Write(tela.Append("\u001b[J"));
        saida.Flush();
    }

    // Texto longo com rolagem; qualquer outra tecla volta.
    public void MostrarTexto(string titulo, string texto)
    {
        var linhas = texto.Split('\n').Select(TelaDoPainel.Limpar).ToArray();
        for (var inicio = 0; ;)
        {
            var (largura, altura) = Tamanho;
            var corpo = Math.Max(1, altura - 3);
            inicio = Math.Clamp(inicio, 0, Math.Max(0, linhas.Length - corpo));
            Desenhar([$"\u001b[1m {TelaDoPainel.Caber(TelaDoPainel.Limpar(titulo), Math.Max(10, largura - 2))}\u001b[0m", "",
                .. linhas.Skip(inicio).Take(corpo).Select(l => TelaDoPainel.Caber(l, largura).TrimEnd()),
                "\u001b[2m ↑↓ rolar  qualquer outra tecla volta\u001b[0m"]);
            switch (Console.ReadKey(intercept: true).Key)
            {
                case ConsoleKey.UpArrow: inicio--; break;
                case ConsoleKey.DownArrow: inicio++; break;
                case ConsoleKey.PageUp: inicio -= corpo; break;
                case ConsoleKey.PageDown or ConsoleKey.Spacebar: inicio += corpo; break;
                default: return;
            }
        }
    }

    public void Dispose()
    {
        saida.Write("\u001b[0m\u001b[?25h\u001b[?1049l");
        saida.Flush();
    }
}
