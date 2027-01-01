using Dante.Domain.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Domain.Comunicacao;

// Destinatário que não recebe mensagem por um canal (#429, AD-127), de nenhum projeto. É conferida no pedido, na execução e de novo
// pelo banco ao reservar o envio; nenhuma autorização, prévia ou individual, passa por cima dela. Imutável e nunca removida: o
// banco recusa UPDATE e DELETE.
public sealed class SupressaoDeDestinatario : EntidadeBase
{
    public const int TamanhoMaximoDoMotivo = 500;

    private SupressaoDeDestinatario()
    {
    }

    public SupressaoDeDestinatario(string canal, string destinatario, string? motivo, string canalDoAutor, long idDoAutor,
        DateTimeOffset criadaEm)
    {
        if (string.IsNullOrWhiteSpace(canalDoAutor) || canalDoAutor.Length > Execucao.TamanhoMaximoDoCanal)
            throw new ArgumentException("Canal do autor inválido.", nameof(canalDoAutor));
        Canal = ModeloDeMensagem.ExigirCanal(canal);
        Destinatario = DestinatarioDaMensagem.Normalizar(destinatario);
        var limpo = motivo is null ? null : DefinicaoDoModeloDeMensagem.Normalizar(motivo);
        if (limpo is { Length: > TamanhoMaximoDoMotivo })
            throw new ArgumentException($"O motivo tem no máximo {TamanhoMaximoDoMotivo} caracteres.", nameof(motivo));
        if (limpo is not null && InspecaoDeCredenciais.EmTexto(limpo) is not null)
            throw new ArgumentException("O motivo parece conter uma credencial.", nameof(motivo));
        Motivo = string.IsNullOrEmpty(limpo) ? null : limpo;
        CanalDoAutor = canalDoAutor;
        IdDoAutor = idDoAutor;
        CriadaEm = criadaEm.ToUniversalTime();
    }

    public string Canal { get; private set; } = "";
    public string Destinatario { get; private set; } = "";
    public string? Motivo { get; private set; }
    public string CanalDoAutor { get; private set; } = "";
    public long IdDoAutor { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }
}

// Forma única de um destinatário no canal, usada na supressão, nos limites e no pedido: sem espaços nem caracteres invisíveis de
// formatação, minúsculo e, por último, em NFC. Assim "Ana@Exemplo.com " e "ana@exemplo.com" são o mesmo destinatário,
// "+55 11 9000-0000" é "+55119000-0000", e "a \u0301@x.com" (o acento separado da letra por um espaço) e "á@x.com" também: a
// composição vem depois de todas as remoções, e a forma final é idempotente (normalizar de novo não muda nada).
public static class DestinatarioDaMensagem
{
    public const int TamanhoMaximo = 254;

    public static string Normalizar(string? destinatario)
    {
        var forma = Passo(destinatario ?? "");
        // Remover e trocar a caixa pode expor outra composição (e a composição, outra caixa): repete até ficar estável.
        for (var i = 0; i < 4; i++)
        {
            var seguinte = Passo(forma);
            if (seguinte == forma) break;
            forma = seguinte;
        }
        if (Passo(forma) != forma)
            throw new ArgumentException("Destinatário sem forma estável.", nameof(destinatario));
        if (forma.Length == 0 || forma.Length > TamanhoMaximo)
            throw new ArgumentException($"O destinatário precisa ter de 1 a {TamanhoMaximo} caracteres.", nameof(destinatario));
        return forma;
    }

    private static string Passo(string texto)
    {
        // Decompor primeiro: letra e acento ficam separados, cada um tratado por si, e a composição final é uma só. Normalize recusa
        // substituto solto (ArgumentException).
        var decomposto = texto.Normalize(System.Text.NormalizationForm.FormD);
        var forma = new System.Text.StringBuilder(decomposto.Length);
        // Por escalar Unicode, nunca por char: fora do plano básico, um caractere são dois substitutos, e a categoria e a caixa de cada
        // metade não são as dele (a tag U+E0001 é invisível de formatação; 𐐀 U+10400 tem minúscula).
        foreach (var escalar in decomposto.EnumerateRunes())
        {
            if (System.Text.Rune.IsWhiteSpace(escalar)) continue;
            if (System.Text.Rune.IsControl(escalar) || escalar.Value is 0x2028 or 0x2029)
                throw new ArgumentException("Destinatário com caractere de controle.", "destinatario");
            // Invisíveis (zero-width, marcas de direção, BOM, tags, seletores de variação, preenchimentos): outra grafia do mesmo
            // destinatário.
            if (Invisivel(escalar)) continue;
            forma.Append(System.Text.Rune.ToLowerInvariant(escalar).ToString());
        }
        return forma.ToString().Normalize(System.Text.NormalizationForm.FormC);
    }

    // Formatação (Cf) e todo Default_Ignorable_Code_Point do Unicode (DerivedCoreProperties), pela tabela completa e não pela categoria
    // que o runtime conhece: parte dos ignoráveis ainda não tem caractere atribuído (Cn, como U+2065, U+FFF0..U+FFF8 e boa parte de
    // U+E0000..U+E0FFF), mas o Unicode já os reserva como invisíveis. Também é o que a IDNA ignora num domínio
    // (DefinicaoDoModeloDeMensagem).
    internal static bool Invisivel(System.Text.Rune escalar)
    {
        if (System.Text.Rune.GetUnicodeCategory(escalar) == System.Globalization.UnicodeCategory.Format) return true;
        var valor = escalar.Value;
        foreach (var (inicio, fim) in IgnoraveisPorPadrao)
        {
            if (valor < inicio) return false;
            if (valor <= fim) return true;
        }
        return false;
    }

    // Default_Ignorable_Code_Point, em ordem, com os intervalos contíguos unidos.
    internal static readonly (int Inicio, int Fim)[] IgnoraveisPorPadrao =
    [
        (0x00AD, 0x00AD), (0x034F, 0x034F), (0x061C, 0x061C), (0x115F, 0x1160), (0x17B4, 0x17B5), (0x180B, 0x180F),
        (0x200B, 0x200F), (0x202A, 0x202E), (0x2060, 0x206F), (0x3164, 0x3164), (0xFE00, 0xFE0F), (0xFEFF, 0xFEFF),
        (0xFFA0, 0xFFA0), (0xFFF0, 0xFFF8), (0x1BCA0, 0x1BCA3), (0x1D173, 0x1D17A), (0xE0000, 0xE0FFF)
    ];
}
