namespace Dante.Domain.Execucoes;

// Classificação de uma leitura de cota para a continuidade (#344), neutra de provider.
// * Disponivel: todas as janelas conhecidas, frescas e abaixo do limiar;
// * Saturada: alguma janela relevante no limiar ou acima (basta uma: sessão, semana ou outra informada);
// * Indeterminada: leitura falhou, janela indisponível, leitura antiga ou reset vencido sem leitura nova. Nunca vale
//   como zero nem como autorização: quem está indeterminado não recebe nem continua escrita.
public enum SituacaoDaCota
{
    Disponivel,
    Saturada,
    Indeterminada
}

// Uma janela como o provider a informou: nome (sessão, semana, outra), percentual usado 0–100 e reset, se informado.
public sealed record JanelaDeCota(string Nome, decimal Percentual, DateTimeOffset? ResetEm);

// Leitura classificada de um agente. LiberaEm: quando todas as janelas saturadas reiniciam (nulo quando algum reset não
// foi informado). MaiorPercentual e JanelaLimitante: a janela mais usada, para registro e exibição.
public sealed record LeituraDeCota(SituacaoDaCota Situacao, decimal? MaiorPercentual, string? JanelaLimitante,
    DateTimeOffset? LiberaEm, DateTimeOffset? ConsultadaEm, string Motivo)
{
    // Leitura mais velha que isso não decide nada (a consulta é sempre feita na hora; isto protege contra relógio e
    // respostas reaproveitadas).
    public static readonly TimeSpan IdadeMaxima = TimeSpan.FromMinutes(5);

    public static LeituraDeCota Indisponivel(string motivo) =>
        new(SituacaoDaCota.Indeterminada, null, null, null, null, $"cota indisponível: {motivo}");

    public static LeituraDeCota Avaliar(IReadOnlyList<JanelaDeCota> janelas, IReadOnlyList<string> indisponiveis,
        DateTimeOffset consultadaEm, DateTimeOffset agora, int limiar)
    {
        ArgumentNullException.ThrowIfNull(janelas);
        ArgumentNullException.ThrowIfNull(indisponiveis);
        if (agora - consultadaEm > IdadeMaxima || consultadaEm - agora > IdadeMaxima)
            return new(SituacaoDaCota.Indeterminada, null, null, null, consultadaEm, "leitura de cota fora do prazo");
        if (indisponiveis.Count > 0)
            return new(SituacaoDaCota.Indeterminada, null, null, null, consultadaEm,
                $"janela indisponível ({string.Join(", ", indisponiveis)})");
        if (janelas.Count == 0)
            return new(SituacaoDaCota.Indeterminada, null, null, null, consultadaEm, "nenhuma janela informada");
        JanelaDeCota? maior = null;
        DateTimeOffset? liberaEm = null;
        var saturadas = 0;
        var resetDesconhecido = false;
        foreach (var janela in janelas)
        {
            if (janela.Percentual is < 0 or > 100)
                return new(SituacaoDaCota.Indeterminada, null, null, null, consultadaEm, "percentual fora de 0–100");
            if (maior is null || janela.Percentual > maior.Percentual) maior = janela;
            if (janela.Percentual < limiar) continue;
            saturadas++;
            // Reset vencido sem leitura nova que o confirme: não é renovação, é dado velho.
            if (janela.ResetEm is { } reset && reset <= agora)
                return new(SituacaoDaCota.Indeterminada, janela.Percentual, janela.Nome, null, consultadaEm,
                    $"reset de {janela.Nome} vencido sem leitura atualizada");
            if (janela.ResetEm is null) resetDesconhecido = true;
            else if (liberaEm is null || janela.ResetEm > liberaEm) liberaEm = janela.ResetEm;
        }
        if (saturadas == 0)
            return new(SituacaoDaCota.Disponivel, maior!.Percentual, maior.Nome, null, consultadaEm,
                $"{Formatar(maior.Percentual)}% em {maior.Nome}");
        return new(SituacaoDaCota.Saturada, maior!.Percentual, maior.Nome, resetDesconhecido ? null : liberaEm, consultadaEm,
            $"{Formatar(maior.Percentual)}% em {maior.Nome} (limiar {limiar}%)");
    }

    private static string Formatar(decimal valor) =>
        decimal.Round(valor, 1).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
}
