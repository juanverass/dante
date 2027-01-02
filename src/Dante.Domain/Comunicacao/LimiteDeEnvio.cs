using System.Globalization;
using Dante.Domain.Comum;

namespace Dante.Domain.Comunicacao;

// Limites de envio de um projeto operacional (#429, AD-127): no projeto e por destinatário, nas últimas 24 horas (sem fuso, como
// na AD-112). Sem limite definido, o projeto não envia. Cada envio reservado conta, qualquer que seja o desfecho: um Incerto pode
// ter chegado. A contagem é feita com esta linha travada (FOR UPDATE), na aplicação e de novo no banco, então pedidos simultâneos
// nunca passam do limite.
public sealed class LimiteDeEnvio : EntidadeBase
{
    public const int MaximoPorDiaPermitido = 10_000;
    public static readonly TimeSpan Janela = TimeSpan.FromHours(24);

    private LimiteDeEnvio()
    {
    }

    public LimiteDeEnvio(Guid idProjeto, int maximoPorDia, int maximoPorDestinatarioPorDia, long idDoAutor, DateTimeOffset quando)
    {
        if (idProjeto == Guid.Empty) throw new ArgumentException("Projeto obrigatório.", nameof(idProjeto));
        IdProjeto = idProjeto;
        Redefinir(maximoPorDia, maximoPorDestinatarioPorDia, idDoAutor, quando);
    }

    public Guid IdProjeto { get; private set; }
    public int MaximoPorDia { get; private set; }
    public int MaximoPorDestinatarioPorDia { get; private set; }
    public long IdDoAutor { get; private set; }
    public DateTimeOffset AtualizadoEm { get; private set; }

    public void Redefinir(int maximoPorDia, int maximoPorDestinatarioPorDia, long idDoAutor, DateTimeOffset quando)
    {
        if (maximoPorDia < 1 || maximoPorDia > MaximoPorDiaPermitido)
            throw new ArgumentOutOfRangeException(nameof(maximoPorDia), $"O limite do projeto é de 1 a {MaximoPorDiaPermitido} por dia.");
        if (maximoPorDestinatarioPorDia < 1 || maximoPorDestinatarioPorDia > maximoPorDia)
            throw new ArgumentOutOfRangeException(nameof(maximoPorDestinatarioPorDia),
                "O limite por destinatário é de 1 até o limite do projeto.");
        MaximoPorDia = maximoPorDia;
        MaximoPorDestinatarioPorDia = maximoPorDestinatarioPorDia;
        IdDoAutor = idDoAutor;
        AtualizadoEm = quando.ToUniversalTime();
    }

    // O que impede mais um envio, dadas as reservas na janela (do projeto e do destinatário); nulo se cabe.
    public string? FaltaPara(int reservadosNoProjeto, int reservadosParaODestinatario)
    {
        if (reservadosNoProjeto >= MaximoPorDia)
            return $"limite do projeto atingido ({MaximoPorDia.ToString(CultureInfo.InvariantCulture)} em 24 horas)";
        if (reservadosParaODestinatario >= MaximoPorDestinatarioPorDia)
            return $"limite do destinatário atingido ({MaximoPorDestinatarioPorDia.ToString(CultureInfo.InvariantCulture)} em 24 horas)";
        return null;
    }
}
