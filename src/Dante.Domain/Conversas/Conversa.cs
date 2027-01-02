using System.Text.RegularExpressions;
using Dante.Domain.Comum;

namespace Dante.Domain.Conversas;

// Conversa individual persistente de um dono com um agente registrado (#415, AD-122). O dono é a identidade de canal por
// onde a conversa nasceu, como nas demandas; as outras interfaces do mesmo dono chegam pelo vínculo do host (AD-106). O
// projeto (orquestracao) e o agente (orquestracao) são referenciados só por Id, sem FK (AD-102); o handle fica para
// resolver a versão atual a cada sessão nova. A sequência das mensagens é contada aqui, sob o token de concorrência da
// linha: duas gravações simultâneas na mesma conversa não repetem um número.
public sealed class Conversa : EntidadeBase
{
    public const int TamanhoMaximoDoCanal = Execucoes.Execucao.TamanhoMaximoDoCanal;
    public const int TamanhoMaximoDoHandle = Agentes.Agente.TamanhoMaximoDoHandle;
    public const int TamanhoMaximoDaChave = 128;

    // \z, não $: o $ aceitaria uma quebra de linha final, que passaria do varchar(128) e não é caractere da chave.
    private static readonly Regex FormatoDaChave = new(@"^[A-Za-z0-9._:/#-]{1,128}\z", RegexOptions.CultureInvariant);

    private Conversa()
    {
    }

    public Conversa(string canalDoDono, long idDoDono, Guid idAgente, string handleDoAgente, Guid? idProjeto,
        DateTimeOffset criadaEm)
    {
        if (string.IsNullOrWhiteSpace(canalDoDono) || canalDoDono.Length > TamanhoMaximoDoCanal)
            throw new ArgumentException("Canal do dono da conversa inválido.", nameof(canalDoDono));
        if (idAgente == Guid.Empty) throw new ArgumentException("Agente da conversa obrigatório.", nameof(idAgente));
        if (string.IsNullOrWhiteSpace(handleDoAgente) || handleDoAgente.Length > TamanhoMaximoDoHandle)
            throw new ArgumentException("Handle do agente da conversa inválido.", nameof(handleDoAgente));
        if (idProjeto == Guid.Empty) throw new ArgumentException("Projeto da conversa inválido.", nameof(idProjeto));
        CanalDoDono = canalDoDono;
        IdDoDono = idDoDono;
        IdAgente = idAgente;
        HandleDoAgente = handleDoAgente;
        IdProjeto = idProjeto;
        // timestamp with time zone só aceita deslocamento zero.
        CriadaEm = criadaEm.ToUniversalTime();
        AtualizadaEm = CriadaEm;
    }

    public string CanalDoDono { get; private set; } = "";
    public long IdDoDono { get; private set; }
    public Guid IdAgente { get; private set; }
    public string HandleDoAgente { get; private set; } = "";
    public Guid? IdProjeto { get; private set; }
    public EstadoDaConversa Estado { get; private set; } = EstadoDaConversa.Ativa;
    public long UltimaSequencia { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }
    public DateTimeOffset AtualizadaEm { get; private set; }

    public static bool ChaveValida(string? chave) => chave is not null && FormatoDaChave.IsMatch(chave);

    // A mensagem do dono, com a chave de idempotência da interface. Só numa conversa ativa.
    public MensagemDaConversa ReceberDoDono(string texto, string chave, DateTimeOffset instante)
    {
        if (Estado != EstadoDaConversa.Ativa) throw new InvalidOperationException("A conversa está encerrada.");
        if (!ChaveValida(chave))
            throw new ArgumentException(
                "Chave da mensagem inválida: até 128 caracteres entre letras, números e . _ : / # -.", nameof(chave));
        return Proxima(AutorDaMensagem.Dono, texto, chave, null, instante);
    }

    // A resposta do agente a uma mensagem do dono desta conversa. Vale também depois de encerrada: o turno começou antes.
    public MensagemDaConversa ResponderCom(MensagemDaConversa pergunta, string texto, DateTimeOffset instante)
    {
        ArgumentNullException.ThrowIfNull(pergunta);
        if (pergunta.IdConversa != Id || pergunta.Autor != AutorDaMensagem.Dono)
            throw new InvalidOperationException("A resposta precisa ser de uma mensagem do dono desta conversa.");
        return Proxima(AutorDaMensagem.Agente, texto, null, pergunta.Id, instante);
    }

    public void Encerrar(DateTimeOffset quando)
    {
        if (Estado == EstadoDaConversa.Encerrada) return;
        Estado = EstadoDaConversa.Encerrada;
        AtualizadaEm = quando.ToUniversalTime();
    }

    private MensagemDaConversa Proxima(AutorDaMensagem autor, string texto, string? chave, Guid? idRespondida,
        DateTimeOffset instante)
    {
        var mensagem = new MensagemDaConversa(Id, UltimaSequencia + 1, autor, texto, chave, idRespondida, instante);
        UltimaSequencia = mensagem.Sequencia;
        AtualizadaEm = mensagem.Instante;
        return mensagem;
    }
}
