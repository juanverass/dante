using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Worker.Execucoes;

// Controle que o executor recebe para gravar o início e o resultado da etapa sob a posse do trabalho (AD-67). Cada
// gravação é um escopo e uma transação curtos, conferindo geração, dono e lease; entre elas o processo do agente roda
// sem nenhuma transação aberta. Posse perdida vira PosseDoTrabalhoPerdidaException e nada é gravado.
public sealed class ExecucaoSobPosse
{
    private readonly IServiceScopeFactory escopos;
    private readonly PosseDoTrabalho posse;
    private readonly Func<Task> pararHeartbeat;

    internal ExecucaoSobPosse(IServiceScopeFactory escopos, TrabalhoReivindicado trabalho, AlvoDoTrabalhoDto alvo,
        CancellationToken posseCancelada, Func<Task> pararHeartbeat)
    {
        this.escopos = escopos;
        this.pararHeartbeat = pararHeartbeat;
        posse = trabalho.Posse;
        Alvo = alvo;
        PosseCancelada = posseCancelada;
    }

    public AlvoDoTrabalhoDto Alvo { get; }

    // Cancelado quando o heartbeat foi recusado ou não conseguiu renovar antes de o lease vencer.
    public CancellationToken PosseCancelada { get; }

    public bool Iniciada { get; private set; }
    public bool Concluida { get; private set; }

    // Estado da etapa efetivamente gravado. Pode diferir do resultado pedido: com pedido de cancelamento do dono
    // registrado (#305), a gravação termina Cancelada e o resultado é descartado.
    public Dante.Domain.Execucoes.EstadoDaEtapa? EstadoFinal { get; private set; }

    // Etapa e execução para EmExecucao, antes de iniciar o processo.
    public async Task IniciarAsync(CancellationToken cancellationToken)
    {
        if (Iniciada) return;
        await using var escopo = escopos.CreateAsyncScope();
        await escopo.ServiceProvider.GetRequiredService<IFilaDeExecucoesAppService>()
            .IniciarEtapaAsync(posse, Alvo.IdEtapa, cancellationToken);
        Iniciada = true;
    }

    // Recusa de credencial do provider na sessão desta etapa (#511, AD-168): a etapa iniciada volta a pronta sob posse e o trabalho
    // volta à fila em espera, sem falhar nem contar tentativa (ContaIndisponivelException, sempre lançada). A gravação vem antes de
    // qualquer aviso: avisar (o Telegram do dono) roda depois dela e nenhuma falha dele, nem timeout nem cancelamento, muda a
    // devolução. Posse perdida lança PosseDoTrabalhoPerdidaException, nada é gravado e ninguém é avisado.
    public async Task AguardarCredencialAsync(EsperaPorCredencialDto espera, CancellationToken cancellationToken,
        Func<Task>? avisar = null)
    {
        ArgumentNullException.ThrowIfNull(espera);
        if (Iniciada)
        {
            await using var escopo = escopos.CreateAsyncScope();
            await escopo.ServiceProvider.GetRequiredService<IFilaDeExecucoesAppService>()
                .AguardarCredencialAsync(posse, Alvo.IdEtapa, espera.Motivo, cancellationToken);
            Iniciada = false;
        }
        if (avisar is not null)
            try
            {
                await avisar();
            }
            catch (Exception)
            {
                // O aviso é melhor esforço: a espera já está gravada e o trabalho volta à fila do mesmo jeito.
            }
        throw new ContaIndisponivelException(espera.Motivo, espera.DisponivelEm);
    }

    // Sessão do ledger (S…) que executa a etapa (#305), gravada sob posse antes do turno. Posse perdida lança
    // PosseDoTrabalhoPerdidaException e nada é gravado.
    public async Task VincularSessaoAsync(long numeroDaSessao, CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        await escopo.ServiceProvider.GetRequiredService<IFilaDeExecucoesAppService>()
            .VincularSessaoAsync(posse, Alvo.IdEtapa, numeroDaSessao, cancellationToken);
        NumeroDaSessao = numeroDaSessao;
    }

    // A sessão (S…) vinculada à etapa nesta posse; nula antes do vínculo.
    public long? NumeroDaSessao { get; private set; }

    // Delegação pedida pela sessão da etapa de origem pelo dante_coordenacao (#309, PR 3): sob esta posse e só da sessão
    // vinculada. Sem vínculo (ou com a etapa já concluída), nada é pedido.
    internal async Task<DelegacaoSolicitadaDto> SolicitarDelegacaoAsync(SolicitacaoDeDelegacaoDto solicitacao,
        CancellationToken cancellationToken)
    {
        if (Concluida || NumeroDaSessao is not { } numero)
            throw new InvalidOperationException(DelegacoesAppService.SessaoNaoAutorizada);
        await using var escopo = escopos.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<IDelegacoesAppService>()
            .SolicitarSobPosseAsync(posse, numero, solicitacao, cancellationToken);
    }

