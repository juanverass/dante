namespace Dante.Application.IntegracaoDeCodigo;

// Conexão autorizada com o provedor de código (#346): um id estável e a referência ao binding do host com a credencial
// da GitHub App dedicada (AD-10, Epic #334 D4). A referência só pode apontar para uma variável DANTE_GITHUB_APP_*: esse
// prefixo é removido do ambiente de todo agente e recusado em bindings de repositório, então a credencial nunca chega a
// Claude ou Codex. O valor só é lido pelo adapter na hora da chamada e nunca volta para a Application.
public sealed record ConexaoDeCodigo
{
    public const string PrefixoDaVariavelDoHost = "DANTE_GITHUB_APP_";
    private const string PrefixoDaReferencia = "secret://host/";

    public ConexaoDeCodigo(string id, string referenciaDaCredencial)
    {
        Id = CodigoValidator.ExigirIdDaConexao(id);
        ReferenciaDaCredencial = CodigoValidator.ExigirReferenciaDeCredencial(referenciaDaCredencial);
    }

    public string Id { get; }
    public string ReferenciaDaCredencial { get; }
    public string VariavelDoHost => ReferenciaDaCredencial[PrefixoDaReferencia.Length..];

    // Uma variável do host que guarda credencial do provedor de código: nunca vai para o ambiente de um agente.
    public static bool VariavelReservada(string nome) =>
        nome.StartsWith(PrefixoDaVariavelDoHost, StringComparison.OrdinalIgnoreCase)
        || nome.Equals(PrefixoDaVariavelDoHost.TrimEnd('_'), StringComparison.OrdinalIgnoreCase);
}
