using Dante.Application.Execucoes;
using Dante.Domain.Agentes;

namespace Dante.Worker.Execucoes;

// Limite real do provider recebido por um passo da fila (#403, AD-133). O passo cria um por sessão de agente, e quem vê o
// erro primeiro o entrega aqui: a conta para de admitir na hora, antes de o executor ler o reset, fechar a sessão, gravar o
// resultado ou avisar o dono. Vale também quando a entrega do agente já foi gravada no mesmo turno.
//
// Duas coisas separadas:
// * a saturação da conta: todo limite recebido fecha a conta no ControleDeContas. Uma recusa vista pelo driver (Recusa) é
//   sempre nova (outro 429 depois de um willRetry, outro pedido recusado) e relê o reset, ainda que o prazo anterior tenha
//   expirado ou que o novo reset seja mais longo. Os demais caminhos (evento do turno, falha do registro, texto final: Receber,
//   Registrar) podem repetir a mesma recusa; registram de novo quando o turno atual ainda não viu limite ou quando a conta já
//   está aberta (o prazo do limite anterior passou, então este é outro limite);
// * a causa da falha do turno atual: só um limite visto NESTE turno decide o desfecho por limite. IniciarTurno marca o começo
//   de cada turno e o fim bem-sucedido de um turno também encerra a causa: um 429 com nova tentativa num turno concluído não
//   faz de uma falha comum seguinte (lembrete, validação, credencial) um limite. A conta segue fechada pelo prazo dele.
//
// Recusa de credencial (#511, AD-168): HTTP 401, authentication_failed ou token OAuth revogado, vista por qualquer um desses caminhos,
// marca o turno atual, independente do limite (um não apaga o outro). Como o LimiteDaConta é de uma sessão de um passo, a recusa só
// muda o desfecho desse passo: quem o executa pede EsperaPorCredencial e devolve o trabalho à fila em espera, sem falhar. Um turno
// concluído (TurnoConcluido) diz à conta que a credencial serve de novo, mas só libera a espera quando a admissão deste passo (a vaga
// da OcuparAsync) é a de teste da conferência ou veio depois da renovação: a marca é a da admissão, nunca a do instante em que a
// sessão abre. Um passo admitido antes da recusa de outro, que prepara a worktree e só abre a sessão depois, conclui com sucesso para
// si, sem reabrir a conta. Sem admissão (sem controle de contas), nada libera.
public sealed class LimiteDaConta(ControleDeContas? contas, AgentKind conta, IDisposable? admissao = null)
{
    private readonly object gate = new();
    private Task<DateTimeOffset>? registro;
    private string? texto;
    private bool credencialRecusada;
    private string? sessao;
    private string? preparoFalhou;
    private long? marca = contas?.MarcaDaAdmissao(conta, admissao);

    // Recusa nova vista pelo driver: fecha a conta e relê o reset, mesmo depois de um limite anterior do passo.
    public void Recusa(string? erro)
    {
        Credencial(erro);
        if (!ErroDeLimiteDoProvedor.Parece(erro)) return;
        lock (gate) Novo(erro!);
    }

    // Repetição possível de uma recusa (evento, registro, desfecho): fecha a conta sem esperar a leitura do reset. A leitura
    // segue sozinha e nunca lança.
    public void Receber(string? erro)
    {
        Credencial(erro);
        _ = Registrar(erro);
    }

    // Começo de um turno: a causa da próxima falha é só o que este turno trouxer.
    public void IniciarTurno()
    {
        lock (gate)
        {
            texto = null;
            credencialRecusada = false;
        }
    }

    // Fim bem-sucedido de um turno: encerra a causa, como no começo de um turno, e a credencial da conta serviu (#511, AD-168).
    public void TurnoConcluido()
    {
        IniciarTurno();
        long? emVigor;
        lock (gate) emVigor = marca;
        if (emVigor is { } admitida) contas?.CredencialAceita(conta, admitida);
    }

    // O passo devolveu a vaga ao fim de uma sessão e foi readmitido para a seguinte (#498, AD-164): a marca passa a ser a da admissão
    // nova, que pode ser a de teste da conferência. Continua sendo a de uma admissão, nunca a do instante em que a sessão abre.
    public void Readmitido(IDisposable? admissao)
    {
        lock (gate) marca = contas?.MarcaDaAdmissao(conta, admissao);
    }

