using Dante.Application.Agentes;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Limites de uma conta de provider (Orquestracao:Contas:<Claude|Codex>). O padrão é uma sessão por conta: paralelismo é sempre
// escolha explícita do host.
// ReservaParaPessoas (#490, AD-157): vagas que a distribuição justa da fila mantém livres para pedidos de pessoas; o contínuo só usa as
// demais. Nunca todas: com a conta livre e sem pedido de pessoa, o contínuo sempre tem vaga.
// RecusasDeCredencialAteOAviso (#511, AD-168): recusas seguidas da credencial pelo provider, com a mesma credencial do host, antes de
// avisar o dono e parar de testar a conta.
public sealed record OpcoesDaConta(int SessoesSimultaneas = 1, int LimiarPercentual = OpcoesDaConta.LimiarPadrao,
    int ReservaParaPessoas = 0, int RecusasDeCredencialAteOAviso = OpcoesDaConta.RecusasDeCredencialPadrao)
{
    public const int RecusasDeCredencialPadrao = 3;

    // Abaixo do limiar da continuidade (98%): várias sessões gastam a mesma conta ao mesmo tempo.
    public const int LimiarPadrao = 95;
    public const int MaximoDeSessoes = 16;

    public void Validar()
    {
        if (SessoesSimultaneas is < 1 or > MaximoDeSessoes)
            throw new ArgumentException($"SessoesSimultaneas da conta precisa ser de 1 a {MaximoDeSessoes}.");
        if (LimiarPercentual is < 50 or > 100) throw new ArgumentException("LimiarPercentual da conta precisa ser de 50 a 100.");
        if (ReservaParaPessoas < 0 || ReservaParaPessoas >= SessoesSimultaneas)
            throw new ArgumentException("ReservaParaPessoas da conta precisa ser de 0 a SessoesSimultaneas - 1.");
        if (RecusasDeCredencialAteOAviso is < 1 or > 100)
            throw new ArgumentException("RecusasDeCredencialAteOAviso da conta precisa ser de 1 a 100.");
    }
}

// AvisoDaCredencial (#512, AD-169): o que o painel mostra sobre a credencial da conta, sem o token.
public sealed record SituacaoDaContaDto(AgentKind Conta, int SessoesAtivas, int SessoesSimultaneas, int LimiarPercentual,
    DateTimeOffset? SaturadaAte, int ReservaParaPessoas = 0, string? AvisoDaCredencial = null);

