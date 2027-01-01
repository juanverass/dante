using Dante.Domain.Execucoes;

namespace Dante.Application.Conectores;

// Conector MCP declarado pelo dono do host (#404, AD-117): um arquivo por conector, fora de qualquer repositório, com
// formato fechado e identificado pelo SHA-256 dos bytes lidos. Stdio tem executável absoluto e argumentos fixos, sem
// shell; Http tem URL HTTPS sem usuário, consulta nem fragmento. A credencial, quando existe, é só a referência
// secret://host/NOME: o valor é lido do ambiente do host na hora da conversa e entregue ao conector pela variável
// declarada (stdio) ou pelo cabeçalho Authorization (Http), nunca por argumento, log, erro ou resposta.
public sealed record DefinicaoDeConector
{
    public const int MaximoDeFerramentas = 100;
    public const int MaximoDeArgumentos = 32;
    public const int MaximoDeDiretoriosDeLeitura = 16;
    public const string PrefixoDaReferencia = "secret://host/";

    public DefinicaoDeConector(string id, int versao, TransporteDoConector transporte, string? executavel,
        IEnumerable<string>? argumentos, Uri? url, string? referenciaDaCredencial, string? variavelDaCredencial,
        LimitesDoConector limites, IEnumerable<FerramentaDeclarada> ferramentas, string hash,
        IEnumerable<string>? leitura = null)
    {
        Id = ConectorValidator.ExigirId(id);
        Versao = versao >= 1 ? versao : throw new ArgumentOutOfRangeException(nameof(versao), "A versão do conector deve ser positiva.");
        Transporte = transporte;
        Argumentos = (argumentos ?? []).ToArray();
        if (transporte == TransporteDoConector.Stdio)
        {
            Executavel = ConectorValidator.ExigirExecutavel(executavel);
            if (url is not null) throw new ArgumentException("Conector stdio não tem URL.", nameof(url));
            if (Argumentos.Count > MaximoDeArgumentos || Argumentos.Any(a => !ConectorValidator.ArgumentoValido(a)))
                throw new ArgumentException($"Os argumentos do conector são até {MaximoDeArgumentos} textos sem caractere de controle.",
                    nameof(argumentos));
            Leitura = (leitura ?? []).ToArray();
            if (Leitura.Count > MaximoDeDiretoriosDeLeitura || Leitura.Any(d => !ConectorValidator.DiretorioDeLeituraValido(d)) ||
                Leitura.Distinct(StringComparer.Ordinal).Count() != Leitura.Count)
                throw new ArgumentException(
                    $"A leitura do conector são até {MaximoDeDiretoriosDeLeitura} diretórios absolutos e normalizados do host, sem repetição.",
                    nameof(leitura));
        }
        else
        {
            Url = ConectorValidator.ExigirUrl(url);
            if (executavel is not null || Argumentos.Count > 0 || leitura?.Any() == true)
                throw new ArgumentException("Conector HTTP não tem executável, argumentos nem leitura.", nameof(executavel));
        }

        if (referenciaDaCredencial is not null)
        {
            ReferenciaDaCredencial = ConectorValidator.ExigirReferenciaDeCredencial(referenciaDaCredencial);
            VariavelDaCredencial = transporte == TransporteDoConector.Stdio
                ? ConectorValidator.ExigirNomeDeVariavel(variavelDaCredencial)
                : variavelDaCredencial is null ? null
                : throw new ArgumentException("Conector HTTP entrega a credencial pelo cabeçalho, não por variável.", nameof(variavelDaCredencial));
        }
        else if (variavelDaCredencial is not null)
            throw new ArgumentException("Variável de credencial sem referência secret://host/NOME.", nameof(variavelDaCredencial));

        Limites = limites ?? throw new ArgumentNullException(nameof(limites));
        Ferramentas = (ferramentas ?? throw new ArgumentNullException(nameof(ferramentas))).ToArray();
        if (Ferramentas.Count is 0 or > MaximoDeFerramentas)
            throw new ArgumentException($"O conector declara de 1 a {MaximoDeFerramentas} ferramentas.", nameof(ferramentas));
        if (Ferramentas.Select(f => f.Nome).Distinct(StringComparer.Ordinal).Count() != Ferramentas.Count)
            throw new ArgumentException("Ferramenta declarada duas vezes.", nameof(ferramentas));
        // A leitura de conferência (#426) é uma ferramenta de leitura declarada neste mesmo arquivo.
        if (Ferramentas.Any(f => f.Conferencia is { } nome &&
                !Ferramentas.Any(l => l.Risco == ClasseDeRisco.Leitura && string.Equals(l.Nome, nome, StringComparison.Ordinal))))
            throw new ArgumentException("A leitura de conferência precisa ser uma ferramenta de leitura declarada no conector.",
                nameof(ferramentas));
        Hash = ConectorValidator.ExigirHash(hash, nameof(hash));
    }

    public string Id { get; }
    public int Versao { get; }
    public TransporteDoConector Transporte { get; }
    public string? Executavel { get; }
    public IReadOnlyList<string> Argumentos { get; }

    // Stdio: diretórios do host que o processo do conector vê só para leitura, no mesmo caminho, dentro do sandbox de SO.
    // Nada além disso (e do /usr) existe para ele; a conferência de link, existência e abrangência é do lançamento.
    public IReadOnlyList<string> Leitura { get; } = [];
    public Uri? Url { get; }
    public string? ReferenciaDaCredencial { get; }
    public string? VariavelDaCredencial { get; }
    public LimitesDoConector Limites { get; }
    public IReadOnlyList<FerramentaDeclarada> Ferramentas { get; }
    public string Hash { get; }

    // Nome da variável do host que guarda a credencial, sem lê-la.
    public string? VariavelDoHost => ReferenciaDaCredencial?[PrefixoDaReferencia.Length..];
}
