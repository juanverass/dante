namespace Dante.WebApi.EventosWeb;

// Limites dos eventos em tempo real da web (#418, AD-138). Fixos na composição, sem chave de configuração nova; os testes
// trocam o registro para encurtar os prazos.
public sealed record OpcoesDosEventosWeb
{
    // Intervalo entre leituras do banco pelo leitor único do processo.
    public TimeSpan Intervalo { get; init; } = TimeSpan.FromSeconds(1);
    // Sem evento para o cliente, um quadro "vivo" (com o cursor como id) a cada batimento.
    public TimeSpan Batimento { get; init; } = TimeSpan.FromSeconds(15);
    // De quanto em quanto tempo cada conexão confere se a sessão ainda existe: revogar fecha o fluxo nesse prazo.
    public TimeSpan ConferenciaDaSessao { get; init; } = TimeSpan.FromSeconds(2);
    // Cada quadro tem esse prazo para ser escrito; sem isso, a conexão cai e o cliente retoma pelo último id.
    public TimeSpan PrazoDeEscrita { get; init; } = TimeSpan.FromSeconds(10);
    // Quanto o navegador espera para reconectar sozinho (campo retry do SSE).
    public TimeSpan Reconexao { get; init; } = TimeSpan.FromSeconds(3);
    // Eventos do dono guardados para retomada. É toda a memória que os clientes ocupam: cada conexão guarda só o próprio
    // cursor, e quem fica para trás do mais antigo recebe "recarregar".
    public int CapacidadeDoHistorico { get; init; } = 1024;
    // Eventos por quadro de escrita.
    public int TamanhoDoLote { get; init; } = 64;
    // Conexões de eventos abertas ao mesmo tempo por sessão.
    public int ConexoesPorSessao { get; init; } = 3;
}
