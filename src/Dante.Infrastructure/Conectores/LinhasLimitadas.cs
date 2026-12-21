using System.Text;
using Dante.Application.Conectores;

namespace Dante.Infrastructure.Conectores;

// Bytes que uma conversa com o conector ainda pode ler (#404). Passou do limite: a conversa acaba, sem guardar o excesso.
internal sealed class OrcamentoDeBytes(long limite)
{
    private long usados;

    internal void Consumir(ReadOnlySpan<char> trecho)
    {
        usados += Encoding.UTF8.GetByteCount(trecho);
        if (usados > limite)
            throw new FalhaNoConectorException($"A resposta do conector passou de {limite / 1024} KiB; a conversa foi encerrada.");
    }
}

// Linhas de um canal de texto, contadas no orçamento antes de crescerem: uma linha enorme é recusada sem ser lida inteira.
internal sealed class LinhasLimitadas(TextReader leitor, OrcamentoDeBytes orcamento)
{
    private readonly char[] buffer = new char[4096];
    private readonly StringBuilder linha = new();
    private int inicio;
    private int fim;

    // Nulo: fim do canal.
    internal async Task<string?> ProximaAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (inicio < fim)
            {
                var pendente = buffer.AsSpan(inicio, fim - inicio);
                var quebra = pendente.IndexOf('\n');
                var trecho = quebra >= 0 ? pendente[..(quebra + 1)] : pendente;
                orcamento.Consumir(trecho);
                inicio += trecho.Length;
                if (quebra < 0)
                {
                    linha.Append(trecho);
                    continue;
                }
                linha.Append(trecho[..^1]);
                return Concluir();
            }
            var lidos = await leitor.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (lidos == 0) return linha.Length > 0 ? Concluir() : null;
            (inicio, fim) = (0, lidos);
        }
    }

    private string Concluir()
    {
        var texto = linha.ToString().TrimEnd('\r');
        linha.Clear();
        return texto;
    }
}
