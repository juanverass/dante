namespace Dante.Application.IntegracaoDeCodigo;

// Label aplicada (Adicionada) ou removida numa Issue, por quem, quando e por qual caminho (#371): Ator é a conta em nome
// de quem a mudança foi feita, e IdDaAppDelegada, a GitHub App que de fato a fez, se houve. Ator nulo é conta apagada:
// nunca autoriza.
public sealed record EventoDeLabelDto
{
    public EventoDeLabelDto(long id, string label, bool adicionada, UsuarioDeCodigoDto? ator, DateTimeOffset em,
        ProvenienciaDoEvento proveniencia, long? idDaAppDelegada = null)
    {
        Id = CodigoValidator.ExigirPositivo(id, nameof(id));
        Label = CodigoValidator.ExigirLabel(label);
        Adicionada = adicionada;
        Ator = ator;
        Em = em;
        if (!Enum.IsDefined(proveniencia))
            throw new ArgumentOutOfRangeException(nameof(proveniencia), "Proveniência de evento desconhecida.");
        // A App delegada é a prova da delegação: sem ela, a proveniência não é ViaGitHubApp; com ela, não é outra.
        if ((proveniencia == ProvenienciaDoEvento.ViaGitHubApp) != idDaAppDelegada.HasValue)
            throw new ArgumentException("A App delegada acompanha só a proveniência ViaGitHubApp.", nameof(idDaAppDelegada));
        Proveniencia = proveniencia;
        IdDaAppDelegada = idDaAppDelegada is { } app ? CodigoValidator.ExigirPositivo(app, nameof(idDaAppDelegada)) : null;
    }

    public long Id { get; }
    public string Label { get; }
    public bool Adicionada { get; }
    public UsuarioDeCodigoDto? Ator { get; }
    public DateTimeOffset Em { get; }
    public ProvenienciaDoEvento Proveniencia { get; }
    public long? IdDaAppDelegada { get; }
}
