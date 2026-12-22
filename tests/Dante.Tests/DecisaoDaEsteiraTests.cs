using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using EstadoDoCheckDeCi = Dante.Application.IntegracaoDeCi.EstadoDoCheckDeCi;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Tests;

// #369 (AD-99): o próximo passo da esteira é função só do que está no ledger. Sem banco.
public sealed class DecisaoDaEsteiraTests
{
    private static readonly string Claim = CatalogoDeAcoes.ReivindicarIssue.Nome;
    private static readonly string[] Ordem =
    [
        CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome, CatalogoDeAcoes.PublicarBranch.Nome, CatalogoDeAcoes.AbrirPullRequest.Nome
    ];

    [Fact]
    public void SegueAOrdemDoPlanoUmaAcaoPorVez()
    {
        Assert.Equal((TipoDePassoDaEsteira.Agir, Claim), Passo(Fatos(EstadoDaExecucao.Pendente, aguardandoClaim: true)));
        Assert.Equal((TipoDePassoDaEsteira.LiberarRoteiro, null), Passo(Fatos(EstadoDaExecucao.Pendente, aguardandoClaim: true, acoes: Feitas(Claim))));
        Assert.Equal((TipoDePassoDaEsteira.Aguardar, null), Passo(Fatos(EstadoDaExecucao.EmExecucao, acoes: Feitas(Claim))));
        for (var i = 0; i < Ordem.Length; i++)
            Assert.Equal((TipoDePassoDaEsteira.Agir, Ordem[i]), Passo(Fatos(EstadoDaExecucao.Concluida, acoes: Feitas([Claim, .. Ordem[..i]]))));
        // #497 (AD-163): aberta a PR, a Issue vai à revisão e é entregue sem nenhum passo do CI.
        var aberta = Feitas([Claim, .. Ordem]);
        Assert.Equal((TipoDePassoDaEsteira.Agir, CatalogoDeAcoes.EncaminharParaRevisao.Nome),
            Passo(Fatos(EstadoDaExecucao.Concluida, acoes: aberta)));
        var entrega = DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Concluida,
            acoes: Feitas([Claim, .. Ordem, CatalogoDeAcoes.EncaminharParaRevisao.Nome])));
        Assert.Equal((TipoDePassoDaEsteira.Entregar, "PR pronta para o seu merge"), (entrega.Tipo, entrega.Motivo));
    }

    [Fact]
    public void PassoDevolvidoPelaCredencialNaoApareceComoAgentesTrabalhando()
    {
        var fatos = Fatos(EstadoDaExecucao.EmExecucao, acoes: Feitas(Claim));
        Assert.Equal("agentes trabalhando", DecisaoDaEsteira.Decidir(fatos).Motivo);
        var passo = DecisaoDaEsteira.Decidir(fatos with { AguardandoCredencial = true });
        Assert.Equal((TipoDePassoDaEsteira.Aguardar, "Aguardando renovação de credencial"), (passo.Tipo, passo.Motivo));
    }

    [Theory]
    [InlineData(SituacaoDaValidacao.Aprovada, true, TipoDePassoDaEsteira.AprovarArtefato)]
    [InlineData(SituacaoDaValidacao.Reprovada, true, TipoDePassoDaEsteira.CorrigirArtefato)]
    [InlineData(SituacaoDaValidacao.Reprovada, false, TipoDePassoDaEsteira.ChamarPessoa)]
    [InlineData(SituacaoDaValidacao.Indisponivel, true, TipoDePassoDaEsteira.Revalidar)]
    [InlineData(null, true, TipoDePassoDaEsteira.ChamarPessoa)]
    public void ArtefatoSoEhAprovadoComValidacaoAprovadaEConcessao(SituacaoDaValidacao? validacao, bool podeCorrigir, TipoDePassoDaEsteira esperado)
    {
        var fatos = Fatos(EstadoDaExecucao.AguardandoAprovacao, acoes: Feitas(Claim)) with
        {
            ArtefatoPendente = true, Validacao = validacao, PodeCorrigir = podeCorrigir
        };
        Assert.Equal(esperado, DecisaoDaEsteira.Decidir(fatos).Tipo);
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, DecisaoDaEsteira.Decidir(fatos with
        {
            Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.Except([AutorizacaoPrevia.DecidirArtefato]).ToHashSet()
        }).Tipo);
    }

    [Fact]
    public void IncertoNuncaSeRepeteESemEfeitoTemLimite()
    {
        PassoDaEsteira Com(EstadoDaAprovacaoDeAcao estado, int semEfeito = 0, bool concedida = true) =>
            DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Pendente, aguardandoClaim: true, acoes: new()
            {
                [Claim] = new SituacaoDaAcao(Guid.NewGuid(), estado, "motivo", semEfeito)
            }) with { Concedidas = concedida ? AutorizacaoPrevia.AcoesAutorizaveis.ToHashSet() : new HashSet<string>() });

        Assert.Equal(TipoDePassoDaEsteira.ChamarPessoa, Com(EstadoDaAprovacaoDeAcao.Incerto).Tipo);
        Assert.Equal(TipoDePassoDaEsteira.ChamarPessoa, Com(EstadoDaAprovacaoDeAcao.Recusada).Tipo);
        Assert.NotNull(Com(EstadoDaAprovacaoDeAcao.Aprovada).Aprovacao);
        Assert.NotNull(Com(EstadoDaAprovacaoDeAcao.Pendente).Aprovacao);
        // Não concedida: pede, e espera a decisão do dono sem aprovar.
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, Com(EstadoDaAprovacaoDeAcao.Pendente, concedida: false).Tipo);
        foreach (var estado in new[] { EstadoDaAprovacaoDeAcao.Falhou, EstadoDaAprovacaoDeAcao.Cancelada, EstadoDaAprovacaoDeAcao.Expirada })
        {
            var refeito = Com(estado, DecisaoDaEsteira.MaximoSemEfeito - 1);
            Assert.Equal((TipoDePassoDaEsteira.Agir, (Guid?)null), (refeito.Tipo, refeito.Aprovacao));
            Assert.Equal(TipoDePassoDaEsteira.ChamarPessoa, Com(estado, DecisaoDaEsteira.MaximoSemEfeito).Tipo);
        }
    }

    // #454 (AD-144): o efeito confirmado no provedor segue; o que ainda não aparece espera; o resto é do dono.
    [Theory]
    [InlineData(ConferenciaDoEfeito.Confirmado, TipoDePassoDaEsteira.Agir)]
    [InlineData(ConferenciaDoEfeito.Pendente, TipoDePassoDaEsteira.Aguardar)]
    [InlineData(ConferenciaDoEfeito.NaoConfirmado, TipoDePassoDaEsteira.ChamarPessoa)]
    [InlineData(null, TipoDePassoDaEsteira.ChamarPessoa)]
    public void IncertoSegueSoComOEfeitoConfirmado(ConferenciaDoEfeito? conferencia, TipoDePassoDaEsteira esperado)
    {
        var acoes = Feitas(Claim, Ordem[0]);
        acoes[Ordem[1]] = new SituacaoDaAcao(Guid.NewGuid(), EstadoDaAprovacaoDeAcao.Incerto, "motivo", 0) { Conferencia = conferencia };
        var passo = DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Concluida, acoes: acoes));
        // Cumprida, a próxima ação é a PR; a publicação nunca é refeita.
        Assert.Equal((esperado, esperado == TipoDePassoDaEsteira.Agir ? Ordem[2] : null), (passo.Tipo, passo.Acao?.Nome));
    }

    // #417 (AD-132) com a #497 (AD-163): com a PR aberta e o disparo declarado, o CI manual é disparado só sob a autorização que inclui
    // a ação, uma vez por head, e a esteira segue para o encaminhamento sem esperar o resultado nem repetir o disparo.
    [Fact]
    public void CiManualEhDisparadoUmaVezESemEsperar()
    {
        var disparo = CatalogoDeAcoes.DispararCi.Nome;
        var encaminhar = CatalogoDeAcoes.EncaminharParaRevisao.Nome;
        var aberta = Feitas([Claim, .. Ordem]);
        var comDisparo = Fatos(EstadoDaExecucao.Concluida, acoes: aberta) with { CiADisparar = true };
        Assert.Equal((TipoDePassoDaEsteira.Agir, disparo), Passo(comDisparo));
        Assert.Null(DecisaoDaEsteira.Decidir(comDisparo).Aprovacao);
        // Sem a concessão, ou sem o disparo declarado no host: direto ao encaminhamento.
        Assert.Equal((TipoDePassoDaEsteira.Agir, encaminhar), Passo(comDisparo with
        {
            Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.Except([disparo]).ToHashSet()
        }));
        Assert.Equal((TipoDePassoDaEsteira.Agir, encaminhar), Passo(comDisparo with { CiADisparar = false }));

        PassoDaEsteira Com(EstadoDaAprovacaoDeAcao estado, int semEfeito = 0, ConferenciaDoEfeito? conferencia = null)
        {
            var acoes = new Dictionary<string, SituacaoDaAcao>(aberta)
            {
                [disparo] = new SituacaoDaAcao(Guid.NewGuid(), estado, "motivo", semEfeito) { Conferencia = conferencia }
            };
            return DecisaoDaEsteira.Decidir(comDisparo with { Acoes = acoes });
        }
        // Pedido: a autorização aprova e executa o mesmo pedido. Em execução, só a chamada em curso é esperada.
        Assert.NotNull(Com(EstadoDaAprovacaoDeAcao.Pendente).Aprovacao);
        Assert.Equal((TipoDePassoDaEsteira.Agir, disparo), (Com(EstadoDaAprovacaoDeAcao.Aprovada).Tipo, Com(EstadoDaAprovacaoDeAcao.Aprovada).Acao?.Nome));
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, Com(EstadoDaAprovacaoDeAcao.EmExecucao).Tipo);
        // Qualquer outro desfecho do disparo segue para a revisão: nunca dispara de novo, nunca espera o CI aparecer, nunca chama o dono.
        foreach (var (estado, conferencia, semEfeito) in new (EstadoDaAprovacaoDeAcao, ConferenciaDoEfeito?, int)[]
                 {
                     (EstadoDaAprovacaoDeAcao.Executada, null, 0),
                     (EstadoDaAprovacaoDeAcao.Incerto, null, 0),
                     (EstadoDaAprovacaoDeAcao.Incerto, ConferenciaDoEfeito.Pendente, 0),
                     (EstadoDaAprovacaoDeAcao.Incerto, ConferenciaDoEfeito.NaoConfirmado, 0),
                     (EstadoDaAprovacaoDeAcao.Falhou, null, 1),
                     (EstadoDaAprovacaoDeAcao.Falhou, null, DecisaoDaEsteira.MaximoSemEfeito),
                     (EstadoDaAprovacaoDeAcao.Cancelada, null, 1),
                     (EstadoDaAprovacaoDeAcao.Expirada, null, 1),
                     (EstadoDaAprovacaoDeAcao.Recusada, null, 0)
                 })
        {
            var passo = Com(estado, semEfeito, conferencia);
            Assert.Equal((TipoDePassoDaEsteira.Agir, encaminhar), (passo.Tipo, passo.Acao?.Nome));
        }
        Assert.Equal(TipoDePassoDaEsteira.Entregar, DecisaoDaEsteira.Decidir(comDisparo with
        {
            Acoes = new Dictionary<string, SituacaoDaAcao>(Feitas([Claim, .. Ordem, disparo, encaminhar]))
        }).Tipo);
    }

    // #417 com a #497 (AD-163): os casos da regra antiga (só disparava sem execução no head lido, depois da vez de um CI automático e
    // antes do fim da espera) agora dão no mesmo. O estado e o tempo do CI não são fatos da decisão: com a PR aberta e o disparo
    // declarado, ele é pedido uma vez; qualquer desfecho dele segue para o encaminhamento e a entrega, sem esperar nem chamar o dono.
    [Theory]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, true, 5)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, true, 1)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, true, 240)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, false, 5)]
    [InlineData(EstadoDoCheckDeCi.NaFila, true, 5)]
    [InlineData(EstadoDoCheckDeCi.EmAndamento, true, 5)]
    [InlineData(EstadoDoCheckDeCi.Indisponivel, true, 5)]
    [InlineData(EstadoDoCheckDeCi.SemPermissao, true, 5)]
    [InlineData(EstadoDoCheckDeCi.SemWorkflowConfigurado, true, 5)]
    [InlineData(null, true, 5)]
    public void SoDisparaQuandoNenhumCiExisteNoHead(EstadoDoCheckDeCi? estado, bool prAberta, int minutos)
    {
        // Nada do CI entra nos fatos: nem o estado, nem o tempo desde a abertura, nem o resultado de uma conferência.
        Assert.DoesNotContain(typeof(FatosDaEsteira).GetProperties(), p =>
            p.PropertyType == typeof(EstadoDoCheckDeCi) || p.PropertyType == typeof(EstadoDoCheckDeCi?) ||
            p.PropertyType == typeof(TimeSpan) || p.PropertyType == typeof(TimeSpan?) || p.PropertyType == typeof(DateTimeOffset) ||
            p.PropertyType == typeof(DateTimeOffset?) || p.Name.Contains("Ci", StringComparison.Ordinal) && p.Name != nameof(FatosDaEsteira.CiADisparar));
        Assert.True(Enum.IsDefined(ClassificacaoDoCi.De(estado, false)));
        Assert.InRange(minutos, 1, 240);

        var disparo = CatalogoDeAcoes.DispararCi.Nome;
        var encaminhar = CatalogoDeAcoes.EncaminharParaRevisao.Nome;
        var fatos = Fatos(EstadoDaExecucao.Concluida, acoes: Feitas([Claim, .. Ordem])) with { CiADisparar = prAberta };
        Assert.Equal((TipoDePassoDaEsteira.Agir, prAberta ? disparo : encaminhar), Passo(fatos));
        // Sem a concessão do disparo, direto ao encaminhamento.
        Assert.Equal((TipoDePassoDaEsteira.Agir, encaminhar),
            Passo(fatos with { Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.Except([disparo]).ToHashSet() }));
        foreach (var desfecho in new[] { EstadoDaAprovacaoDeAcao.Executada, EstadoDaAprovacaoDeAcao.Incerto, EstadoDaAprovacaoDeAcao.Falhou,
                     EstadoDaAprovacaoDeAcao.Cancelada, EstadoDaAprovacaoDeAcao.Expirada, EstadoDaAprovacaoDeAcao.Recusada })
        {
            var acoes = Feitas([Claim, .. Ordem]);
            acoes[disparo] = new SituacaoDaAcao(Guid.NewGuid(), desfecho, "motivo", 0);
            Assert.Equal((TipoDePassoDaEsteira.Agir, encaminhar), Passo(fatos with { Acoes = acoes }));
            acoes[encaminhar] = new SituacaoDaAcao(Guid.NewGuid(), EstadoDaAprovacaoDeAcao.Executada, null, 0);
            Assert.Equal(TipoDePassoDaEsteira.Entregar, DecisaoDaEsteira.Decidir(fatos with { Acoes = acoes }).Tipo);
        }
        // Pedido o encaminhamento, o disparo que não deixou registro (recusado ao pedir) não volta.
        var semDisparo = Feitas([Claim, .. Ordem]);
        semDisparo[encaminhar] = new SituacaoDaAcao(Guid.NewGuid(), EstadoDaAprovacaoDeAcao.Pendente, null, 0);
        var passo = DecisaoDaEsteira.Decidir(fatos with { Acoes = semDisparo });
        Assert.Equal((TipoDePassoDaEsteira.Agir, encaminhar, semDisparo[encaminhar].Id), (passo.Tipo, passo.Acao?.Nome, passo.Aprovacao));
    }

    // #416 (AD-131): com a PR aberta, o avanço da branch incerto segura o disparo do CI e o encaminhamento até ser conferido. Executado
    // ou ausente, não muda a ordem, e a esteira nunca o pede.
    [Theory]
    [InlineData(ConferenciaDoEfeito.Confirmado, TipoDePassoDaEsteira.Agir)]
    [InlineData(ConferenciaDoEfeito.Pendente, TipoDePassoDaEsteira.Aguardar)]
    [InlineData(ConferenciaDoEfeito.NaoConfirmado, TipoDePassoDaEsteira.ChamarPessoa)]
    public void AvancoIncertoDaPrEhConferidoAntesDoCi(ConferenciaDoEfeito conferencia, TipoDePassoDaEsteira esperado)
    {
        var avanco = CatalogoDeAcoes.AtualizarBranch.Nome;
        PassoDaEsteira Com(EstadoDaAprovacaoDeAcao estado, ConferenciaDoEfeito? lida = null, bool disparo = false)
        {
            var acoes = Feitas([Claim, .. Ordem]);
            acoes[avanco] = new SituacaoDaAcao(Guid.NewGuid(), estado, "motivo", 0) { Conferencia = lida };
            return DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Concluida, acoes: acoes) with { CiADisparar = disparo });
        }

        Assert.Equal(esperado, Com(EstadoDaAprovacaoDeAcao.Incerto, conferencia).Tipo);
        Assert.Equal(esperado, Com(EstadoDaAprovacaoDeAcao.Incerto, conferencia, disparo: true).Tipo);
        // Conferido, segue: o disparo (se declarado) e o encaminhamento leem o head dele.
        if (esperado == TipoDePassoDaEsteira.Agir)
        {
            Assert.Equal(CatalogoDeAcoes.EncaminharParaRevisao.Nome, Com(EstadoDaAprovacaoDeAcao.Incerto, conferencia).Acao?.Nome);
            Assert.Equal(CatalogoDeAcoes.DispararCi.Nome, Com(EstadoDaAprovacaoDeAcao.Incerto, conferencia, disparo: true).Acao?.Nome);
        }
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, Com(EstadoDaAprovacaoDeAcao.EmExecucao).Tipo);
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, Com(EstadoDaAprovacaoDeAcao.EmExecucao, disparo: true).Tipo);
        foreach (var estado in new[] { EstadoDaAprovacaoDeAcao.Executada, EstadoDaAprovacaoDeAcao.Falhou, EstadoDaAprovacaoDeAcao.Cancelada })
            Assert.Equal(CatalogoDeAcoes.EncaminharParaRevisao.Nome, Com(estado).Acao?.Nome);
    }

    [Theory]
    [InlineData(EstadoDaExecucao.Falhou, TipoDePassoDaEsteira.Encerrar)]
    [InlineData(EstadoDaExecucao.Cancelada, TipoDePassoDaEsteira.Encerrar)]
    [InlineData(EstadoDaExecucao.Bloqueada, TipoDePassoDaEsteira.ChamarPessoa)]
    [InlineData(EstadoDaExecucao.Interrompida, TipoDePassoDaEsteira.ChamarPessoa)]
    [InlineData(EstadoDaExecucao.AguardandoEntrada, TipoDePassoDaEsteira.ChamarPessoa)]
    public void ExecucaoParadaNuncaGeraEfeito(EstadoDaExecucao estado, TipoDePassoDaEsteira esperado) =>
        Assert.Equal((esperado, null), Passo(Fatos(estado, acoes: Feitas(Claim)) with { MotivoDaExecucao = "x" }));

    // #450 (AD-142): só o que parou por causa recuperável, e só com a decisão do artefato concedida.
    [Theory]
    [InlineData(EstadoDaExecucao.Falhou, TipoDePassoDaEsteira.Encerrar)]
    [InlineData(EstadoDaExecucao.Bloqueada, TipoDePassoDaEsteira.ChamarPessoa)]
    [InlineData(EstadoDaExecucao.Interrompida, TipoDePassoDaEsteira.ChamarPessoa)]
    public void ParadaRecuperavelContinuaSoComAConcessao(EstadoDaExecucao estado, TipoDePassoDaEsteira semConcessao)
    {
        var fatos = Fatos(estado, acoes: Feitas(Claim)) with
        {
            MotivoDaExecucao = "x", Recuperacao = new(TipoDeRecuperacao.RetomadaDaEscrita, 1, 2)
        };
        var passo = DecisaoDaEsteira.Decidir(fatos);
        Assert.Equal((TipoDePassoDaEsteira.Recuperar, "retomada da escrita 1 de 2: x"), (passo.Tipo, passo.Motivo));
        Assert.Equal(semConcessao, DecisaoDaEsteira.Decidir(fatos with
        {
            Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.Except([AutorizacaoPrevia.DecidirArtefato]).ToHashSet()
        }).Tipo);
    }

    [Fact]
    public void CanceladaPeloDonoNuncaEhRecuperada() => Assert.Equal(TipoDePassoDaEsteira.Encerrar, DecisaoDaEsteira.Decidir(
        Fatos(EstadoDaExecucao.Cancelada, acoes: Feitas(Claim)) with { Recuperacao = new(TipoDeRecuperacao.RodadaAdicional, 1, 1) }).Tipo);

    [Theory]
    [InlineData("O processo do Claude encerrou inesperadamente (código 143).", true)]
    [InlineData("O access token do Claude vence em 12 min, menos que os 50 min que a sessão exige.", true)]
    [InlineData("Turno interrompido.", true)]
    [InlineData("Claude AI usage limit reached|1764597600", false)]
    [InlineData("A escrita do Claude não está autorizada neste host.", false)]
    [InlineData("Turno falhou.", false)]
    [InlineData(null, false)]
    public void SoFimDeSessaoConhecidoEhRecuperavel(string? erro, bool esperado) => Assert.Equal(esperado, FimDeSessaoRecuperavel.Parece(erro));

    // #494 (AD-158): a escrita que falhou pelo limite real do provider (inclusive o de 5 horas e o semanal do Claude, já gravados
    // antes do reconhecimento) é recuperável como o fim de sessão; texto desconhecido ou parecido com limite, não.
    [Theory]
    [InlineData("You've hit your 5-hour limit · resets 2:30am (America/Sao_Paulo)", true)]
    [InlineData("You've hit your weekly limit · resets Dec 24, 9am (America/Sao_Paulo)", true)]
    [InlineData("You've hit your usage limit · resets 2:30am (America/Sao_Paulo)", true)]
    [InlineData("O processo do Claude encerrou inesperadamente (código 143).", true)]
    [InlineData("You've hit your usage limitations in the build", false)]
    [InlineData("You've hit your weekly limitations in the build", false)]
    [InlineData("You've hit your 10 limit on exports", false)]
    [InlineData("erro que ninguém conhece", false)]
    [InlineData(null, false)]
    public void EscritaQueFalhouPeloLimiteDoProviderEhRecuperavel(string? erro, bool esperado) =>
        Assert.Equal(esperado, RoteirosAppService.FalhaDeEscritaRecuperavel(erro));

    // #496 (AD-162): a escrita que terminou duas vezes sem alterar a worktree é recuperável como retomada da escrita, pelo texto que o
    // executor grava; não é fim de sessão nem limite.
    [Theory]
    [InlineData("O passo implementar não foi à revisão: o implementador terminou duas vezes sem alterar a worktree. Nenhuma rodada.", true)]
    [InlineData("O passo corrigir não foi à revisão: o implementador terminou duas vezes sem alterar a worktree desde a revisão.", true)]
    [InlineData("o implementador terminou sem alterar a worktree", false)]
    [InlineData(null, false)]
    public void EscritaSemAlteracaoEhRecuperavel(string? erro, bool esperado)
    {
        Assert.Equal(esperado, RoteirosAppService.FalhaDeEscritaRecuperavel(erro));
        Assert.False(FimDeSessaoRecuperavel.Parece(erro));
        Assert.False(ErroDeLimiteDoProvedor.Parece(erro));
    }

    [Fact]
    public void ErroSemAlteracaoDoExecutorEhOQueARetomadaReconhece()
    {
        foreach (var passo in new[] { TipoDePassoDoRoteiro.Implementar, TipoDePassoDoRoteiro.Corrigir })
        foreach (var vazia in new[] { true, false })
        {
            var erro = Dante.Worker.Execucoes.ExecutorDeRoteirosDaFila.ErroSemAlteracao(passo, vazia);
            Assert.True(RoteirosAppService.EscritaSemAlteracao(erro));
            Assert.True(RoteirosAppService.FalhaDeEscritaRecuperavel(erro));
            Assert.True(erro.Length <= Execucao.TamanhoMaximoDoTexto);
        }
    }

    // #496 (AD-162): sem alteração é a worktree vazia em qualquer passo de escrita (a correção que apaga todo o diff também), e, só na
    // correção, o conteúdo idêntico ao que o revisor leu.
    [Theory]
    [InlineData(TipoDePassoDoRoteiro.Implementar, true, "h", null, true)]
    [InlineData(TipoDePassoDoRoteiro.Implementar, false, "h", "h", false)]
    [InlineData(TipoDePassoDoRoteiro.Implementar, false, "h", null, false)]
    [InlineData(TipoDePassoDoRoteiro.Corrigir, true, "vazio", "revisado", true)]
    [InlineData(TipoDePassoDoRoteiro.Corrigir, true, "vazio", null, true)]
    [InlineData(TipoDePassoDoRoteiro.Corrigir, false, "revisado", "revisado", true)]
    [InlineData(TipoDePassoDoRoteiro.Corrigir, false, "novo", "revisado", false)]
    [InlineData(TipoDePassoDoRoteiro.Corrigir, false, "novo", null, false)]
    public void SemAlteracaoEhWorktreeVaziaOuCorrecaoIgualAoRevisado(TipoDePassoDoRoteiro passo, bool vazias, string hash,
        string? revisado, bool esperado) =>
        Assert.Equal(esperado, Dante.Worker.Execucoes.ExecutorDeRoteirosDaFila.SemAlteracao(
            new AlteracoesDaWorktreeDto(vazias ? "" : "diff", false, [], hash), passo, revisado));

    private static (TipoDePassoDaEsteira, string?) Passo(FatosDaEsteira fatos) =>
        DecisaoDaEsteira.Decidir(fatos) is var passo ? (passo.Tipo, passo.Acao?.Nome) : default;

    private static Dictionary<string, SituacaoDaAcao> Feitas(params string[] acoes) =>
        acoes.ToDictionary(a => a, _ => new SituacaoDaAcao(Guid.NewGuid(), EstadoDaAprovacaoDeAcao.Executada, null, 0));

    private static FatosDaEsteira Fatos(EstadoDaExecucao execucao, bool aguardandoClaim = false,
        Dictionary<string, SituacaoDaAcao>? acoes = null) => new()
    {
        Execucao = execucao, AguardandoClaim = aguardandoClaim, Acoes = acoes ?? [],
        Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.ToHashSet()
    };
}
