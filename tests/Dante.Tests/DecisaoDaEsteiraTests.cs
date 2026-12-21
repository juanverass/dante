using Dante.Application.Esteira;
using Dante.Application.Execucoes;
using EstadoDoCheckDeCi = Dante.Application.IntegracaoDeCi.EstadoDoCheckDeCi;
using Dante.Domain.Execucoes;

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
        var aberta = Feitas([Claim, .. Ordem]);
        Assert.Equal((TipoDePassoDaEsteira.ConferirCi, null), Passo(Fatos(EstadoDaExecucao.Concluida, acoes: aberta)));
        Assert.Equal((TipoDePassoDaEsteira.ChamarPessoa, null), Passo(Fatos(EstadoDaExecucao.Concluida, acoes: aberta, ci: false)));
        Assert.Equal((TipoDePassoDaEsteira.Agir, CatalogoDeAcoes.EncaminharParaRevisao.Nome),
            Passo(Fatos(EstadoDaExecucao.Concluida, acoes: aberta, ci: true)));
        Assert.Equal((TipoDePassoDaEsteira.Entregar, null), Passo(Fatos(EstadoDaExecucao.Concluida,
            acoes: Feitas([Claim, .. Ordem, CatalogoDeAcoes.EncaminharParaRevisao.Nome]), ci: true)));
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

    // #417 (AD-132): sem CI no head publicado, a esteira dispara o CI manual só sob a autorização que inclui a ação, uma vez.
    [Fact]
    public void CiManualSoEhDisparadoComAConcessaoEUmaVez()
    {
        var disparo = CatalogoDeAcoes.DispararCi.Nome;
        var aberta = Feitas([Claim, .. Ordem]);
        var semCi = Fatos(EstadoDaExecucao.Concluida, acoes: aberta) with { CiADisparar = true };
        Assert.Equal((TipoDePassoDaEsteira.Agir, disparo), Passo(semCi));
        Assert.Null(DecisaoDaEsteira.Decidir(semCi).Aprovacao);
        // Sem a concessão, ou sem a falta de CI (projeto com CI automático, ou nada declarado no host): a conferência de antes.
        Assert.Equal((TipoDePassoDaEsteira.ConferirCi, null), Passo(semCi with
        {
            Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.Except([disparo]).ToHashSet()
        }));
        Assert.Equal((TipoDePassoDaEsteira.ConferirCi, null), Passo(semCi with { CiADisparar = false }));
        // O CI conferido decide, com ou sem disparo.
        Assert.Equal((TipoDePassoDaEsteira.ChamarPessoa, null), Passo(semCi with { CiAprovado = false }));

        PassoDaEsteira Com(EstadoDaAprovacaoDeAcao estado, int semEfeito = 0, ConferenciaDoEfeito? conferencia = null)
        {
            var acoes = new Dictionary<string, SituacaoDaAcao>(aberta)
            {
                [disparo] = new SituacaoDaAcao(Guid.NewGuid(), estado, "motivo", semEfeito) { Conferencia = conferencia }
            };
            return DecisaoDaEsteira.Decidir(semCi with { Acoes = acoes });
        }
        // Pedido: a autorização aprova e executa o mesmo pedido.
        Assert.NotNull(Com(EstadoDaAprovacaoDeAcao.Pendente).Aprovacao);
        Assert.Equal(TipoDePassoDaEsteira.Agir, Com(EstadoDaAprovacaoDeAcao.Aprovada).Tipo);
        // Disparado (ou com o efeito confirmado), espera a execução aparecer: nunca dispara de novo.
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, Com(EstadoDaAprovacaoDeAcao.Executada).Tipo);
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, Com(EstadoDaAprovacaoDeAcao.EmExecucao).Tipo);
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, Com(EstadoDaAprovacaoDeAcao.Incerto, conferencia: ConferenciaDoEfeito.Confirmado).Tipo);
        // Resposta perdida: espera a janela; sem execução nela, uma pessoa decide. Nada é repetido.
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, Com(EstadoDaAprovacaoDeAcao.Incerto, conferencia: ConferenciaDoEfeito.Pendente).Tipo);
        Assert.Equal(TipoDePassoDaEsteira.ChamarPessoa,
            Com(EstadoDaAprovacaoDeAcao.Incerto, conferencia: ConferenciaDoEfeito.NaoConfirmado).Tipo);
        // Sem permissão no host o pedido não tem efeito: refeito até o limite, depois para com o motivo.
        Assert.Equal((TipoDePassoDaEsteira.Agir, disparo), Passo(semCi with
        {
            Acoes = new Dictionary<string, SituacaoDaAcao>(aberta)
            {
                [disparo] = new SituacaoDaAcao(Guid.NewGuid(), EstadoDaAprovacaoDeAcao.Falhou, "sem permissão", 1)
            }
        }));
        var parada = Com(EstadoDaAprovacaoDeAcao.Falhou, DecisaoDaEsteira.MaximoSemEfeito);
        Assert.Equal(TipoDePassoDaEsteira.ChamarPessoa, parada.Tipo);
        Assert.Contains("motivo", parada.Motivo);
        Assert.Equal(TipoDePassoDaEsteira.ChamarPessoa, Com(EstadoDaAprovacaoDeAcao.Recusada).Tipo);
    }

    // #417: só a ausência afirmada de execução no head lido, depois da vez de um CI automático e antes do fim da espera.
    [Theory]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, true, 5, true)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, true, 1, false)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, true, 240, false)]
    [InlineData(EstadoDoCheckDeCi.SemExecucao, false, 5, false)]
    [InlineData(EstadoDoCheckDeCi.NaFila, true, 5, false)]
    [InlineData(EstadoDoCheckDeCi.EmAndamento, true, 5, false)]
    [InlineData(EstadoDoCheckDeCi.Indisponivel, true, 5, false)]
    [InlineData(EstadoDoCheckDeCi.SemPermissao, true, 5, false)]
    [InlineData(EstadoDoCheckDeCi.SemWorkflowConfigurado, true, 5, false)]
    [InlineData(null, true, 5, false)]
    public void SoDisparaQuandoNenhumCiExisteNoHead(EstadoDoCheckDeCi? estado, bool headLido, int minutos, bool esperado) =>
        Assert.Equal(esperado, EsteiraAppService.SemCi(estado, headLido, TimeSpan.FromMinutes(minutos)));

    // #416 (AD-131): com a PR aberta, o avanço da branch incerto segura o CI e o encaminhamento até ser conferido. Executado ou
    // ausente, não muda a ordem, e a esteira nunca o pede.
    [Theory]
    [InlineData(ConferenciaDoEfeito.Confirmado, TipoDePassoDaEsteira.ConferirCi)]
    [InlineData(ConferenciaDoEfeito.Pendente, TipoDePassoDaEsteira.Aguardar)]
    [InlineData(ConferenciaDoEfeito.NaoConfirmado, TipoDePassoDaEsteira.ChamarPessoa)]
    public void AvancoIncertoDaPrEhConferidoAntesDoCi(ConferenciaDoEfeito conferencia, TipoDePassoDaEsteira esperado)
    {
        var avanco = CatalogoDeAcoes.AtualizarBranch.Nome;
        PassoDaEsteira Com(EstadoDaAprovacaoDeAcao estado, ConferenciaDoEfeito? lida = null, bool? ci = null)
        {
            var acoes = Feitas([Claim, .. Ordem]);
            acoes[avanco] = new SituacaoDaAcao(Guid.NewGuid(), estado, "motivo", 0) { Conferencia = lida };
            return DecisaoDaEsteira.Decidir(Fatos(EstadoDaExecucao.Concluida, acoes: acoes, ci: ci));
        }

        Assert.Equal(esperado, Com(EstadoDaAprovacaoDeAcao.Incerto, conferencia).Tipo);
        Assert.Equal(TipoDePassoDaEsteira.Aguardar, Com(EstadoDaAprovacaoDeAcao.EmExecucao, ci: true).Tipo);
        foreach (var estado in new[] { EstadoDaAprovacaoDeAcao.Executada, EstadoDaAprovacaoDeAcao.Falhou, EstadoDaAprovacaoDeAcao.Cancelada })
            Assert.Equal(CatalogoDeAcoes.EncaminharParaRevisao.Nome, Com(estado, ci: true).Acao?.Nome);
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

    private static (TipoDePassoDaEsteira, string?) Passo(FatosDaEsteira fatos) =>
        DecisaoDaEsteira.Decidir(fatos) is var passo ? (passo.Tipo, passo.Acao?.Nome) : default;

    private static Dictionary<string, SituacaoDaAcao> Feitas(params string[] acoes) =>
        acoes.ToDictionary(a => a, _ => new SituacaoDaAcao(Guid.NewGuid(), EstadoDaAprovacaoDeAcao.Executada, null, 0));

    private static FatosDaEsteira Fatos(EstadoDaExecucao execucao, bool aguardandoClaim = false,
        Dictionary<string, SituacaoDaAcao>? acoes = null, bool? ci = null) => new()
    {
        Execucao = execucao, AguardandoClaim = aguardandoClaim, Acoes = acoes ?? [],
        Concedidas = AutorizacaoPrevia.AcoesAutorizaveis.ToHashSet(), CiAprovado = ci
    };
}
