using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #399 (AD-103): regras de domínio do projeto operacional, da demanda, das dependências e da referência da execução.
public sealed class DemandasDominioTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    internal static ProjetoOperacional Projeto(string chave = "site", string canal = "telegram", long dono = 42,
        IEnumerable<string>? aliases = null) =>
        new(chave, "Site da loja", canal, dono, aliases, ["eng"], ["codex-dev"], null, null, Agora);

    private static Demanda NovaDemanda(ProjetoOperacional projeto, long numero = 1, bool pronta = true,
        string[]? criterios = null, string chave = "pedido-1") =>
        new(numero, projeto, "Página de contato", "Criar a página de contato.", criterios ?? ["Formulário envia e-mail."],
            TipoDeDestinatario.Grupo, "eng", PrioridadeDaDemanda.Alta, null, OrigemDaDemanda.Pessoa, null, chave, pronta, Agora);

    [Fact]
    public void ProjetoSemRepositorioEValidoEAceitaDemandas()
    {
        var projeto = Projeto();
        Assert.Empty(projeto.AliasesDeRepositorio);
        Assert.True(projeto.AceitaDemandas);
        var demanda = NovaDemanda(projeto);
        Assert.Equal((EstadoDaDemanda.Pronta, "D1", projeto.Id), (demanda.Estado, demanda.Codigo, demanda.IdProjeto));
        Assert.True(demanda.MesmoDono("telegram", 42));
    }

    [Fact]
    public void ProjetoValidaChaveParticipantesAliasesEVinculoDoBrain()
    {
        Assert.Throws<ArgumentException>(() => Projeto(chave: "Site"));
        Assert.Throws<ArgumentException>(() => Projeto(chave: "x"));
        Assert.Throws<ArgumentException>(() => Projeto(aliases: ["dante"]));
        Assert.Throws<ArgumentException>(() => Projeto(aliases: ["@dante", "@dante"]));
        Assert.Throws<ArgumentException>(() =>
            new ProjetoOperacional("site", "Site", "telegram", 1, null, [], [], null, null, Agora));
        Assert.Throws<ArgumentException>(() =>
            new ProjetoOperacional("site", "Site", "telegram", 1, null, ["eng"], [], null, Guid.NewGuid(), Agora));
        var comBrain = new ProjetoOperacional("site", "Site", "telegram", 1, ["@site", "@api"], ["eng"], [], Guid.NewGuid(),
            Guid.NewGuid(), Agora);
        Assert.Equal(["@api", "@site"], comBrain.AliasesDeRepositorio);
    }

    [Fact]
    public void ProjetoArquivadoNaoAceitaDemandaENaoArquivaDuasVezes()
    {
        var projeto = Projeto();
        projeto.Arquivar(Agora);
        Assert.False(projeto.AceitaDemandas);
        Assert.Throws<InvalidOperationException>(() => NovaDemanda(projeto));
        Assert.Throws<TransicaoInvalidaException>(() => projeto.Arquivar(Agora));
    }

    [Fact]
    public void DemandaGuardaObjetivoComHashDoOriginalComoORoteiro()
    {
        var demanda = NovaDemanda(Projeto());
        Assert.Equal("Criar a página de contato.", demanda.Objetivo);
        Assert.Equal(RoteiroDaExecucao.HashDoObjetivo(demanda.Id, "Criar a página de contato."), demanda.HashDoObjetivoOriginal);
    }

    [Fact]
    public void DestinatarioPrecisaParticiparDoProjeto()
    {
        var projeto = Projeto();
        Assert.Throws<ArgumentException>(() => new Demanda(1, projeto, "T", "O", ["C"], TipoDeDestinatario.Agente, "codex-rev",
            PrioridadeDaDemanda.Media, null, OrigemDaDemanda.Rotina, null, "k", false, Agora));
        // O agente participante é aceito; o grupo com o mesmo nome do agente, não.
        new Demanda(1, projeto, "T", "O", ["C"], TipoDeDestinatario.Agente, "codex-dev", PrioridadeDaDemanda.Media, null,
            OrigemDaDemanda.Rotina, null, "k", false, Agora);
        Assert.Throws<ArgumentException>(() => new Demanda(1, projeto, "T", "O", ["C"], TipoDeDestinatario.Grupo, "codex-dev",
            PrioridadeDaDemanda.Media, null, OrigemDaDemanda.Rotina, null, "k", false, Agora));
    }

    [Fact]
    public void DemandaRecusaChaveDeDeduplicacaoPrazoPassadoETextoVazio()
    {
        var projeto = Projeto();
        Assert.Throws<ArgumentException>(() => NovaDemanda(projeto, chave: "com espaço"));
        Assert.Throws<ArgumentException>(() => NovaDemanda(projeto, chave: ""));
        Assert.Throws<ArgumentException>(() => new Demanda(1, projeto, "T", "O", ["C"], TipoDeDestinatario.Grupo, "eng",
            PrioridadeDaDemanda.Media, Agora, OrigemDaDemanda.Evento, null, "k", false, Agora));
        Assert.Throws<ArgumentException>(() => new Demanda(1, projeto, " ", "O", ["C"], TipoDeDestinatario.Grupo, "eng",
            PrioridadeDaDemanda.Media, null, OrigemDaDemanda.Evento, null, "k", false, Agora));
        Assert.Throws<ArgumentException>(() => new Demanda(1, projeto, "T", "O", [" "], TipoDeDestinatario.Grupo, "eng",
            PrioridadeDaDemanda.Media, null, OrigemDaDemanda.Evento, null, "k", false, Agora));
    }

    [Fact]
    public void InstantesComDeslocamentoFicamEmUtcSemMudarOInstante()
    {
        var menosTres = TimeSpan.FromHours(-3);
        var criadoEm = new DateTimeOffset(2026, 12, 19, 9, 0, 0, menosTres);
        var projeto = new ProjetoOperacional("site", "Site", "telegram", 42, null, ["eng"], [], null, null, criadoEm);
        var prazo = new DateTimeOffset(2030, 1, 15, 9, 30, 0, menosTres);
        var demanda = new Demanda(1, projeto, "T", "O", ["C"], TipoDeDestinatario.Grupo, "eng", PrioridadeDaDemanda.Media,
            prazo, OrigemDaDemanda.Pessoa, null, "k", false, criadoEm);
        Assert.True(projeto.CriadoEm.EqualsExact(criadoEm.ToUniversalTime()));
        Assert.True(projeto.AtualizadoEm.EqualsExact(criadoEm.ToUniversalTime()));
        Assert.True(demanda.CriadaEm.EqualsExact(criadoEm.ToUniversalTime()));
        Assert.True(demanda.Prazo!.Value.EqualsExact(prazo.ToUniversalTime()));
        demanda.MarcarPronta(new DateTimeOffset(2026, 12, 19, 10, 0, 0, menosTres));
        Assert.Equal(TimeSpan.Zero, demanda.AtualizadaEm.Offset);
        demanda.Cancelar(null, new DateTimeOffset(2026, 12, 19, 11, 0, 0, menosTres));
        Assert.Equal(TimeSpan.Zero, demanda.AtualizadaEm.Offset);
        var ativo = Projeto();
        var aresta = DependenciaDeDemanda.Criar(NovaDemanda(ativo, numero: 3), ativo, NovaDemanda(ativo, numero: 2), ativo, [],
            criadoEm);
        Assert.Equal(TimeSpan.Zero, aresta.CriadaEm.Offset);
        projeto.Arquivar(new DateTimeOffset(2026, 12, 19, 12, 0, 0, menosTres));
        Assert.Equal(TimeSpan.Zero, projeto.AtualizadoEm.Offset);
        // O prazo é comparado como instante: 08:59 -03:00 é anterior a 12:00 UTC da criação.
        Assert.Throws<ArgumentException>(() => new Demanda(1, Projeto(), "T", "O", ["C"], TipoDeDestinatario.Grupo, "eng",
            PrioridadeDaDemanda.Media, Agora.ToOffset(menosTres).AddMinutes(-1), OrigemDaDemanda.Evento, null, "k", false, Agora));
    }

    [Fact]
    public void ProntaExigeCriterioDeAceite()
    {
        var projeto = Projeto();
        Assert.Throws<InvalidOperationException>(() => NovaDemanda(projeto, criterios: []));
        var rascunho = NovaDemanda(projeto, pronta: false, criterios: []);
        Assert.Equal(EstadoDaDemanda.Rascunho, rascunho.Estado);
        Assert.Throws<InvalidOperationException>(() => rascunho.MarcarPronta(Agora));
        Assert.Equal(EstadoDaDemanda.Rascunho, rascunho.Estado);
    }

    [Fact]
    public void TransicoesLegaisPercorremOCicloDeVida()
    {
        var demanda = NovaDemanda(Projeto(), pronta: false);
        demanda.MarcarPronta(Agora);
        demanda.VoltarParaRascunho(Agora);
        demanda.MarcarPronta(Agora);
        demanda.Iniciar([], Agora);
        demanda.AguardarPessoa("Falta a credencial do provedor de e-mail.", Agora);
        Assert.Equal(EstadoDaDemanda.AguardandoPessoa, demanda.Estado);
        demanda.Retomar(Agora);
        Assert.Null(demanda.Motivo);
        demanda.Devolver("Sessão encerrou sem entrega.", Agora);
        Assert.Equal(EstadoDaDemanda.Pronta, demanda.Estado);
        demanda.Iniciar([], Agora);
        demanda.Concluir(Agora);
        Assert.True(demanda.Terminal);
    }

    [Fact]
    public void TransicaoIlegalERecusadaSemAlterarNada()
    {
        var rascunho = NovaDemanda(Projeto(), pronta: false);
        Assert.Throws<TransicaoInvalidaException>(() => rascunho.Iniciar([], Agora));
        Assert.Throws<TransicaoInvalidaException>(() => rascunho.Concluir(Agora));
        Assert.Throws<TransicaoInvalidaException>(() => rascunho.VoltarParaRascunho(Agora));
        Assert.Equal(EstadoDaDemanda.Rascunho, rascunho.Estado);

        var concluida = NovaDemanda(Projeto());
        concluida.Iniciar([], Agora);
        concluida.Concluir(Agora);
        Assert.Throws<TransicaoInvalidaException>(() => concluida.Cancelar(null, Agora));
        Assert.Throws<TransicaoInvalidaException>(() => concluida.Devolver(null, Agora));
        Assert.Equal(EstadoDaDemanda.Concluida, concluida.Estado);

        var cancelada = NovaDemanda(Projeto());
        cancelada.Cancelar("Mudou de ideia.", Agora);
        Assert.Throws<TransicaoInvalidaException>(() => cancelada.MarcarPronta(Agora));
        Assert.Equal(("Mudou de ideia.", EstadoDaDemanda.Cancelada), (cancelada.Motivo, cancelada.Estado));

        // A tabela é a mesma que o trigger do banco repete.
        Assert.False(Demanda.PodeTransitar(EstadoDaDemanda.Rascunho, EstadoDaDemanda.EmExecucao));
        Assert.False(Demanda.PodeTransitar(EstadoDaDemanda.AguardandoPessoa, EstadoDaDemanda.Concluida));
        Assert.False(Demanda.PodeTransitar(EstadoDaDemanda.Concluida, EstadoDaDemanda.Pronta));
        Assert.True(Demanda.PodeTransitar(EstadoDaDemanda.EmExecucao, EstadoDaDemanda.Pronta));
    }

    [Fact]
    public void IniciarExigeDependenciasConcluidas()
    {
        var projeto = Projeto();
        var dependencia = NovaDemanda(projeto, numero: 1, chave: "a");
        var demanda = NovaDemanda(projeto, numero: 2, chave: "b");
        Assert.Contains("D1", Assert.Throws<InvalidOperationException>(() => demanda.Iniciar([dependencia], Agora)).Message);
        dependencia.Iniciar([], Agora);
        dependencia.Concluir(Agora);
        demanda.Iniciar([dependencia], Agora);
        Assert.Equal(EstadoDaDemanda.EmExecucao, demanda.Estado);
    }

    [Theory]
    [InlineData("D12", 12L)]
    [InlineData("d7", 7L)]
    [InlineData(" 3 ", 3L)]
    public void CodigoDaDemandaEInterpretado(string codigo, long esperado)
    {
        Assert.True(Demanda.TentarInterpretarCodigo(codigo, out var numero));
        Assert.Equal(esperado, numero);
    }

    [Theory]
    [InlineData("")]
    [InlineData("D")]
    [InlineData("D0")]
    [InlineData("E12")]
    [InlineData("D-1")]
    public void CodigoInvalidoNaoEInterpretado(string codigo) => Assert.False(Demanda.TentarInterpretarCodigo(codigo, out _));

    [Fact]
    public void DependenciaCiclicaERecusada()
    {
        var projeto = Projeto();
        var (a, b, c) = (NovaDemanda(projeto, 1, chave: "a"), NovaDemanda(projeto, 2, chave: "b"), NovaDemanda(projeto, 3, chave: "c"));
        var ab = DependenciaDeDemanda.Criar(a, projeto, b, projeto, [], Agora);
        var bc = DependenciaDeDemanda.Criar(b, projeto, c, projeto, [(ab.IdDemanda, ab.IdDependeDe)], Agora);
        (Guid, Guid)[] arestas = [(ab.IdDemanda, ab.IdDependeDe), (bc.IdDemanda, bc.IdDependeDe)];
        Assert.Contains("ciclo", Assert.Throws<InvalidOperationException>(() =>
            DependenciaDeDemanda.Criar(c, projeto, a, projeto, arestas, Agora)).Message);
        Assert.Throws<InvalidOperationException>(() => DependenciaDeDemanda.Criar(b, projeto, a, projeto, arestas, Agora));
        Assert.Throws<InvalidOperationException>(() => DependenciaDeDemanda.Criar(a, projeto, a, projeto, arestas, Agora));
        Assert.Throws<InvalidOperationException>(() => DependenciaDeDemanda.Criar(a, projeto, b, projeto, arestas, Agora));
        // Atalho sem ciclo: a → c, com a → b → c já gravados, é aceito.
        var atalho = DependenciaDeDemanda.Criar(a, projeto, c, projeto, arestas, Agora);
        Assert.Equal((a.Id, c.Id), (atalho.IdDemanda, atalho.IdDependeDe));
    }

    [Fact]
    public void DependenciaDeOutroDonoOuDeProjetoArquivadoERecusada()
    {
        var meu = Projeto("site");
        var alheio = Projeto("loja", dono: 7);
        var minha = NovaDemanda(meu, 1, chave: "a");
        var deOutro = NovaDemanda(alheio, 2, chave: "b");
        Assert.Contains("outro dono", Assert.Throws<InvalidOperationException>(() =>
            DependenciaDeDemanda.Criar(minha, meu, deOutro, alheio, [], Agora)).Message);

        var antigo = Projeto("antigo");
        var concluida = NovaDemanda(antigo, 3, chave: "c");
        concluida.Iniciar([], Agora);
        concluida.Concluir(Agora);
        antigo.Arquivar(Agora);
        Assert.Contains("arquivado", Assert.Throws<InvalidOperationException>(() =>
            DependenciaDeDemanda.Criar(minha, meu, concluida, antigo, [], Agora)).Message);
    }

    [Fact]
    public void DependenciaRecusaCanceladaEDependenteJaEmExecucao()
    {
        var projeto = Projeto();
        var cancelada = NovaDemanda(projeto, 1, chave: "a");
        cancelada.Cancelar(null, Agora);
        var demanda = NovaDemanda(projeto, 2, chave: "b");
        Assert.Throws<InvalidOperationException>(() => DependenciaDeDemanda.Criar(demanda, projeto, cancelada, projeto, [], Agora));
        var outra = NovaDemanda(projeto, 3, chave: "c");
        demanda.Iniciar([], Agora);
        Assert.Throws<InvalidOperationException>(() => DependenciaDeDemanda.Criar(demanda, projeto, outra, projeto, [], Agora));
    }

    [Fact]
    public void ExecucaoSemDemandaContinuaValidaEADelegadaHerdaADemanda()
    {
        var semDemanda = new Execucao(1, TipoDeExecucao.Avulsa, "telegram", 42, "{}", "objetivo", Agora);
        Assert.Null(semDemanda.IdDemanda);
        var demanda = NovaDemanda(Projeto());
        var comDemanda = new Execucao(2, TipoDeExecucao.Tarefa, "telegram", 42, "{}", "objetivo", Agora,
            idVersaoDoAgente: Guid.NewGuid(), idDemanda: demanda.Id);
        Assert.Equal(demanda.Id, comDemanda.IdDemanda);
        Assert.Throws<ArgumentException>(() => new Execucao(3, TipoDeExecucao.Avulsa, "telegram", 42, "{}", null, Agora,
            idDemanda: Guid.Empty));
        // A subordinada nasce só pela Delegacao; a fábrica interna é chamada direto para conferir a herança.
        var delegada = (Execucao)typeof(Execucao).GetMethod("Delegada",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [comDemanda, 3L, Guid.NewGuid(), "Revisar.", Agora])!;
        Assert.Equal((demanda.Id, TipoDeExecucao.Delegada), (delegada.IdDemanda, delegada.Tipo));
    }
}
