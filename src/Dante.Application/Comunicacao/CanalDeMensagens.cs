namespace Dante.Application.Comunicacao;

// Porta neutra de envio por um canal (#429, AD-127). Só o comando tipado: nenhum método aceita endpoint, cabeçalho ou payload livres.
// Quem chama é o caso de uso das mensagens, de dentro da execução de uma mensagem.enviar aprovada pelo gateway da AD-72, depois de
// reservar o envio e de conferir a aprovação no ledger e a supressão (IConferenciaDeEnvioAutorizado); agente nenhum alcança esta porta.
//
// Cada adaptador (canal real, Issue própria):
// 1. confere de novo a autorização pelo IConferenciaDeEnvioAutorizado; sem conferência, nada sai (fail-closed);
// 2. resolve a credencial no host, nunca no comando;
// 3. envia uma vez, com a chave de idempotência do comando quando o canal a aceita;
// 4. só devolve Enviada com a prova do canal (o identificador da mensagem nele) e NaoEnviada quando o canal provou que nada saiu.
//    Sem prova, SemProva: o desfecho é Incerto e o envio nunca é repetido.
//
// Classe base, não interface: é o ponto de extensão dos adaptadores de cada canal, que vêm em Issues próprias. Nenhum é registrado
// nesta entrega, e sem adaptador do canal todo pedido e toda execução recusam.
public abstract class CanalDeMensagens
{
    // Nome do canal atendido, na forma de ModeloDeMensagem.Canal.
    public abstract string Canal { get; }

    public abstract Task<ResultadoDoEnvioNoCanal> EnviarAsync(ComandoDeEnvioDeMensagem comando,
        CancellationToken cancellationToken = default);
}

// Exatamente o que a aprovação gravou, com a autorização (ID e hash) e a reserva do envio.
public sealed record ComandoDeEnvioDeMensagem(
    Guid IdAprovacao,
    string HashDaAprovacao,
    Guid IdEnvio,
    string Canal,
    string Destinatario,
    string Conteudo,
    string ChaveDeIdempotencia);

public abstract record ResultadoDoEnvioNoCanal
{
    private ResultadoDoEnvioNoCanal()
    {
    }

    // Prova do canal: o identificador da mensagem nele.
    public sealed record Enviada(string Prova) : ResultadoDoEnvioNoCanal;

    // O canal provou que nada saiu (recusa antes de aceitar a mensagem).
    public sealed record NaoEnviada(string Motivo) : ResultadoDoEnvioNoCanal;

    // Sem prova de um lado nem do outro: Incerto, nunca repetido.
    public sealed record SemProva(string Motivo) : ResultadoDoEnvioNoCanal;
}

// Conferência da autorização de um envio (#429, AD-127), chamada antes de qualquer rede: a aprovação do ledger está EmExecucao, é
// mensagem.enviar, tem o hash do comando, o payload gravado tem esse hash e os parâmetros são os do comando; e o destinatário não
// está suprimido agora. Nulo quando confere; senão o motivo, sem destinatário nem conteúdo.
public interface IConferenciaDeEnvioAutorizado
{
    Task<string?> ConferirAsync(ComandoDeEnvioDeMensagem comando, CancellationToken cancellationToken = default);
}