    // Artefato entregue pela sessão desta etapa (#425, AD-109): sob esta posse e só da sessão vinculada. Sem vínculo, ou com
    // a etapa já concluída, nada é gravado.
    internal async Task<Dante.Application.Artefatos.ArtefatoEntregueDto> EntregarArtefatoAsync(string nome, byte[] conteudo,
        CancellationToken cancellationToken)
    {
        if (Concluida || NumeroDaSessao is not { } numero)
            throw new InvalidOperationException("A sessão não está vinculada a esta etapa; o artefato não é aceito.");
        await using var escopo = escopos.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<Dante.Application.Artefatos.IArtefatosAppService>()
            .EntregarSobPosseAsync(posse, Alvo.IdEtapa, numero, nome, conteudo, cancellationToken);
    }

    // Worktrees prontas da execução (#307), entregues à sessão da etapa de escrita; vazio numa etapa de leitura.
    public IReadOnlyList<WorktreeDaExecucaoDto> Worktrees { get; private set; } = [];

    // Reserva atômica sob posse (todas ou nenhuma). Capacidade esgotada: CapacidadeDeWorktreesIndisponivelException.
    internal async Task<IReadOnlyList<WorktreeDaExecucaoDto>> ReservarWorktreesAsync(
        IReadOnlyList<WorktreePlanejada> planejadas, string maquina, CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<IReservasDeWorktreeAppService>()
            .ReservarAsync(posse, Alvo.IdEtapa, planejadas, maquina, cancellationToken);
    }

    internal async Task MarcarWorktreesProntasAsync(CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        Worktrees = await escopo.ServiceProvider.GetRequiredService<IReservasDeWorktreeAppService>()
            .MarcarProntasAsync(posse, Alvo.IdExecucao, cancellationToken);
    }

    internal async Task FalharWorktreesAsync(string alias, string motivo, CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        await escopo.ServiceProvider.GetRequiredService<IReservasDeWorktreeAppService>()
            .FalharAsync(posse, Alvo.IdExecucao, alias, motivo, cancellationToken);
    }

    // Roteiro (#308): as reservas da execução voltam a ocupar capacidade para uma etapa de escrita posterior (correção),
    // sob a trava de capacidade. Sem capacidade, CapacidadeDeWorktreesIndisponivelException (o processador espera sem
    // contar tentativa).
    internal async Task ReadquirirWorktreesAsync(string maquina, CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        Worktrees = await escopo.ServiceProvider.GetRequiredService<IReservasDeWorktreeAppService>()
            .ReadquirirAsync(posse, Alvo.IdEtapa, maquina, cancellationToken);
    }

    // Roteiro (#308): a revisão lê as worktrees prontas da execução, sem reservar nada.
    internal void UsarWorktrees(IReadOnlyList<WorktreeDaExecucaoDto> worktrees) => Worktrees = worktrees;

    // Roteiro (#308): o fim do passo e a transição seguinte numa transação, e o fim do trabalho.
    internal async Task<AvancoDoRoteiroDto> ConcluirPassoAsync(ConclusaoDoPassoDto conclusao,
        CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await pararHeartbeat();
        await using var escopo = escopos.CreateAsyncScope();
        var avanco = await escopo.ServiceProvider.GetRequiredService<IRoteirosAppService>()
            .ConcluirPassoAsync(posse, Alvo.IdEtapa, conclusao, cancellationToken);
        EstadoFinal = avanco.EstadoDaEtapa;
        Concluida = true;
        return avanco;
    }

    // Validação do artefato (#369, AD-98): o resultado vai ao ledger antes de qualquer decisão sobre ele.
    internal async Task RegistrarValidacaoAsync(ResultadoDaValidacaoDto resultado, int tentativa, CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        await escopo.ServiceProvider.GetRequiredService<IRoteirosAppService>()
            .RegistrarValidacaoAsync(posse, Alvo.IdEtapa, resultado, tentativa, cancellationToken);
    }

    // Continuidade por cota (#344): avaliação sem transação (cotas e worktree), com o heartbeat vivo.
    internal async Task<AvaliacaoDaContinuidadeDto?> AvaliarContinuidadeAsync(Dante.Application.Agentes.ConfinamentoDeEscrita
        confinamento, string? erroDeLimite, CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<IContinuidadeDoRoteiroAppService>()
            .AvaliarAsync(Alvo.IdEtapa, confinamento, erroDeLimite, cancellationToken);
    }

