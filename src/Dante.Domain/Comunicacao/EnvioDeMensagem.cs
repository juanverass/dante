using Dante.Domain.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Domain.Comunicacao;

public enum EstadoDoEnvioDeMensagem
{
    // Reservado antes da rede. Sem desfecho gravado, é tratado como Incerto: pode ter saído.
    Reservado = 0,
    // O canal provou a entrega ao canal (identificador da mensagem no canal).
    Enviado = 1,
    // O canal provou que nada saiu.
    NaoEnviado = 2,
    // Sem prova do canal: nunca é repetido.
    Incerto = 3
}

// Livro de envios do módulo comunicacao (#429, AD-127): uma linha por tentativa, gravada antes de qualquer rede. A aprovação do
// ledger e a chave de idempotência no canal são únicas, então uma segunda tentativa da mesma aprovação ou da mesma chave nunca
// chega ao canal, nem depois de uma queda no meio do envio. As reservas contam nos limites do projeto.
public sealed class EnvioDeMensagem : EntidadeBase
{
    public const int TamanhoMaximoDaChave = 100;
    public const int TamanhoMaximoDaProva = 200;
    public const int TamanhoMaximoDoMotivo = 500;

    private EnvioDeMensagem()
    {
    }

    public EnvioDeMensagem(Guid idAprovacao, Guid idProjeto, string canal, string destinatario, string chaveDeIdempotencia,
        string hashDoConteudo, DateTimeOffset reservadoEm)
    {
        if (idAprovacao == Guid.Empty) throw new ArgumentException("Aprovação obrigatória.", nameof(idAprovacao));
        if (idProjeto == Guid.Empty) throw new ArgumentException("Projeto obrigatório.", nameof(idProjeto));
        if (string.IsNullOrWhiteSpace(chaveDeIdempotencia) || chaveDeIdempotencia.Length > TamanhoMaximoDaChave)
            throw new ArgumentException("Chave de idempotência inválida.", nameof(chaveDeIdempotencia));
        if (!PayloadDaAcao.HashValido(hashDoConteudo)) throw new ArgumentException("Hash do conteúdo inválido.", nameof(hashDoConteudo));
        IdAprovacao = idAprovacao;
        IdProjeto = idProjeto;
        Canal = ModeloDeMensagem.ExigirCanal(canal);
        Destinatario = DestinatarioDaMensagem.Normalizar(destinatario);
        if (Destinatario != destinatario) throw new ArgumentException("Destinatário fora da forma normalizada.", nameof(destinatario));
        ChaveDeIdempotencia = chaveDeIdempotencia;
        HashDoConteudo = hashDoConteudo;
        ReservadoEm = reservadoEm.ToUniversalTime();
    }

    public Guid IdAprovacao { get; private set; }
    public Guid IdProjeto { get; private set; }
    public string Canal { get; private set; } = "";
    public string Destinatario { get; private set; } = "";
    public string ChaveDeIdempotencia { get; private set; } = "";
    public string HashDoConteudo { get; private set; } = "";
    public EstadoDoEnvioDeMensagem Estado { get; private set; } = EstadoDoEnvioDeMensagem.Reservado;
    public DateTimeOffset ReservadoEm { get; private set; }
    public DateTimeOffset? EncerradoEm { get; private set; }
    // Identificador da mensagem no canal, quando ele provou o envio.
    public string? Prova { get; private set; }
    public string? Motivo { get; private set; }

    public void RegistrarEnviado(string prova, DateTimeOffset quando)
    {
        if (string.IsNullOrWhiteSpace(prova) || prova.Length > TamanhoMaximoDaProva || prova.Any(char.IsControl))
            throw new ArgumentException("Prova do canal inválida.", nameof(prova));
        Encerrar(EstadoDoEnvioDeMensagem.Enviado, quando);
        Prova = prova;
    }

    public void RegistrarNaoEnviado(string motivo, DateTimeOffset quando)
    {
        Encerrar(EstadoDoEnvioDeMensagem.NaoEnviado, quando);
        Motivo = Cortar(motivo);
    }

    public void RegistrarIncerto(string motivo, DateTimeOffset quando)
    {
        Encerrar(EstadoDoEnvioDeMensagem.Incerto, quando);
        Motivo = Cortar(motivo);
    }

    private void Encerrar(EstadoDoEnvioDeMensagem estado, DateTimeOffset quando)
    {
        if (Estado != EstadoDoEnvioDeMensagem.Reservado)
            throw new TransicaoInvalidaException("envio de mensagem", Estado.ToString(), estado.ToString());
        Estado = estado;
        EncerradoEm = quando.ToUniversalTime() < ReservadoEm ? ReservadoEm : quando.ToUniversalTime();
    }

    private static string Cortar(string motivo)
    {
        var limpo = string.IsNullOrWhiteSpace(motivo) ? "Sem motivo informado." : motivo.Trim();
        return limpo.Length <= TamanhoMaximoDoMotivo ? limpo : limpo[..(TamanhoMaximoDoMotivo - 1)] + "…";
    }
}