    // Uma sessão deste passo vai abrir agora: ainda sem identificador. A marca da credencial continua a da admissão, e o preparo
    // da credencial é refeito do zero nesta abertura.
    public void AbrindoSessao()
    {
        lock (gate)
        {
            sessao = null;
            preparoFalhou = null;
        }
    }

    // O registro de sessões viu a abertura desta sessão falhar no preparo da credencial da escrita (#513, AD-170), pela exceção
    // tipada do lançador; o motivo é o seguro, sem o token. Nunca vem de texto do agente ou do provider.
    public void PreparoDaCredencialFalhou(string motivo)
    {
        lock (gate) preparoFalhou = motivo;
    }

    // O turno atual viu a credencial recusada pelo provider, ou o erro final é essa recusa.
    public bool CredencialRecusada(string? erroFinal = null)
    {
        lock (gate) return credencialRecusada || ErroDeCredencialDoProvedor.Parece(erroFinal);
    }

    // A sessão (S…) deste passo que está aberta agora: quem abre a sessão a informa, para o motivo dizer qual recebeu a recusa.
    public string? Sessao
    {
        get { lock (gate) return sessao; }
        set { lock (gate) sessao = value; }
    }

    // A espera do passo cuja sessão recebeu a recusa (#511, AD-168): registrada na conta, com a sessão, o instante e a próxima
    // conferência. Nulo quando a falha atual não é recusa de credencial. Sem sessão informada, a recusa veio na abertura.
    //
    // Preparo da credencial da escrita que falhou na abertura (#513, AD-170): o passo também espera, com o motivo seguro do preparo,
    // mas isso não é recusa do provider: nada é registrado na conta (nem contagem, nem aviso de recusas seguidas). A próxima
    // admissão confere a referência de novo e a sessão seguinte refaz o preparo do zero.
    public EsperaPorCredencialDto? EsperaPorCredencial(string? erroFinal = null)
    {
        string? preparo;
        lock (gate) preparo = preparoFalhou;
        if (preparo is not null)
            return new EsperaPorCredencialDto($"{ControleDeContas.AguardandoRenovacao} da conta {conta}: {preparo}",
                DateTimeOffset.UtcNow + ControleDeContas.ReleituraDaReferencia, 0, null);
        if (!CredencialRecusada(erroFinal)) return null;
        var recebeu = Sessao ?? "em abertura";
        return contas?.RegistrarRecusaDeCredencial(conta, recebeu) ??
               ControleDeContas.EsperaSemControle(conta, recebeu, DateTimeOffset.UtcNow);
    }

    private void Credencial(string? erro)
    {
        if (!ErroDeCredencialDoProvedor.Parece(erro)) return;
        lock (gate) credencialRecusada = true;
    }

    // O registro deste passo, com o prazo da conta ao fim de todas as leituras de reset do passo, quando a falha atual é de
    // limite: este erro, ou um limite já visto no turno atual quando o erro final é genérico (o fim do turno sem mensagem,
    // "Turno falhou."). Nulo sem controle de contas, ou quando nem este erro nem o turno atual trouxe limite do provider.
    public Task<DateTimeOffset>? Registrar(string? erro)
    {
        lock (gate)
        {
            if (ErroDeLimiteDoProvedor.Parece(erro))
            {
                if (texto is null || contas?.LimiteDoProviderAte(conta) is null) Novo(erro!);
                else texto = erro;
            }
            return texto is null ? null : registro;
        }
    }

    // O texto do provider que trouxe o último limite do turno atual, com ou sem controle de contas; nulo quando o turno atual não
    // viu limite. É o que decide o desfecho do passo quando o erro final é genérico.
    public string? Erro
    {
        get { lock (gate) return texto; }
    }

    // Sob o gate. A conta fecha já na chamada de RegistrarLimiteAsync; o registro do passo espera também as leituras anteriores,
    // e o prazo devolvido é o maior (um limite seguinte nunca encurta o prazo).
    private void Novo(string erro)
    {
        texto = erro;
        if (contas?.RegistrarLimiteAsync(conta, CancellationToken.None) is not { } leitura) return;
        registro = registro is { } anterior ? Maior(anterior, leitura) : leitura;
    }

    private static async Task<DateTimeOffset> Maior(Task<DateTimeOffset> anterior, Task<DateTimeOffset> nova)
    {
        var (a, b) = (await anterior, await nova);
        return a > b ? a : b;
    }
}