    // Continuidade (#344): grava a decisão sob posse. Se o passo não segue com o mesmo papel, o trabalho termina na
    // mesma transação (a continuação ganha trabalho próprio) e o heartbeat para antes.
    internal async Task<AplicacaoDaContinuidadeDto> AplicarContinuidadeAsync(AvaliacaoDaContinuidadeDto avaliacao,
        CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        if (!avaliacao.MantemOPasso) await pararHeartbeat();
        await using var escopo = escopos.CreateAsyncScope();
        var aplicada = await escopo.ServiceProvider.GetRequiredService<IContinuidadeDoRoteiroAppService>()
            .AplicarAsync(posse, avaliacao, cancellationToken);
        if (!avaliacao.MantemOPasso) Concluida = true;
        return aplicada;
    }

    // Revisor reserva (#518, AD-173): a decisão não grava nada; a troca termina este trabalho na mesma transação em que cria o da etapa nova.
    internal async Task<DecisaoDoRevisor?> DecidirRevisorAsync(Dante.Application.Agentes.ConfinamentoDeEscrita confinamento,
        ControleDeContas contas, CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<IContinuidadeDoRoteiroAppService>()
            .DecidirRevisorAsync(Alvo.IdEtapa, confinamento, contas, cancellationToken);
    }

    internal async Task<TrocaDeRevisorDto> TrocarRevisorAsync(string papel, string motivo, DateTimeOffset? resetEm,
        CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await pararHeartbeat();
        await using var escopo = escopos.CreateAsyncScope();
        var troca = await escopo.ServiceProvider.GetRequiredService<IContinuidadeDoRoteiroAppService>()
            .TrocarRevisorAsync(posse, Alvo.IdEtapa, papel, motivo, resetEm, cancellationToken);
        Concluida = true;
        return troca;
    }

    // Continuidade (#344): leitura da cota do ativo durante o passo; só marca a troca pendente, nunca interrompe.
    internal async Task<string?> ObservarCotaAsync(CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<IContinuidadeDoRoteiroAppService>()
            .ObservarAsync(posse, Alvo.IdEtapa, cancellationToken);
    }

    // Roteiro (#308): a execução passa a aguardar um objetivo sanitizado e o trabalho termina, sem iniciar a etapa.
    internal async Task SolicitarObjetivoAsync(CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await pararHeartbeat();
        await using var escopo = escopos.CreateAsyncScope();
        await escopo.ServiceProvider.GetRequiredService<IRoteirosAppService>()
            .SolicitarObjetivoAsync(posse, Alvo.IdEtapa, cancellationToken);
        Concluida = true;
    }

    // Delegação (#309): delegação em andamento, etapa e subordinada em execução, antes do processo. Devolve o limite da
    // duração gravado. Prazo excedido: PrazoDaDelegacaoExcedidoException, nada gravado.
    internal async Task<DateTimeOffset> IniciarDelegacaoAsync(CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        var limite = await escopo.ServiceProvider.GetRequiredService<IDelegacoesAppService>()
            .IniciarAsync(posse, Alvo.IdEtapa, cancellationToken);
        Iniciada = true;
        return limite;
    }

    internal async Task RegistrarProgressoAsync(MarcoDaDelegacao marco, CancellationToken cancellationToken)
    {
        await using var escopo = escopos.CreateAsyncScope();
        await escopo.ServiceProvider.GetRequiredService<IDelegacoesAppService>()
            .RegistrarProgressoAsync(posse, Alvo.IdEtapa, marco, cancellationToken);
    }

    // Delegação (#309): resultado gravado com a subordinada e a retomada da origem, e o fim do trabalho.
    internal Task<DesfechoDaDelegacaoDto> ConcluirDelegacaoAsync(EntregaDaDelegacaoDto entrega,
        CancellationToken cancellationToken) =>
        EncerrarDelegacaoAsync(servico => servico.ConcluirAsync(posse, Alvo.IdEtapa, entrega, cancellationToken));

    // Delegação (#309): falha (Falhou) ou prazo (Expirada), com o fim do trabalho.
    internal Task<DesfechoDaDelegacaoDto> EncerrarDelegacaoAsync(string motivo, bool expirada,
        CancellationToken cancellationToken) =>
        EncerrarDelegacaoAsync(servico => expirada
            ? servico.ExpirarAsync(posse, Alvo.IdEtapa, motivo, cancellationToken)
            : servico.FalharAsync(posse, Alvo.IdEtapa, motivo, cancellationToken));

