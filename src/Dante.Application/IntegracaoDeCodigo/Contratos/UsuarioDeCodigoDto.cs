namespace Dante.Application.IntegracaoDeCodigo;

// Autor ou ator no provedor. Id é o identificador numérico imutável (o login pode ser renomeado e reaproveitado); só
// Humano verdadeiro (conta do tipo usuário, não App nem bot) pode autorizar uma Issue para a esteira.
public sealed record UsuarioDeCodigoDto
{
    public UsuarioDeCodigoDto(long id, string login, bool humano)
    {
        Id = CodigoValidator.ExigirPositivo(id, nameof(id));
        Login = CodigoValidator.ExigirLogin(login);
        Humano = humano;
    }

    public long Id { get; }
    public string Login { get; }
    public bool Humano { get; }
}
