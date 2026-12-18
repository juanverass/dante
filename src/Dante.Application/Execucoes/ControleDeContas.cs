using Dante.Application.Agentes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Limites de uma conta de provider (Orquestracao:Contas:<Claude|Codex>). O padrão é uma sessão por conta: paralelismo é sempre
// escolha explícita do host.
public sealed record OpcoesDaConta(int SessoesSimultaneas = 1, int LimiarPercentual = OpcoesDaConta.LimiarPadrao)
{
    // Abaixo do limiar da continuidade (98%): várias sessões gastam a mesma conta ao mesmo tempo.
    public const int LimiarPadrao = 95;
    public const int MaximoDeSessoes = 16;

    public void Validar()
    {
        if (SessoesSimultaneas is < 1 or > MaximoDeSessoes)
            throw new ArgumentException($"SessoesSimultaneas da conta precisa ser de 1 a {MaximoDeSessoes}.");
        if (LimiarPercentual is < 50 or > 100) throw new ArgumentException("LimiarPercentual da conta precisa ser de 50 a 100.");
    }
}

public sealed record SituacaoDaContaDto(AgentKind Conta, int SessoesAtivas, int SessoesSimultaneas, int LimiarPercentual,
    DateTimeOffset? SaturadaAte);

// Controle compartilhado das contas dos providers (#369, AD-96). Cada CLI tem um login neste Worker, então todas as
// execuções, de todos os projetos, disputam as mesmas vagas e a mesma cota:
// * vaga: no máximo SessoesSimultaneas passos por conta, contados em memória (um Worker por banco, AD-72);
// * cota: no limiar ou sem leitura confiável, o passo não começa e volta à fila até o reset (ou a reconsulta);
// * limite real do provider: satura a conta para todas as execuções, não só para a que o recebeu;
// * credencial: sem validade para uma sessão, o host renova o login antes de despachar (AD-141), uma renovação por conta
//   de cada vez e só sem escrita ativa da conta (a troca revoga o access token que as sessões em andamento usam); enquanto
//   não renova, o passo espera em vez de falhar a execução.
// Nada aqui inicia sessão nem decide troca de agente (isso é da continuidade, AD-84).
public sealed class ControleDeContas(
    IReadOnlyDictionary<AgentKind, OpcoesDaConta> opcoes,
    IUsageQuotaReader cotas,
    ICredencialDoAgente? credencial = null,
    TimeProvider? relogio = null)
{
    internal static readonly TimeSpan EsperaPorVaga = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan Reconsulta = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan EsperaSemReset = TimeSpan.FromMinutes(15);
    // Mesmo com reset distante, reconsulta: a janela pode mudar antes.
    internal static readonly TimeSpan EsperaMaxima = TimeSpan.FromHours(1);
    // A CLI do Claude renova o login a menos de 5 min do vencimento.
    internal static readonly TimeSpan JanelaDeRenovacao = TimeSpan.FromMinutes(4);
    // Depois de uma renovação que falhou, a próxima tentativa espera: cada troca consome o refresh token do host.
    internal static readonly TimeSpan EsperaPorSessoesAtivas = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan EsperaAposFalhaDaRenovacao = TimeSpan.FromMinutes(15);

    // Início do motivo de toda espera por credencial: é o que a fila grava no trabalho e o que a esteira mostra (AD-141).
    public const string AguardandoRenovacao = "Aguardando renovação de credencial";

    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<AgentKind, int> ativas = [];
    private readonly Dictionary<AgentKind, DateTimeOffset> saturadas = [];
    private readonly Dictionary<AgentKind, SemaphoreSlim> renovacoes = [];
    private readonly Dictionary<AgentKind, DateTimeOffset> renovacaoFalhouAte = [];
    // Escritas em andamento: cada uma tem só a cópia do access token do host no sandbox, sem como renovar.
    private readonly Dictionary<AgentKind, int> escritas = [];

    // Ocupa uma vaga até o descarte. conferirCota: falso quando a continuidade da execução lê a cota e decide por ela.
    public async Task<IDisposable> OcuparAsync(AgentKind conta, bool escrita, bool conferirCota,
        CancellationToken cancellationToken)
    {
        var limites = opcoes[conta];
        lock (gate)
        {
            var atual = ativas.GetValueOrDefault(conta);
            if (atual >= limites.SessoesSimultaneas)
                throw new ContaIndisponivelException($"as {limites.SessoesSimultaneas} vaga(s) da conta {conta} estão ocupadas",
                    relogio.GetUtcNow() + EsperaPorVaga);
            ativas[conta] = atual + 1;
        }
        var vaga = new Vaga(this, conta);
        try
        {
            if (conferirCota) await ConferirCotaAsync(conta, limites, cancellationToken);
            // Só a escrita recebe credencial do host (sandbox de SO, AD-78).
            if (escrita)
            {
                await ConferirCredencialAsync(conta, cancellationToken);
                vaga.ComEscrita();
            }
            return vaga;
        }
        catch
        {
            vaga.Dispose();
            throw;
        }
    }

    // Erro real de limite devolvido pelo provider: vale mais que a leitura. Devolve até quando a conta fica parada.
    public async Task<DateTimeOffset> RegistrarLimiteAsync(AgentKind conta, CancellationToken cancellationToken)
    {
        (cotas as LeitorDeCotaCompartilhado)?.Esquecer(conta);
        var leitura = await LerAsync(conta, cancellationToken);
        var agora = relogio.GetUtcNow();
        var ate = leitura is { Situacao: SituacaoDaCota.Saturada, LiberaEm: { } libera } && libera > agora ? libera
            : agora + EsperaSemReset;
        lock (gate)
        {
            if (!saturadas.TryGetValue(conta, out var anterior) || anterior < ate) saturadas[conta] = ate;
            return saturadas[conta];
        }
    }

    public IReadOnlyList<SituacaoDaContaDto> Situacao()
    {
        lock (gate)
            return opcoes.OrderBy(par => par.Key).Select(par => new SituacaoDaContaDto(par.Key, ativas.GetValueOrDefault(par.Key),
                par.Value.SessoesSimultaneas, par.Value.LimiarPercentual, SaturadaAte(par.Key))).ToArray();
    }

    private async Task ConferirCotaAsync(AgentKind conta, OpcoesDaConta limites, CancellationToken cancellationToken)
    {
        DateTimeOffset? saturada;
        lock (gate) saturada = SaturadaAte(conta);
        if (saturada is { } ate)
            throw new ContaIndisponivelException($"a conta {conta} atingiu o limite do provider", Limitada(ate));
        var leitura = await LerAsync(conta, cancellationToken);
        if (leitura.Situacao == SituacaoDaCota.Disponivel) return;
        throw new ContaIndisponivelException($"conta {conta}: {leitura.Motivo}", leitura.Situacao == SituacaoDaCota.Saturada
            ? Limitada(leitura.LiberaEm ?? relogio.GetUtcNow() + EsperaSemReset)
            : relogio.GetUtcNow() + Reconsulta);
    }

    private async Task ConferirCredencialAsync(AgentKind conta, CancellationToken cancellationToken)
    {
        if (credencial?.Conferir(conta) is not { } recusa) return;
        // Uma renovação por conta de cada vez: quem espera confere de novo e não troca um refresh token já trocado.
        SemaphoreSlim renovacao;
        lock (gate)
            if (!renovacoes.TryGetValue(conta, out renovacao!)) renovacoes[conta] = renovacao = new SemaphoreSlim(1, 1);
        await renovacao.WaitAsync(cancellationToken);
        DateTimeOffset? proximaTentativa = null;
        var semRenovacaoPropria = false;
        try
        {
            if (credencial.Conferir(conta) is not { } atual) return;
            recusa = atual;
            var agora = relogio.GetUtcNow();
            DateTimeOffset falhou;
            lock (gate) falhou = renovacaoFalhouAte.GetValueOrDefault(conta);
            int ativas;
            lock (gate) ativas = escritas.GetValueOrDefault(conta);
            if (falhou > agora) proximaTentativa = falhou;
            else if (ativas > 0)
            {
                // A troca revogaria o access token das escritas em andamento. Novas escritas também esperam aqui, então as
                // ativas terminam dentro do prazo da sessão e a renovação acontece em seguida.
                recusa = recusa with { Motivo = $"{ativas} sessão(ões) de escrita em andamento usam o login atual; a renovação espera elas terminarem" };
                proximaTentativa = agora + EsperaPorSessoesAtivas;
            }
            else
            {
                switch (await credencial.RenovarAsync(conta, cancellationToken))
                {
                    case true:
                        lock (gate) renovacaoFalhouAte.Remove(conta);
                        if (credencial.Conferir(conta) is not { } depois) return;
                        recusa = depois;
                        break;
                    case false:
                        proximaTentativa = relogio.GetUtcNow() + EsperaAposFalhaDaRenovacao;
                        lock (gate) renovacaoFalhouAte[conta] = proximaTentativa.Value;
                        break;
                    default:
                        semRenovacaoPropria = true;
                        // Host sem renovação própria: perto do vencimento, qualquer uso da CLI no host renova o login, e a
                        // leitura de cota é o uso sem custo de modelo.
                        if (recusa.VenceEm is { } vence && vence - agora <= JanelaDeRenovacao)
                        {
                            (cotas as LeitorDeCotaCompartilhado)?.Esquecer(conta);
                            await LerAsync(conta, cancellationToken);
                            if (credencial.Conferir(conta) is not { } aposLeitura) return;
                            recusa = aposLeitura;
                        }
                        break;
                }
            }
        }
        finally
        {
            renovacao.Release();
        }
        var instante = relogio.GetUtcNow();
        var disponivel = proximaTentativa is { } tentativa ? Limitada(tentativa)
            : semRenovacaoPropria && recusa.VenceEm is { } em && em - JanelaDeRenovacao > instante ? Limitada(em - JanelaDeRenovacao)
            : instante + Reconsulta;
        throw new ContaIndisponivelException($"{AguardandoRenovacao}: {recusa.Motivo}", disponivel);
    }

    private Task<LeituraDeCota> LerAsync(AgentKind conta, CancellationToken cancellationToken) =>
        LeituraDeCotaDoAgente.LerAsync(cotas, conta, opcoes[conta].LimiarPercentual, relogio.GetUtcNow, cancellationToken);

    private DateTimeOffset? SaturadaAte(AgentKind conta) =>
        saturadas.TryGetValue(conta, out var ate) && ate > relogio.GetUtcNow() ? ate : null;

    private DateTimeOffset Limitada(DateTimeOffset ate)
    {
        var agora = relogio.GetUtcNow();
        return ate - agora > EsperaMaxima ? agora + EsperaMaxima : ate - agora < EsperaPorVaga ? agora + EsperaPorVaga : ate;
    }

    private sealed class Vaga(ControleDeContas controle, AgentKind conta) : IDisposable
    {
        private int liberada;
        private bool escrita;

        public void ComEscrita()
        {
            lock (controle.gate)
            {
                controle.escritas[conta] = controle.escritas.GetValueOrDefault(conta) + 1;
                escrita = true;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref liberada, 1) == 1) return;
            lock (controle.gate)
            {
                controle.ativas[conta]--;
                if (escrita) controle.escritas[conta]--;
            }
        }
    }
}
