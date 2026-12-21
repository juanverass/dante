using Dante.Domain.Comum;

namespace Dante.Domain.Catalogo;

// Decisão humana que libera uma versão de skill (AD-115, padrão da AD-69): quem decidiu, quando e o hash exato aprovado.
// Imutável e só acrescentada.
public sealed class AtivacaoDeVersaoDaSkill : EntidadeBase
{
    private AtivacaoDeVersaoDaSkill()
    {
    }

    internal AtivacaoDeVersaoDaSkill(VersaoDaSkill versao, long idDoAutor, DateTimeOffset em)
    {
        IdSkill = versao.IdSkill;
        IdVersaoDaSkill = versao.Id;
        NumeroDaVersao = versao.Numero;
        HashAprovado = versao.HashDoConteudo;
        IdDoAutor = idDoAutor;
        Em = em;
    }

    public Guid IdSkill { get; private set; }
    public Guid IdVersaoDaSkill { get; private set; }
    public int NumeroDaVersao { get; private set; }
    public string HashAprovado { get; private set; } = "";
    public long IdDoAutor { get; private set; }
    public DateTimeOffset Em { get; private set; }
}