// Controle compartilhado das contas dos providers (#369, AD-96). Cada CLI tem um login neste Worker, então todas as
// execuções, de todos os projetos, disputam as mesmas vagas e a mesma cota:
// * vaga: no máximo SessoesSimultaneas passos por conta, contados em memória (um Worker por banco, AD-72);
// * cota: no limiar ou sem leitura confiável, o passo não começa e volta à fila até o reset (ou a reconsulta);
// * limite real do provider: satura a conta para todas as execuções, não só para a que o recebeu, desde o instante em que é
//   recebido (#403, AD-133);
// * credencial: sem validade para uma sessão, o host renova o login antes de despachar (AD-141), uma renovação por conta
//   de cada vez e só sem escrita ativa da conta (a troca revoga o access token que as sessões em andamento usam); enquanto
//   não renova, o passo espera em vez de falhar a execução.
// Nada aqui inicia sessão nem decide troca de agente (isso é da continuidade, AD-84).
public sealed partial class ControleDeContas(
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
    internal static readonly TimeSpan EsperaPorSessoesAtivas = TimeSpan.FromMinutes(1);
    // Depois de uma renovação que falhou, a próxima tentativa espera: cada troca consome o refresh token do host.
    internal static readonly TimeSpan EsperaAposFalhaDaRenovacao = TimeSpan.FromMinutes(15);
    // Credencial que a renovação não resolve (#512, AD-169): a referência é relida neste intervalo, e a conta volta sozinha quando o
    // arquivo é corrigido.
    internal static readonly TimeSpan ReleituraDaReferencia = TimeSpan.FromMinutes(1);

    // Início do motivo de toda espera por credencial: é o que a fila grava no trabalho e o que a esteira mostra (AD-141).
    public const string AguardandoRenovacao = "Aguardando renovação de credencial";

    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<AgentKind, int> ativas = [];
    private readonly Dictionary<AgentKind, DateTimeOffset> saturadas = [];
    // A cota e o reset lidos para o prazo em vigor de cada conta saturada: é o motivo visível da espera (#494, AD-158).
    private readonly Dictionary<AgentKind, string> motivosDaSaturacao = [];
    // Limites recebidos cujo reset ainda está sendo lido: a conta fica fechada até a leitura terminar.
    private readonly Dictionary<AgentKind, int> limitesPendentes = [];
    private readonly Dictionary<AgentKind, SemaphoreSlim> renovacoes = [];
    private readonly Dictionary<AgentKind, DateTimeOffset> renovacaoFalhouAte = [];
    // Escritas em andamento: cada uma tem só a cópia do access token do host no sandbox, sem como renovar.
    private readonly Dictionary<AgentKind, int> escritas = [];
    // Completa na próxima vaga devolvida, de qualquer conta (#498, AD-164).
    private TaskCompletionSource devolvida = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Ocupa uma vaga até o descarte. conferirCota: falso quando a continuidade da execução lê a cota e decide por ela. O limite
    // real do provider (saturação registrada ou leitura do reset pendente) recusa sempre, decida quem decidir a cota (#403).
    // escrita: a sessão usa a cópia do login do host no sandbox de SO; é toda escrita e também a revisão por esse sandbox (#518, AD-173).
    public async Task<IDisposable> OcuparAsync(AgentKind conta, bool escrita, bool conferirCota,
        CancellationToken cancellationToken)
    {
        var limites = opcoes[conta];
        // A vaga reservada pela reivindicação deste trabalho (#490, AD-157) já está contada: a guarda só confere o resto.
        var vaga = AdotarReservada(conta);
        var contadaAqui = vaga is null;
        if (vaga is null)
        {
            var projeto = ProjetoEmCurso;
            var classe = ClasseEmCurso;
            lock (gate)
            {
                var atual = ativas.GetValueOrDefault(conta);
                if (atual >= limites.SessoesSimultaneas)
                    throw new ContaIndisponivelException($"as {limites.SessoesSimultaneas} vaga(s) da conta {conta} estão ocupadas",
                        relogio.GetUtcNow() + EsperaPorVaga, porFaltaDeVaga: true);
                // Na distribuição justa (#490, AD-157), o contínuo não toma vaga reservada para pessoas também fora da reivindicação: na
                // troca de agente e em cada sessão seguinte do mesmo trabalho.
                if (classe == ClasseDoTrabalho.Continuo && limites.SessoesSimultaneas - atual <= limites.ReservaParaPessoas)
                    throw new ContaIndisponivelException(MotivoDaReserva(conta, limites), relogio.GetUtcNow() + EsperaPorVaga,
                        porFaltaDeVaga: true);
                ativas[conta] = atual + 1;
                vaga = new Vaga(this, conta);
                // Troca de agente ou segunda sessão de um trabalho com projeto (#490, AD-157): a vaga conta para o projeto nesta conta.
                if (projeto is not null) ContarNoProjeto(vaga, projeto);
            }
        }
        try
        {
            ConferirSaturacao(conta);
            if (conferirCota) await ConferirCotaAsync(conta, limites, cancellationToken);
            // Só a sessão que recebe a credencial do host (sandbox de SO, AD-78) a confere e reserva.
            if (escrita) await ReservarEscritaAsync(conta, vaga, cancellationToken);
            // Credencial recusada pelo provider (#511, AD-168): depois da reserva da escrita, para a renovação da AD-141 seguir igual.
            vaga.MarcaDaCredencial = await ConferirCredencialRecusadaAsync(conta, cancellationToken);
            // Um limite recebido durante a leitura da cota ou a renovação também vale para esta admissão (#403).
            ConferirSaturacao(conta);
            return vaga;
        }
        catch
        {
            // Vaga contada nesta própria admissão e recusada (cota, credencial, limite): não houve capacidade nova, e quem espera vaga
            // não acorda por ela (#498, AD-164). Sem isso, a recusa por cota de quem espera completaria a própria espera. A reservada
            // pela reivindicação estava contada antes: devolvê-la libera capacidade de verdade.
            if (contadaAqui) vaga.SemAvisoDeDevolucao();
            vaga.Dispose();
            throw;
        }
    }

    // Até quando o limite real do provider fecha a conta (saturação registrada ou leitura do reset pendente); nulo com a conta
    // aberta. Quem já tem a vaga confere aqui antes de abrir outra sessão no mesmo passo (#403, AD-133).
    public DateTimeOffset? LimiteDoProviderAte(AgentKind conta)
    {
        lock (gate) return SaturadaAte(conta);
    }

    // Motivo para não abrir agora outra sessão de escrita numa vaga já ocupada; nulo quando a credencial serve. Não renova: a própria
    // vaga conta como escrita em andamento.
    public string? CredencialInsuficiente(AgentKind conta) => credencial?.Conferir(conta)?.Motivo;

    // Erro real de limite devolvido pelo provider: vale mais que a leitura. Devolve até quando a conta fica parada.
    // A conta para de admitir já na chamada, antes de qualquer espera (#403, AD-133): quem recebe o limite chama aqui antes de
    // ler o reset, fechar a sessão, gravar o resultado ou avisar o dono. Enquanto a leitura do reset não termina, a conta segue
    // fechada; um limite seguinte nunca encurta um prazo ainda válido. Não lança: leitura que falha ou é cancelada fecha a conta
    // pela espera sem reset, então pode rodar sem ninguém esperar por ela.
    public Task<DateTimeOffset> RegistrarLimiteAsync(AgentKind conta, CancellationToken cancellationToken)
    {
        lock (gate) limitesPendentes[conta] = limitesPendentes.GetValueOrDefault(conta) + 1;
        return LerResetAsync(conta, cancellationToken);
    }

    private async Task<DateTimeOffset> LerResetAsync(AgentKind conta, CancellationToken cancellationToken)
    {
        DateTimeOffset ate;
        string motivo;
        try
        {
            (cotas as LeitorDeCotaCompartilhado)?.Esquecer(conta);
            var leitura = await LerAsync(conta, cancellationToken);
            var agora = relogio.GetUtcNow();
            if (leitura is { Situacao: SituacaoDaCota.Saturada, LiberaEm: { } libera } && libera > agora)
            {
                ate = libera;
                motivo = $"cota {leitura.Motivo}, reset em {libera:u}";
            }
            else
            {
                ate = agora + EsperaSemReset;
                motivo = $"reset não lido ({leitura.Motivo}), nova conferência em {ate:u}";
            }
        }
        catch (Exception)
        {
            ate = relogio.GetUtcNow() + EsperaSemReset;
            motivo = $"reset não lido (a leitura da cota falhou), nova conferência em {ate:u}";
        }
        lock (gate)
        {
            limitesPendentes[conta]--;
            if (!saturadas.TryGetValue(conta, out var anterior) || anterior < ate)
            {
                saturadas[conta] = ate;
                motivosDaSaturacao[conta] = motivo;
            }
            return saturadas[conta];
        }
    }

    // Quem espera vaga dentro de um passo já começado (a sessão de correção pela validação, #498, AD-164) acorda pela próxima vaga
    // devolvida em vez de só pelo prazo. Pegue a tarefa antes de tentar ocupar: uma devolução entre a recusa e a espera não se perde.
    // Só a vaga que existia antes da admissão conta como devolvida: a de uma admissão recusada (a própria ou outra) não completa a tarefa.
    public Task ProximaVagaDevolvida()
    {
        lock (gate) return devolvida.Task;
    }

    // A cota da conta para escolher o revisor (#518, AD-173), sem ocupar vaga: o limite real do provider vale mais que a leitura.
    public async Task<LeituraDeCota> LerCotaAsync(AgentKind conta, CancellationToken cancellationToken)
    {
        if (Limitada() is { } antes) return antes;
        var leitura = await LerAsync(conta, cancellationToken);
        return Limitada() ?? leitura;

        LeituraDeCota? Limitada()
        {
            lock (gate)
                return SaturadaAte(conta) is { } ate
                    ? new LeituraDeCota(SituacaoDaCota.Saturada, null, null, ate, relogio.GetUtcNow(),
                        $"a conta {conta} atingiu o limite do provider{(DetalheDaSaturacao(conta) is { } detalhe ? $": {detalhe}" : "")}")
                    : null;
        }
    }

    public IReadOnlyList<SituacaoDaContaDto> Situacao()
    {
        // Fora do gate: o aviso pode ler arquivo do host.
        var avisos = opcoes.Keys.ToDictionary(conta => conta, conta => credencial?.Aviso(conta));
        lock (gate)
            return opcoes.OrderBy(par => par.Key).Select(par => new SituacaoDaContaDto(par.Key, ativas.GetValueOrDefault(par.Key),
                par.Value.SessoesSimultaneas, par.Value.LimiarPercentual, SaturadaAte(par.Key), par.Value.ReservaParaPessoas, avisos[par.Key])).ToArray();
    }

    private async Task ConferirCotaAsync(AgentKind conta, OpcoesDaConta limites, CancellationToken cancellationToken)
    {
        var leitura = await LerAsync(conta, cancellationToken);
        if (leitura.Situacao == SituacaoDaCota.Disponivel) return;
        // Com a credencial da conta recusada pelo provider (#511, AD-168), a leitura que não passa é uma reconferência recusada: o
        // motivo continua o da espera (conta, sessão, instante e próxima conferência), com o prazo atualizado. A cota saturada é
        // limite real e mantém o motivo da cota.
        if (leitura.Situacao != SituacaoDaCota.Saturada &&
            EsperaComODiagnosticoDaRecusa(conta, prazo: null, motivoDoHost: null) is { } espera) throw espera;
        throw new ContaIndisponivelException($"conta {conta}: {leitura.Motivo}", leitura.Situacao == SituacaoDaCota.Saturada
            ? Limitada(leitura.LiberaEm ?? relogio.GetUtcNow() + EsperaSemReset)
            : relogio.GetUtcNow() + Reconsulta);
    }

    // Conferência da credencial e reserva da escrita são uma coisa só, sob o mesmo semáforo da renovação da conta, também quando
    // a credencial já serve. Sem isso, uma aquisição aprovada e ainda não contada deixaria outra ver zero escritas, renovar e
    // revogar o access token que a primeira vai usar. A escrita só deixa de contar no descarte da vaga.
    private async Task ReservarEscritaAsync(AgentKind conta, Vaga vaga, CancellationToken cancellationToken)
    {
        if (credencial is null)
        {
            vaga.ComEscrita();
            return;
        }
        SemaphoreSlim renovacao;
        lock (gate)
            if (!renovacoes.TryGetValue(conta, out renovacao!)) renovacoes[conta] = renovacao = new SemaphoreSlim(1, 1);
        await renovacao.WaitAsync(cancellationToken);
        try
        {
            // Com a credencial da conta recusada pelo provider (#511, AD-168), a espera da AD-141 (renovação frustrada, adiada ou
            // esperando as escritas) mantém o diagnóstico da recusa, com o prazo efetivo: o maior entre o da AD-141 e a conferência.
            if (await ConferirOuRenovarAsync(credencial, conta, cancellationToken) is { } espera)
                throw EsperaComODiagnosticoDaRecusa(conta, espera.DisponivelEm, MotivoDoHost(espera.Message)) ?? espera;
            vaga.ComEscrita();
        }
        finally
        {
            renovacao.Release();
        }
    }

    // Nulo quando a credencial cobre a sessão, renovada ou não. Só roda com o semáforo da conta: uma renovação de cada vez, e quem
    // esperou por ela confere de novo em vez de trocar um refresh token já trocado.
    private async Task<ContaIndisponivelException?> ConferirOuRenovarAsync(ICredencialDoAgente credencial, AgentKind conta,
        CancellationToken cancellationToken)
    {
        if (credencial.Conferir(conta) is not { } recusa) return null;
        var agora = relogio.GetUtcNow();
        // A troca do refresh token não corrige a referência do token de longa duração (#512, AD-169): sem renovar, a conta espera
        // e relê a referência no intervalo limitado. Vale para toda conferência, inclusive as feitas depois de uma renovação ou de
        // uma leitura de cota: a referência pode ter sido trocada nesse meio-tempo.
        if (NaoRenovavel(recusa) is { } releitura) return releitura;
        DateTimeOffset falhou;
        int emAndamento;
        lock (gate)
        {
            falhou = renovacaoFalhouAte.GetValueOrDefault(conta);
            emAndamento = escritas.GetValueOrDefault(conta);
        }
        if (falhou > agora) return Espera(recusa.Motivo, Limitada(falhou));
        // A troca revogaria o access token das escritas em andamento. Novas escritas também esperam aqui, então as ativas
        // terminam dentro do prazo da sessão e a renovação acontece em seguida.
        if (emAndamento > 0)
            return Espera($"{emAndamento} sessão(ões) de escrita ou revisão em andamento usam o login atual; a renovação espera elas terminarem",
                Limitada(agora + EsperaPorSessoesAtivas));
        switch (await credencial.RenovarAsync(conta, cancellationToken))
        {
            case true:
                lock (gate) renovacaoFalhouAte.Remove(conta);
                if (credencial.Conferir(conta) is not { } depois) return null;
                return NaoRenovavel(depois) ?? Espera(depois.Motivo, relogio.GetUtcNow() + Reconsulta);
            case false:
                var proxima = relogio.GetUtcNow() + EsperaAposFalhaDaRenovacao;
                lock (gate) renovacaoFalhouAte[conta] = proxima;
                return Espera(recusa.Motivo, Limitada(proxima));
        }
        // Host sem renovação própria: perto do vencimento, qualquer uso da CLI no host renova o login, e a leitura de cota é o
        // uso sem custo de modelo.
        if (recusa.VenceEm is { } vence && vence - agora <= JanelaDeRenovacao)
        {
            (cotas as LeitorDeCotaCompartilhado)?.Esquecer(conta);
            await LerAsync(conta, cancellationToken);
            if (credencial.Conferir(conta) is not { } aposLeitura) return null;
            if (NaoRenovavel(aposLeitura) is { } aposLeituraSemRenovacao) return aposLeituraSemRenovacao;
            recusa = aposLeitura;
        }
        var instante = relogio.GetUtcNow();
        return Espera(recusa.Motivo, recusa.VenceEm is { } em && em - JanelaDeRenovacao > instante
            ? Limitada(em - JanelaDeRenovacao) : instante + Reconsulta);

        ContaIndisponivelException? NaoRenovavel(CredencialInsuficiente conferida) => conferida.RenovavelNoHost
            ? null : Espera(conferida.Motivo, Limitada(relogio.GetUtcNow() + ReleituraDaReferencia));

        // A conta vai no motivo: a espera de um provedor não torna ociosa a vaga do outro no relatório da esteira (#478, AD-153).
        ContaIndisponivelException Espera(string motivo, DateTimeOffset disponivelEm) =>
            new($"{AguardandoRenovacao} da conta {conta}: {motivo}", disponivelEm);
    }

    // Última conferência antes de o passo iniciar a etapa e abrir a primeira sessão, com a vaga já ocupada: entre a admissão e a
    // abertura cabem esperas (a leitura de cota da continuidade, o preparo da revisão), e um limite recebido nelas por outra
    // execução vale para esta também (#403, AD-133). Fechada (saturação registrada ou leitura do reset pendente),
    // ContaIndisponivelException: o processador devolve o trabalho à fila sem contar tentativa, com o motivo.
    public void ExigirContaAberta(AgentKind conta) => ConferirSaturacao(conta);

    // O motivo traz a cota e o reset lidos (#494, AD-158), já no Worker que recebeu o limite: depois de um reinício, quem diz a cota
    // é a admissão por cota, com a leitura nova.
    private void ConferirSaturacao(AgentKind conta)
    {
        DateTimeOffset? saturada;
        string? detalhe;
        lock (gate)
        {
            saturada = SaturadaAte(conta);
            detalhe = DetalheDaSaturacao(conta);
        }
        if (saturada is { } ate)
            throw new ContaIndisponivelException(
                $"a conta {conta} atingiu o limite do provider{(detalhe is null ? "" : $": {detalhe}")}", Limitada(ate));
    }

    // Sob o gate. O prazo lido ainda vale: a cota dele. Só com a primeira leitura pendente o reset ainda não é conhecido. Serve à guarda
    // (ConferirSaturacao) e ao retrato da distribuição justa (#490, AD-157), que dá o motivo de quem espera na fila.
    private string? DetalheDaSaturacao(AgentKind conta) =>
        saturadas.TryGetValue(conta, out var lido) && lido > relogio.GetUtcNow()
            ? motivosDaSaturacao.GetValueOrDefault(conta)
            : limitesPendentes.GetValueOrDefault(conta) > 0 ? "leitura do reset em andamento" : null;

    // Toda leitura da conta é anotada na espera por credencial recusada (#511, AD-168), com a geração de quando ela começou.
    private Task<LeituraDeCota> LerAsync(AgentKind conta, CancellationToken cancellationToken)
    {
        var geracao = MarcaDaCredencial(conta);
        return LeituraDeCotaDoAgente.LerAsync(cotas, conta, opcoes[conta].LimiarPercentual, relogio.GetUtcNow, cancellationToken,
            falha => AnotarLeitura(conta, falha, geracao));
    }

    // Com o reset ainda em leitura, a conta está fechada: o prazo conhecido, ou uma reconsulta curta enquanto não há prazo.
    private DateTimeOffset? SaturadaAte(AgentKind conta)
    {
        var agora = relogio.GetUtcNow();
        DateTimeOffset? valida = saturadas.TryGetValue(conta, out var ate) && ate > agora ? ate : null;
        if (limitesPendentes.GetValueOrDefault(conta) == 0) return valida;
        var curta = agora + EsperaPorVaga;
        return valida is { } prazo && prazo > curta ? prazo : curta;
    }

    private DateTimeOffset Limitada(DateTimeOffset ate)
    {
        var agora = relogio.GetUtcNow();
        return ate - agora > EsperaMaxima ? agora + EsperaMaxima : ate - agora < EsperaPorVaga ? agora + EsperaPorVaga : ate;
    }

    // Tentativa: vaga provisória de uma reivindicação em curso (#490, AD-157); devolvê-la não acorda a fila. Projeto: de quem a
    // reivindicação a manteve, para o retrato contar as vagas do projeto na conta.
    private sealed class Vaga(ControleDeContas controle, AgentKind conta, bool tentativa = false) : IDisposable
    {
        private int liberada;
        private int adotada;
        private bool escrita;
        private bool semAviso;

        public AgentKind Conta => conta;
        public string? Projeto { get; set; }
        // A geração da credencial na conferência desta admissão (#511, AD-168); a de uma vaga adotada é a da última admissão.
        public long MarcaDaCredencial { get; set; } = -1;
        public bool Tentativa { get; set; } = tentativa;

        // Só uma vez: a primeira OcuparAsync do trabalho na mesma conta a usa; as seguintes ocupam vaga própria.
        public bool Adotar() => Interlocked.Exchange(ref adotada, 1) == 0;

        // Sob o descarte de uma admissão recusada: a devolução não acorda quem espera vaga (#498, AD-164).
        public void SemAvisoDeDevolucao() => semAviso = true;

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
            bool avisar;
            TaskCompletionSource? devolvida = null;
            lock (controle.gate)
            {
                controle.ativas[conta]--;
                if (escrita) controle.escritas[conta]--;
                if (Projeto is { } projeto) controle.MenosUmDoProjeto(conta, projeto);
                avisar = !Tentativa;
                if (!semAviso)
                {
                    devolvida = controle.devolvida;
                    controle.devolvida = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
            devolvida?.TrySetResult();
            // Vaga liberada acorda a fila: o trabalho que esperava por ela não precisa do polling.
            if (avisar) controle.AoLiberarVaga?.Invoke();
        }
    }
}
