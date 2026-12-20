using Dante.Domain.Comum;

namespace Dante.Domain.Automacao;

// Decisão humana que libera uma versão de rotina (AD-118, padrão da AD-69): quem decidiu, quando e o hash exato aprovado.
// Imutável e só acrescentada. A rotina não tem autoridade própria: vale a de quem a ativou, dentro da autorização em
// vigor (AD-101).
public sealed class AtivacaoDeVersaoDaRotina : EntidadeBase
{
    private AtivacaoDeVersaoDaRotina()
    {
    }

    internal AtivacaoDeVersaoDaRotina(VersaoDaRotina versao, long idDoAutor, DateTimeOffset em)
    {
        IdRotina = versao.IdRotina;
        IdVersaoDaRotina = versao.Id;
        NumeroDaVersao = versao.Numero;
        HashAprovado = versao.HashDaConfiguracao;
        IdDoAutor = idDoAutor;
        Em = em;
    }

    public Guid IdRotina { get; private set; }
    public Guid IdVersaoDaRotina { get; private set; }
    public int NumeroDaVersao { get; private set; }
    public string HashAprovado { get; private set; } = "";
    public long IdDoAutor { get; private set; }
    public DateTimeOffset Em { get; private set; }
}
