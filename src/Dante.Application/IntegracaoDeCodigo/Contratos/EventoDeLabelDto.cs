namespace Dante.Application.IntegracaoDeCodigo;

// Label aplicada (Adicionada) ou removida numa Issue, por quem e quando. Ator nulo é conta apagada: nunca autoriza.
public sealed record EventoDeLabelDto
{
    public EventoDeLabelDto(long id, string label, bool adicionada, UsuarioDeCodigoDto? ator, DateTimeOffset em)
    {
        Id = CodigoValidator.ExigirPositivo(id, nameof(id));
        Label = CodigoValidator.ExigirLabel(label);
        Adicionada = adicionada;
        Ator = ator;
        Em = em;
    }

    public long Id { get; }
    public string Label { get; }
    public bool Adicionada { get; }
    public UsuarioDeCodigoDto? Ator { get; }
    public DateTimeOffset Em { get; }
}
