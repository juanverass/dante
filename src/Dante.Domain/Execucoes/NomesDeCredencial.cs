namespace Dante.Domain.Execucoes;

// O vocabulário da inspeção de credenciais (#459, AD-145): a única parte que cresce. Um nome novo entra numa destas listas, e vale de
// imediato em texto, campo de JSON e célula. A comparação é por palavra, sem maiúsculas, acento nem separador: DB_PASSWORD, dbPassword
// e "db password" são o mesmo nome.
internal static class NomesDeCredencial
{
    private static readonly HashSet<string> Palavras = new(StringComparer.Ordinal)
    {
        "senha", "senhas", "password", "passwords", "passwd", "passcode", "passphrase", "pass", "pwd", "psw", "pswd", "pin", "otp",
        "secret", "secrets", "segredo", "segredos", "token", "credential", "credentials", "credencial", "credenciais",
        "authorization", "auth", "bearer", "jwt", "apikey", "apikeys", "cookie", "setcookie"
    };

    // Coladas no fim de outra palavra: dbpassword, authtoken.
    private static readonly string[] Finais =
        ["password", "passwd", "passphrase", "senha", "secret", "token", "apikey", "pwd", "credential", "credencial"];

    // Duas palavras seguidas. "key", "chave" e "tokens" sozinhas são comuns (chave pix, max_tokens).
    // A primeira pode vir colada a outra: bancoapi-key.
    private static readonly string[] Pares =
    [
        "api key", "api keys", "access key", "private key", "account key", "shared key", "signing key", "encryption key", "master key",
        "access tokens", "refresh tokens", "auth tokens", "api tokens", "bearer tokens"
    ];

    // "Chave de API", "chave privada": a palavra chave e, depois dela na mesma frase, uma destas.
    private static readonly HashSet<string> DepoisDeChave = new(StringComparer.Ordinal)
    {
        "api", "acesso", "privada", "secreta", "criptografia", "assinatura"
    };

    // Campos que guardam o nome de outro, como em {"nome": …, "valor": …}.
    private static readonly HashSet<string> CamposDeNome = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "nome", "key", "chave", "field", "campo", "header", "cabecalho", "param", "parameter", "parametro", "variable", "variavel",
        "column", "coluna", "label", "rotulo"
    };

    private const int PalavrasDeUmaColuna = 4;

    public static bool Em(string texto) => Ler(texto).Reconhecido;

    public static bool CampoDeNome(string nome) => CamposDeNome.Contains(nome.Trim());

    // Célula que só nomeia uma credencial, como o cabeçalho de uma coluna.
    public static bool ApenasNome(string texto) => Ler(texto) is { Reconhecido: true, Lidas: <= PalavrasDeUmaColuna };

    private static Leitura Ler(string texto)
    {
        var leitura = new Leitura();
        for (var i = 0; i < texto.Length; i++)
        {
            if (!char.IsLetter(texto[i])) continue;
            var inicio = i;
            while (i + 1 < texto.Length && char.IsLetter(texto[i + 1])) i++;
            leitura.Ler(texto.AsSpan(inicio, i + 1 - inicio));
        }
        return leitura;
    }

    // Reconhece nomes numa sequência de palavras.
    internal struct Leitura
    {
        private string? anterior;
        private bool chave;

        public bool Reconhecido { get; private set; }
        // Sequências de letras, sem contar as partes de camelCase.
        public int Lidas { get; private set; }

        public void Ler(ReadOnlySpan<char> letras)
        {
            Lidas++;
            if (Reconhecido) return;
            var inteira = letras.ToString().ToLowerInvariant();
            foreach (var final in Finais) Reconhecido |= inteira.EndsWith(final, StringComparison.Ordinal);
            Reconhecido |= Palavras.Contains(inteira);
            var inicio = 0;
            for (var i = 1; i <= letras.Length; i++)
            {
                // apiKey e APIKey: api, key.
                if (i < letras.Length && !(char.IsUpper(letras[i]) &&
                    (!char.IsUpper(letras[i - 1]) || (i + 1 < letras.Length && char.IsLower(letras[i + 1]))))) continue;
                var palavra = letras[inicio..i].ToString().ToLowerInvariant();
                Reconhecido |= Palavras.Contains(palavra) || (chave && DepoisDeChave.Contains(palavra));
                var par = $"{anterior} {palavra}";
                foreach (var conhecido in Pares) Reconhecido |= par.EndsWith(conhecido, StringComparison.Ordinal);
                chave |= palavra == "chave";
                anterior = palavra;
                inicio = i;
            }
        }
    }
}