    private async Task<DesfechoDaDelegacaoDto> EncerrarDelegacaoAsync(
        Func<IDelegacoesAppService, Task<DesfechoDaDelegacaoDto>> gravacao)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await pararHeartbeat();
        await using var escopo = escopos.CreateAsyncScope();
        var desfecho = await gravacao(escopo.ServiceProvider.GetRequiredService<IDelegacoesAppService>());
        Concluida = true;
        return desfecho;
    }

    // Coordenação (#310): a proposta do coordenador, validada e gravada sob posse. Correção pedida mantém o trabalho
    // (o coordenador corrige na mesma sessão); gate aberto ou execução encerrada terminam o trabalho.
    internal async Task<RegistroDaPropostaDto> RegistrarPropostaDoPlanoAsync(string? proposta,
        CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await using var escopo = escopos.CreateAsyncScope();
        var registro = await escopo.ServiceProvider.GetRequiredService<ICoordenacoesAppService>()
            .RegistrarPropostaAsync(posse, Alvo.IdEtapa, proposta, cancellationToken);
        if (registro.Desfecho != DesfechoDaProposta.CorrecaoPedida)
        {
            await pararHeartbeat();
            Concluida = true;
        }
        return registro;
    }

    // Coordenação (#310): o planejamento terminou sem proposta (sessão, turno, integridade); etapa e execução falham.
    internal async Task<RegistroDaPropostaDto> FalharPlanejamentoAsync(string motivo, CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await pararHeartbeat();
        await using var escopo = escopos.CreateAsyncScope();
        var registro = await escopo.ServiceProvider.GetRequiredService<ICoordenacoesAppService>()
            .FalharPlanejamentoAsync(posse, Alvo.IdEtapa, motivo, cancellationToken);
        Concluida = true;
        return registro;
    }

    // Coordenação (#310, PR 3): a síntese do coordenador, validada contra a trilha e gravada sob posse. Correção pedida
    // mantém o trabalho; gravada, encerrada ou cancelada terminam o trabalho.
    internal async Task<RegistroDaSinteseDto> RegistrarSinteseAsync(string? sintese, CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await using var escopo = escopos.CreateAsyncScope();
        var registro = await escopo.ServiceProvider.GetRequiredService<ICoordenacoesAppService>()
            .RegistrarSinteseAsync(posse, Alvo.IdEtapa, sintese, cancellationToken);
        if (registro.Desfecho != DesfechoDaSintese.CorrecaoPedida)
        {
            await pararHeartbeat();
            Concluida = true;
        }
        return registro;
    }

    // Coordenação (#310, PR 3): a síntese terminou sem entrega (sessão, turno, integridade); a execução se encerra pelas
    // unidades, só com a trilha.
    internal async Task<RegistroDaSinteseDto> FalharSinteseAsync(string motivo, CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await pararHeartbeat();
        await using var escopo = escopos.CreateAsyncScope();
        var registro = await escopo.ServiceProvider.GetRequiredService<ICoordenacoesAppService>()
            .FalharSinteseAsync(posse, Alvo.IdEtapa, motivo, cancellationToken);
        Concluida = true;
        return registro;
    }

    // Coordenação (#310): a etapa mecânica de avanço (encerrar unidades, despachar a próxima, concluir ou replanejar) e
    // o fim do trabalho.
    internal async Task<AvancoDaCoordenacaoDto> AvancarCoordenacaoAsync(CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await pararHeartbeat();
        await using var escopo = escopos.CreateAsyncScope();
        var avanco = await escopo.ServiceProvider.GetRequiredService<ICoordenacoesAppService>()
            .AvancarAsync(posse, Alvo.IdEtapa, cancellationToken);
        Concluida = true;
        return avanco;
    }

    // Grava o resultado e encerra o trabalho numa transação, antes de qualquer efeito seguinte (entrega da resposta).
    // O heartbeat para antes: renovar a linha travada pela gravação só a atrasaria.
    public async Task ConcluirAsync(ResultadoDaEtapaDto resultado, CancellationToken cancellationToken)
    {
        if (Concluida) throw new InvalidOperationException("Etapa já concluída.");
        await pararHeartbeat();
        await using var escopo = escopos.CreateAsyncScope();
        EstadoFinal = await escopo.ServiceProvider.GetRequiredService<IFilaDeExecucoesAppService>()
            .ConcluirEtapaAsync(posse, Alvo.IdEtapa, resultado, cancellationToken);
        Concluida = true;
    }
}
