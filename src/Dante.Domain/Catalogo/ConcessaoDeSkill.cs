namespace Dante.Domain.Catalogo;

// O que uma versão de agente recebe de uma skill (AD-115): o nome e o hash inteiro da versão aprovada. A concessão é
// gravada na versão do agente (#412); aqui ela só é conferida. Um hash diferente do da versão ativa não entrega nada.
public sealed record ConcessaoDeSkill
{
    public ConcessaoDeSkill(string nome, string hash)
    {
        if (!Skill.NomeValido(nome)) throw new ArgumentException("Nome de skill inválido na concessão.", nameof(nome));
        if (hash is not { Length: VersaoDaSkill.TamanhoDoHash } || !hash.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("A concessão precisa do hash inteiro da versão (64 caracteres hexadecimais minúsculos).",
                nameof(hash));
        Nome = nome;
        Hash = hash;
    }

    public string Nome { get; }
    public string Hash { get; }
}
