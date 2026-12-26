using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Dante.Cli.Painel;

public enum SecaoDoPainel
{
    Projetos,
    Grupos,
    Agentes,
    Execucoes,
    Aprovacoes
}

// Uma linha selecionável: o que se mostra e o dado do Worker por trás dela, para as ações e o detalhe.
public sealed record LinhaDoPainel(string Chave, IReadOnlyList<string> Colunas, JsonElement Dados, bool Destaque = false);

public sealed record EstadoDoPainel
{
    public SecaoDoPainel Secao { get; init; }
    public IReadOnlyList<LinhaDoPainel> Linhas { get; init; } = [];
    public int Selecionada { get; init; }
    public string Contas { get; init; } = "";
    public string Aviso { get; init; } = "";
    public bool Conectado { get; init; } = true;
    // Eventos ao vivo chegando (#410): sem eles, a tela vale só do instante da última consulta.
    public bool AoVivo { get; init; }
    public DateTimeOffset? AtualizadoEm { get; init; }
    // As últimas 24 h da operação (#478, AD-153); vazio sem relatório.
    public string Resumo { get; init; } = "";

    public LinhaDoPainel? Atual => Selecionada >= 0 && Selecionada < Linhas.Count ? Linhas[Selecionada] : null;
}

// Desenho do painel (#369, AD-100): função do estado e do tamanho do terminal, sem console, rede nem relógio. Todo texto do Worker
// passa por Limpar: títulos de Issue, motivos e nomes podem vir de fora e não podem mandar no terminal.
public static class TelaDoPainel
{
    private const string Normal = "\u001b[0m", Forte = "\u001b[1m", Fraco = "\u001b[2m", Inverso = "\u001b[7m", Alerta = "\u001b[33m",
        Erro = "\u001b[31m";

    internal static readonly (SecaoDoPainel Secao, string Titulo, string[] Colunas, int[] Pesos, string Teclas)[] Secoes =
    [
        (SecaoDoPainel.Projetos, "Projetos", ["Projeto", "Autorização", "Em andamento", "Issues", "Até", "Situação"], [14, 12, 13, 8, 12, 41],
            "a autorizar  c capacidade  p pausar  r retomar  x revogar"),
        (SecaoDoPainel.Grupos, "Grupos", ["Grupo", "Estado", "Ativa", "Atual", "Participantes", "Repositórios"], [16, 11, 7, 7, 39, 20],
            "n novo  a ativar a versão atual  d desativar  r reativar"),
        (SecaoDoPainel.Agentes, "Agentes", ["Agente", "Estado", "Driver", "Modelo", "Versão", "Escreve", "Capacidades"], [20, 11, 9, 18, 8, 9, 25],
            "n novo  d desativar  r reativar"),
        (SecaoDoPainel.Execucoes, "Execuções", ["Código", "Estado", "Issue", "Etapa", "PR", "Situação"], [9, 20, 14, 10, 8, 39],
            "c cancelar  r retomar na esteira"),
        (SecaoDoPainel.Aprovacoes, "Aprovações", ["Tipo", "Execução", "Ação", "Alvo", "Hash"], [11, 10, 40, 19, 20],
            "a aprovar  x recusar")
    ];

    public static IReadOnlyList<string> Desenhar(EstadoDoPainel estado, int largura, int altura)
    {
        ArgumentNullException.ThrowIfNull(estado);
        largura = Math.Max(40, largura);
        altura = Math.Max(8, altura);
        var secao = Secoes.Single(s => s.Secao == estado.Secao);
        var linhas = new List<string>
        {
            Forte + Caber(" D.A.N.T.E.   " + (estado.Contas.Length == 0 ? "" : "Contas: " + Limpar(estado.Contas)), largura) + Normal,
            Abas(estado.Secao, largura),
            estado.Resumo.Length == 0 ? "" : Fraco + Caber(" " + Limpar(estado.Resumo), largura) + Normal,
            Fraco + Celulas(secao.Colunas, secao.Pesos, largura) + Normal
        };
        var corpo = altura - 7;
        // A janela acompanha a seleção.
        var inicio = Math.Clamp(estado.Selecionada - corpo + 1, 0, Math.Max(0, estado.Linhas.Count - corpo));
        for (var i = 0; i < corpo; i++)
        {
            if (inicio + i >= estado.Linhas.Count)
            {
                linhas.Add(i == 0 ? Fraco + Caber(estado.Conectado ? " Nada aqui." : " Sem resposta do Worker.", largura) + Normal : "");
                continue;
            }
            var linha = estado.Linhas[inicio + i];
            linhas.Add((inicio + i == estado.Selecionada ? Inverso : linha.Destaque ? Alerta : "") +
                Celulas(linha.Colunas, secao.Pesos, largura) + Normal);
        }
        linhas.Add("");
        linhas.Add((estado.Conectado ? Alerta : Erro) + Caber(" " + Limpar(estado.Aviso), largura) + Normal);
        linhas.Add(Fraco + Caber($" {secao.Teclas}  ↵ detalhe  1-5 seções  q sair" + (estado.AoVivo ? "  ao vivo" : "") +
            (estado.AtualizadoEm is { } em ? "  " + em.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) : ""),
            largura) + Normal);
        return linhas;
    }

    // Sem espaço para todos os títulos, só o da seção atual.
    private static string Abas(SecaoDoPainel atual, int largura)
    {
        var curtas = Secoes.Sum(s => s.Titulo.Length + 4) > largura;
        return string.Concat(Secoes.Select((s, i) => (s.Secao == atual ? Inverso : "") +
            (curtas && s.Secao != atual ? $" {i + 1} " : $" {i + 1} {s.Titulo} ") + Normal));
    }

    private static string Celulas(IReadOnlyList<string> valores, int[] pesos, int largura)
    {
        var util = largura - 1 - pesos.Length;
        var texto = new StringBuilder(" ");
        for (var i = 0; i < pesos.Length; i++)
            texto.Append(Caber(Limpar(i < valores.Count ? valores[i] : ""), Math.Max(3, util * pesos[i] / pesos.Sum()))).Append(' ');
        return Caber(texto.ToString(), largura);
    }

    // Exatamente a largura pedida, com reticências no corte.
    internal static string Caber(string texto, int largura) => texto.Length == largura ? texto
        : texto.Length < largura ? texto.PadRight(largura) : texto[..(largura - 1)] + "…";

    // Sem sequência de controle nem marca de direção: o texto só ocupa o próprio lugar.
    internal static string Limpar(string? texto) => string.IsNullOrEmpty(texto) ? "" : new string(texto.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.Surrogate or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c).ToArray());
}
