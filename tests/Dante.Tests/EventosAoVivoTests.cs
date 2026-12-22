using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Application.Supervisao;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #410 (AD-135): leitor de eventos ao vivo da Application, sem banco. A ordem global, a lacuna de sequência e a prova
// das reservas, o dono e os metadados públicos; contra o PostgreSQL, EventosAoVivoPostgreSqlTests.
public sealed class EventosAoVivoTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProprietarioDaExecucao Dono = new("cli-local", 1000);

    [Fact]
    public async Task ReconectarComOUltimoCursorNaoPerdeNemRepete()
    {
        var mundo = new Mundo();
        var minha = mundo.Execucao(1, "cli-local", 1000);
        for (var i = 1; i <= 5; i++) mundo.Evento(i, minha);

        var primeira = await mundo.Leitor().LerAsync(Dono, new CursorDeEventos(0));
        Assert.Equal([1L, 2, 3, 4, 5], primeira.Eventos.Select(e => e.Sequencia));
        Assert.Equal(5, primeira.Cursor.Sequencia);

        // A conexão cai; enquanto isso chegam mais. A nova conexão só conhece o número que o cliente guardou.
        for (var i = 6; i <= 8; i++) mundo.Evento(i, minha);
        var segunda = await mundo.Leitor().LerAsync(Dono, new CursorDeEventos(primeira.Cursor.Sequencia));
        Assert.Equal([6L, 7, 8], segunda.Eventos.Select(e => e.Sequencia));
        var vazia = await mundo.Leitor().LerAsync(Dono, new CursorDeEventos(segunda.Cursor.Sequencia));
        Assert.Empty(vazia.Eventos);
        Assert.Equal(8, vazia.Cursor.Sequencia);
    }

    // A transação que reservou o 3 ainda não confirmou; o 4 já. Enquanto houver reserva em aberto, nada depois do 3 sai, por
    // mais tempo que passe: confirmação tardia continua chegando na ordem.
    [Fact]
    public async Task LacunaSeguraOCursorEnquantoHaReservaEmAbertoMesmoDepoisDeMuitoTempo()
    {
        var mundo = new Mundo { ReservasEmAberto = true };
        var minha = mundo.Execucao(1, "cli-local", 1000);
        mundo.Evento(1, minha);
        mundo.Evento(2, minha);
        mundo.Evento(4, minha);

        var lote = await mundo.Leitor().LerAsync(Dono, new CursorDeEventos(0));
        Assert.Equal([1L, 2], lote.Eventos.Select(e => e.Sequencia));
        Assert.Equal(new CursorDeEventos(2), lote.Cursor);
        Assert.False(lote.HaMais);

        mundo.Relogio.Avancar(TimeSpan.FromHours(2));
        var ainda = await mundo.Leitor().LerAsync(Dono, lote.Cursor);
        Assert.Empty(ainda.Eventos);
        Assert.Equal(lote.Cursor, ainda.Cursor);
        // Reconectar durante a lacuna: o cliente só tem o número, e a nova conexão espera do mesmo jeito.
        Assert.Empty((await mundo.Leitor().LerAsync(Dono, new CursorDeEventos(ainda.Cursor.Sequencia))).Eventos);

        // Confirmou bem depois de qualquer prazo: sai na ordem, sem pular.
        mundo.Evento(3, minha);
        var depois = await mundo.Leitor().LerAsync(Dono, ainda.Cursor);
        Assert.Equal([3L, 4], depois.Eventos.Select(e => e.Sequencia));
        Assert.Equal(new CursorDeEventos(4), depois.Cursor);
    }

    // Rollback: sem reserva em aberto, a falta abaixo do último lido nunca vai existir e o cursor passa dela. Uma confirmação
    // que chega entre a primeira leitura e a prova é pega pela segunda leitura, não pulada.
    [Fact]
    public async Task LacunaSoEAtravessadaComProvaEConfirmacaoNoMeioNaoSePerde()
    {
        var mundo = new Mundo();
        var minha = mundo.Execucao(1, "cli-local", 1000);
        mundo.Evento(1, minha);
        mundo.Evento(4, minha);
        mundo.Evento(6, minha);
        // O 3 confirma enquanto a prova é pedida; o 2 e o 5 foram desfeitos.
        mundo.AntesDaProva = () => mundo.Evento(3, minha);

        var lote = await mundo.Leitor().LerAsync(Dono, new CursorDeEventos(0));
        Assert.Equal([1L, 3, 4, 6], lote.Eventos.Select(e => e.Sequencia));
        Assert.Equal(new CursorDeEventos(6), lote.Cursor);
    }

    // A prova vale só para o que foi reservado antes dela: o que aparece depois, com falta acima do último lido, espera outra.
    [Fact]
    public void FaltaAcimaDoProvadoNaoEAtravessada()
    {
        var execucao = new Execucao(1, TipoDeExecucao.Avulsa, "cli-local", 1000, "{}", null, Agora);
        var lidos = new[] { 11L, 13, 15 }.Select(s => Mundo.Com(s, EventoDeOrquestracao.DaExecucao(execucao,
            TipoDeEventoDeOrquestracao.ExecucaoTransitou, null, Agora))).ToArray();
        var (seguros, cursor, parou) = EventosAoVivoAppService.Seguros(lidos, new CursorDeEventos(10), 13);
        Assert.Equal([11L, 13], seguros.Select(e => e.Sequencia));
        Assert.Equal(new CursorDeEventos(13), cursor);
        Assert.True(parou);
        var (semProva, cursorSemProva, _) = EventosAoVivoAppService.Seguros(lidos, new CursorDeEventos(10), 10);
        Assert.Equal([11L], semProva.Select(e => e.Sequencia));
        Assert.Equal(new CursorDeEventos(11), cursorSemProva);
    }

    // Quem começa sem cursor não começa acima de uma reserva em aberto: o início espera a prova, e o 6 que confirma depois
    // fica antes do ponto de partida já confirmado, nunca perdido entre os dois.
    [Fact]
    public async Task InicioEsperaAsReservasEmAbertoAntesDeEscolherOPontoDePartida()
    {
        var mundo = new Mundo { ReservasEmAberto = true };
        var minha = mundo.Execucao(1, "cli-local", 1000);
        mundo.Evento(5, minha);
        mundo.Evento(7, minha);

        var inicio = mundo.Leitor().InicioAsync();
        await Task.Delay(300);
        Assert.False(inicio.IsCompleted);
        mundo.Evento(6, minha);
        mundo.Evento(8, minha);
        mundo.ReservasEmAberto = false;
        Assert.Equal(new CursorDeEventos(8), await inicio.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task InicioSemProvaNoPrazoRecusaEmVezDeChutar()
    {
        var mundo = new Mundo { ReservasEmAberto = true };
        mundo.Evento(3, mundo.Execucao(1, "cli-local", 1000));
        var inicio = mundo.Leitor().InicioAsync();
        mundo.Relogio.Avancar(EventosAoVivoAppService.EsperaDoInicio);
        await Assert.ThrowsAsync<InvalidOperationException>(() => inicio.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task SoEventosDoDonoChegamEOCursorPassaPelosOutros()
    {
        var mundo = new Mundo();
        var minha = mundo.Execucao(1, "cli-local", 1000);
        var ligada = mundo.Execucao(2, "telegram", 77);
        var alheia = mundo.Execucao(3, "cli-local", 2000);
        mundo.Evento(1, minha);
        mundo.Evento(2, alheia);
        mundo.Evento(3, ligada);
        mundo.Evento(4, null);
        mundo.Evento(5, alheia);

        var dono = new ProprietarioDaExecucao("cli-local", 1000, "juan", [new IdentidadeDeCanal("telegram", 77)]);
        var lote = await mundo.Leitor().LerAsync(dono, new CursorDeEventos(0));
        Assert.Equal([("J000001", 1L), ("J000002", 3L)], lote.Eventos.Select(e => (e.Execucao, e.Sequencia)));
        // Os de outro dono e o sem execução não saem, mas o cursor passa deles: reconectar não os relê.
        Assert.Equal(5, lote.Cursor.Sequencia);

        var outro = await mundo.Leitor().LerAsync(new ProprietarioDaExecucao("cli-local", 1000), new CursorDeEventos(0));
        Assert.Equal(["J000001"], outro.Eventos.Select(e => e.Execucao));
    }

    // Só os estados de uma transição e o motivo do cancelamento saem, como nas consultas. Os dados reais de SolicitacaoResolvida
    // e RoteiroLiberadoAposClaim levam o GUID da aprovação, autor e hash: nada disso pode estar no JSON transmitido.
    [Fact]
    public async Task SoMetadadosPublicosSaemNoJsonTransmitido()
    {
        const string credencial = "ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var aprovacao = Guid.NewGuid();
        var previa = Guid.NewGuid();
        var mundo = new Mundo();
        var minha = mundo.Execucao(1, "cli-local", 1000);
        mundo.Evento(1, minha, JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["decisao"] = "Aprovado", ["autor"] = "cli-local:1000", ["artefato"] = "a1b2c3d4e5f6", ["rodada"] = "2",
            ["autorizacaoPrevia"] = previa.ToString("D")
        }), TipoDeEventoDeOrquestracao.SolicitacaoResolvida);
        mundo.Evento(2, minha, JsonSerializer.Serialize(new { aprovacao, autor = "cli-local:1000", issue = 410 }),
            TipoDeEventoDeOrquestracao.RoteiroLiberadoAposClaim);
        mundo.Evento(3, minha, JsonSerializer.Serialize(new Dictionary<string, string?>
            { ["de"] = "Pendente", ["para"] = "EmExecucao", ["aprovacao"] = aprovacao.ToString("N") }));
        mundo.Evento(4, minha, JsonSerializer.Serialize(new Dictionary<string, string?> { ["de"] = "Pendente", ["para"] = "/home/x" }),
            TipoDeEventoDeOrquestracao.EtapaTransitou);
        mundo.Evento(5, minha, JsonSerializer.Serialize(new Dictionary<string, string?>
            { ["autor"] = "cli-local:1000", ["motivo"] = $"parar com {credencial}\nagora" }), TipoDeEventoDeOrquestracao.CancelamentoSolicitado);
        mundo.Evento(6, minha, "não é json");

        var lote = await mundo.Leitor().LerAsync(Dono, new CursorDeEventos(0));
        var json = ProtocoloDaSupervisao.Dados(new { Cursor = lote.Cursor.Sequencia, lote.Eventos }).GetRawText();
        foreach (var proibido in new[] { aprovacao.ToString("D"), aprovacao.ToString("N"), previa.ToString("D"), "cli-local:1000",
                     "a1b2c3d4e5f6", "/home/x", "ghp_", minha.Id.ToString("D"), "decisao", "issue", "rodada", "autor" })
            Assert.DoesNotContain(proibido, json, StringComparison.OrdinalIgnoreCase);

        var e = lote.Eventos;
        Assert.Equal(6, e.Count);
        Assert.All(e.Take(2), x => Assert.Equal((null, null, null), (x.De, x.Para, x.Motivo)));
        Assert.Equal(("Pendente", "EmExecucao"), (e[2].De, e[2].Para));
        // Estado de etapa conferido contra o enum: texto que não é estado não sai.
        Assert.Equal(("Pendente", (string?)null), (e[3].De, e[3].Para));
        Assert.Equal(AcompanhamentoDeExecucoesAppService.Seguro($"parar com {credencial}\nagora",
            AcompanhamentoDeExecucoesAppService.TamanhoMaximoDoTexto), e[4].Motivo);
        Assert.Equal((null, null, null), (e[5].De, e[5].Para, e[5].Motivo));
        Assert.DoesNotContain(typeof(EventoAoVivoDto).GetProperties(), p => p.PropertyType == typeof(Guid) || p.PropertyType == typeof(Guid?));
    }

    [Fact]
    public async Task LoteCheioAvisaQueHaMais()
    {
        var mundo = new Mundo();
        var minha = mundo.Execucao(1, "cli-local", 1000);
        for (var i = 1; i <= EventosAoVivoAppService.TamanhoDoLote + 3; i++) mundo.Evento(i, minha);
        var primeiro = await mundo.Leitor().LerAsync(Dono, new CursorDeEventos(0));
        Assert.True(primeiro.HaMais);
        Assert.Equal(EventosAoVivoAppService.TamanhoDoLote, primeiro.Eventos.Count);
        var segundo = await mundo.Leitor().LerAsync(Dono, primeiro.Cursor);
        Assert.False(segundo.HaMais);
        Assert.Equal(3, segundo.Eventos.Count);
        Assert.Equal(EventosAoVivoAppService.TamanhoDoLote + 3, (await mundo.Leitor().InicioAsync()).Sequencia);
    }

    internal sealed class RelogioFalso(DateTimeOffset agora) : TimeProvider
    {
        private DateTimeOffset agora = agora;
        public void Avancar(TimeSpan tempo) => agora += tempo;
        public override DateTimeOffset GetUtcNow() => agora;
    }

    private sealed class Mundo
    {
        private readonly List<EventoDeOrquestracao> eventos = [];
        private readonly Dictionary<Guid, Execucao> execucoes = [];
        public RelogioFalso Relogio { get; } = new(Agora);
        // Alguma transação segura sequência reservada e ainda não confirmada.
        public volatile bool ReservasEmAberto;
        public Action? AntesDaProva { get; set; }

        public EventosAoVivoAppService Leitor() =>
            new(new Eventos(eventos, this), new Execucoes(execucoes), new Etapas(), Relogio);

        public Execucao Execucao(long numero, string canal, long usuario)
        {
            var execucao = new Execucao(numero, TipoDeExecucao.Avulsa, canal, usuario, "{}", null, Agora);
            execucoes[execucao.Id] = execucao;
            return execucao;
        }

        public void Evento(long sequencia, Execucao? execucao, string? dados = null,
            TipoDeEventoDeOrquestracao tipo = TipoDeEventoDeOrquestracao.ExecucaoTransitou)
        {
            var evento = execucao is null
                ? EventoDeOrquestracao.DaSessao(new SessaoDeAgente(1, Domain.Agentes.AgentKind.Claude, "cli-local", 1000, "{}",
                    Domain.Agentes.AgentPermissionProfile.Manual, Agora), TipoDeEventoDeOrquestracao.SessaoCriada, null, dados, Agora)
                : EventoDeOrquestracao.DaExecucao(execucao, tipo, dados, Agora);
            lock (eventos) eventos.Add(Com(sequencia, evento));
        }

        public bool ReservasEncerradas()
        {
            AntesDaProva?.Invoke();
            AntesDaProva = null;
            return !ReservasEmAberto;
        }

        public static EventoDeOrquestracao Com(long sequencia, EventoDeOrquestracao evento)
        {
            typeof(EventoDeOrquestracao).GetProperty(nameof(EventoDeOrquestracao.Sequencia))!.SetValue(evento, sequencia);
            return evento;
        }
    }

    private sealed class Eventos(List<EventoDeOrquestracao> todos, Mundo mundo) : IEventoDeOrquestracaoRepository
    {
        public Task<IReadOnlyList<EventoDeOrquestracao>> ListarDepoisDeAsync(long depoisDe, int limite,
            CancellationToken cancellationToken = default)
        {
            lock (todos)
                return Task.FromResult<IReadOnlyList<EventoDeOrquestracao>>(
                    todos.Where(e => e.Sequencia > depoisDe).OrderBy(e => e.Sequencia).Take(limite).ToArray());
        }

        public Task<long> UltimaSequenciaAsync(CancellationToken cancellationToken = default)
        {
            lock (todos) return Task.FromResult(todos.Count == 0 ? 0 : todos.Max(e => e.Sequencia));
        }

        public Task<bool> ReservasEncerradasAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(mundo.ReservasEncerradas());

        public Task<IReadOnlyList<EventoDeOrquestracao>> ListarDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<EventoDeOrquestracao>> ListarDaSessaoAsync(Guid idSessaoDeAgente, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<EventoDeOrquestracao>> ConsultarDoTipoAsync(IReadOnlyCollection<Guid> idsExecucao,
            TipoDeEventoDeOrquestracao tipo, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<EventoDeOrquestracao?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task AdicionarAsync(EventoDeOrquestracao entidade, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Atualizar(EventoDeOrquestracao entidade) => throw new NotSupportedException();
        public void Remover(EventoDeOrquestracao entidade) => throw new NotSupportedException();
    }

    private sealed class Execucoes(Dictionary<Guid, Execucao> todas) : IExecucaoRepository
    {
        public Task<Execucao?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(todas.GetValueOrDefault(id));

        public Task<long> ReservarNumeroAsync(long acimaDe = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ObterPorNumeroAsync(long numero, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ConsultarPorNumeroAsync(long numero, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> ObterParaAtualizarAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Execucao?> TravarComAncestraisAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Execucao>> ListarDoProprietarioAsync(IReadOnlyCollection<IdentidadeDeCanal> identidades,
            int limiteDeEncerradas, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Execucao>> ListarDaDemandaAsync(Guid idDemanda, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task AdicionarAsync(Execucao entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(Execucao entidade) => throw new NotSupportedException();
        public void Remover(Execucao entidade) => throw new NotSupportedException();
    }

    private sealed class Etapas : IEtapaDaExecucaoRepository
    {
        public Task<IReadOnlyList<EtapaDaExecucao>> ConsultarDasExecucoesAsync(IReadOnlyCollection<Guid> idsExecucao,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<EtapaDaExecucao>>([]);

        public Task<IReadOnlyList<EtapaDaExecucao>> ListarDaExecucaoAsync(Guid idExecucao, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<EtapaDaExecucao>> ListarDoPlanoAsync(Guid idPlano, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<EtapaDaExecucao?> ObterPorIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AdicionarAsync(EtapaDaExecucao entidade, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Atualizar(EtapaDaExecucao entidade) => throw new NotSupportedException();
        public void Remover(EtapaDaExecucao entidade) => throw new NotSupportedException();
    }
}
