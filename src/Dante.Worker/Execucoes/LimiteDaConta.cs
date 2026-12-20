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
public sealed class LimiteDaConta(ControleDeContas? contas, AgentKind conta)
{
    private readonly object gate = new();
    private Task<DateTimeOffset>? registro;
    private string? texto;

    // Recusa nova vista pelo driver: fecha a conta e relê o reset, mesmo depois de um limite anterior do passo.
    public void Recusa(string? erro)
    {
        if (!ErroDeLimiteDoProvedor.Parece(erro)) return;
        lock (gate) Novo(erro!);
    }

    // Repetição possível de uma recusa (evento, registro, desfecho): fecha a conta sem esperar a leitura do reset. A leitura
    // segue sozinha e nunca lança.
    public void Receber(string? erro) => _ = Registrar(erro);

    // Começo de um turno (ou fim bem-sucedido do anterior): a causa da próxima falha é só o que este turno trouxer.
    public void IniciarTurno()
    {
        lock (gate) texto = null;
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
