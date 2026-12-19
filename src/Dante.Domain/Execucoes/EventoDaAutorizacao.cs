using Dante.Domain.Comum;

namespace Dante.Domain.Execucoes;

public enum TipoDeEventoDaAutorizacao
{
    Proposta,
    Confirmada,
    Pausada,
    Retomada,
    Revogada,
    CapacidadeAlterada
}

// O que o dono fez com uma autorização, quando e por qual interface (#480, AD-154). Só acrescentado, na mesma transação da mudança: uma
// operação sem prazo precisa dizer, meses depois, quem a pausou ou mudou a capacidade.
public sealed class EventoDaAutorizacao : EntidadeBase
{
    public const int TamanhoMaximoDoAutor = 64;

    private EventoDaAutorizacao()
    {
    }

    public EventoDaAutorizacao(AutorizacaoPrevia autorizacao, TipoDeEventoDaAutorizacao tipo, string autor, DateTimeOffset quando,
        string? detalhe = null)
    {
        ArgumentNullException.ThrowIfNull(autorizacao);
        if (string.IsNullOrWhiteSpace(autor) || autor.Length > TamanhoMaximoDoAutor)
            throw new ArgumentException("Autor do evento inválido.", nameof(autor));
        (IdAutorizacao, Tipo, Autor, Quando, Detalhe) = (autorizacao.Id, tipo, autor, quando, Execucao.TextoOpcional(detalhe));
    }

    public Guid IdAutorizacao { get; private set; }
    public TipoDeEventoDaAutorizacao Tipo { get; private set; }
    public string Autor { get; private set; } = "";
    public DateTimeOffset Quando { get; private set; }
    public string? Detalhe { get; private set; }
}
