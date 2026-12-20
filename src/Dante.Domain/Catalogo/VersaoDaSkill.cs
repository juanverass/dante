using Dante.Domain.Comum;

namespace Dante.Domain.Catalogo;

// Conteúdo congelado de uma skill (AD-115), no padrão da VersaoDoGrupo (AD-69): imutável, e o banco recusa UPDATE e
// DELETE. Guarda o JSON canônico e o hash dele; a descrição é repetida numa coluna só para a lista curta e precisa
// conferir com o JSON. O mesmo conteúdo nunca vira duas versões da mesma skill.
public sealed class VersaoDaSkill : EntidadeBase
{
    public const int TamanhoDoHash = 64;

    private VersaoDaSkill()
    {
    }

    internal VersaoDaSkill(Skill skill, int numero, ConteudoDaSkill conteudo, long idDoAutor, DateTimeOffset criadaEm)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentNullException.ThrowIfNull(conteudo);
        if (numero < 1) throw new ArgumentOutOfRangeException(nameof(numero), "Número da versão deve ser positivo.");
        IdSkill = skill.Id;
        Numero = numero;
        Descricao = conteudo.Descricao;
        Conteudo = conteudo.JsonCanonico();
        HashDoConteudo = conteudo.Hash();
        IdDoAutor = idDoAutor;
        CriadaEm = criadaEm;
        // Nada é gravado sem passar na mesma conferência da entrega e da ativação: uma versão que não se relê idêntica
        // (JSON e hash) seria importada e nunca poderia ser ativada.
        if (LerIntegro(skill.Nome) is null)
            throw new ArgumentException(
                "O conteúdo da skill não se mantém igual ao ser relido; nada foi importado. Reescreva os textos sem " +
                "caracteres invisíveis nas pontas.");
    }

    public Guid IdSkill { get; private set; }
    public int Numero { get; private set; }
    public string Descricao { get; private set; } = "";
    // JSON canônico gravado (ConteudoDaSkill.JsonCanonico).
    public string Conteudo { get; private set; } = "";
    public string HashDoConteudo { get; private set; } = "";
    // Pessoa (id no canal) que importou esta versão.
    public long IdDoAutor { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }

    // Reconstrói o conteúdo gravado pelas validações atuais; nulo se ele não passa mais nelas.
    public ConteudoDaSkill? Ler()
    {
        try
        {
            return ConteudoDaSkill.Ler(Conteudo);
        }
        catch (Exception exception) when (exception is ArgumentException or System.Text.Json.JsonException or
                                              InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    // Íntegra para a skill do nome: o JSON gravado ainda é válido, é exatamente o canônico, tem o hash gravado e a
    // descrição da coluna confere com ele.
    public bool IntegraPara(string nomeDaSkill) => LerIntegro(nomeDaSkill) is not null;

    public ConteudoDaSkill? LerIntegro(string nomeDaSkill) =>
        Ler() is { } conteudo && conteudo.Nome == nomeDaSkill && conteudo.JsonCanonico() == Conteudo &&
        conteudo.Hash() == HashDoConteudo && conteudo.Descricao == Descricao
            ? conteudo
            : null;
}
