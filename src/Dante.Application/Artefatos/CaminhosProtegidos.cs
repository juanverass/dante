namespace Dante.Application.Artefatos;

// Caminhos que parecem credencial ou configuração do host (AD-29): a mesma política para o arquivo que sai pelo Telegram
// (ArtifactStore), para o arquivo que entra como artefato por caminho e para o nome com que a versão é guardada e depois
// enviada (#425, AD-109). Ficar numa regra só impede que um lado aceite o que o outro recusa: credentials.json entregue
// como relatorio.txt é recusado na origem, e um nome credentials.json é recusado antes de ser guardado.
public static class CaminhosProtegidos
{
    private static readonly string[] Diretorios = [".git", ".ssh", ".aws", ".gnupg", ".docker", ".kube", ".azure", ".config"];
    private static readonly string[] Nomes = [".netrc", ".npmrc", ".pypirc", ".git-credentials", "credentials",
        "credentials.json"];
    private static readonly string[] Prefixos = [".env", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519"];
    private static readonly string[] Extensoes = [".pem", ".key", ".p12", ".pfx", ".jks", ".keystore", ".kdbx"];

    // relativo: caminho relativo à raiz permitida, ou só um nome de arquivo. Sem diferenciar maiúsculas.
    public static bool Parece(string relativo)
    {
        ArgumentNullException.ThrowIfNull(relativo);
        var segmentos = relativo.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segmentos[..^1].Any(segmento => Diretorios.Contains(segmento, StringComparer.OrdinalIgnoreCase))) return true;
        var nome = segmentos[^1];
        return Nomes.Contains(nome, StringComparer.OrdinalIgnoreCase) ||
            Prefixos.Any(prefixo => nome.StartsWith(prefixo, StringComparison.OrdinalIgnoreCase)) ||
            Extensoes.Any(extensao => nome.EndsWith(extensao, StringComparison.OrdinalIgnoreCase));
    }
}
