using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;

namespace Dante.Tests;

// #416 (AD-131): a entrega incremental do artefato revisado, sem ativar a decisão de quando corrigir. Depois da primeira
// entrega, só um artefato aprovado num gate mais recente gera outra: um commit novo sobre o último entregue, que já é o head
// publicado na branch da PR, com o hash revisado contra a base da worktree. Repetir devolve a mesma entrega; conteúdo além
// do revisado, head local diferente ou entrega anterior não publicada não pedem nada. O ledger e a worktree são simulados.
public sealed class EntregaIncrementalTests
{
    private const string Canal = AprovacaoDeAcaoDominioTests.Canal;
    private const long Dono = AprovacaoDeAcaoDominioTests.Dono;
    private const string Branch = "dante/codex/e1";
    private static readonly string ShaBase = new('1', 40);
    private static readonly string Primeiro = new('2', 40);
    private static readonly string HashPrimeiro = new('a', 64);
    private static readonly string HashRevisado = new('b', 64);
    private static readonly AutorDoCommit Autor = new("Dante Bot", "dante@example.com");

    [Fact]
    public async Task SegundaEntregaVaiSobreOUltimoEntreguePublicadoComOArtefatoRevisado()
    {
        var cenario = new Cenario();
        var solicitada = await cenario.SolicitarAsync();

        Assert.Equal(ResultadoDaSolicitacaoDeEntrega.Solicitada, solicitada.Resultado);
        var pedido = cenario.Solicitacao!;
        Assert.Equal((CatalogoDeAcoes.EntregarArtefatoDoRoteiro.Nome, cenario.GateRevisado.IdEtapa, "@app"),
            (pedido.Acao, pedido.IdEtapa, pedido.Alvo));
        var parametros = JsonSerializer.Deserialize<Dictionary<string, string>>(pedido.ParametrosJson)!;
        // Os mesmos parâmetros da primeira entrega; a base é o commit anterior, e o artefato, o revisado.
        Assert.Equal(["artefato", "autor_email", "autor_nome", "base", "branch", "mensagem"], parametros.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((Primeiro, HashRevisado, Branch), (parametros["base"], parametros["artefato"], parametros["branch"]));
        Assert.Contains("revisado", parametros["mensagem"]);

        // A execução aprovada: a remontagem reproduz o mesmo payload, e o commit vai sobre o anterior com o hash contra a
        // base da worktree. O SHA fica no resultado, que prende o avanço da branch à entrega.
        var aprovacao = cenario.Gravar(pedido);
        var executada = await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), aprovacao.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, executada!.Resultado);
        Assert.Equal(new CommitDoArtefatoDto(Primeiro, HashRevisado, Autor, parametros["mensagem"], ShaBase), cenario.Commitado);
        Assert.Equal(cenario.NovoCommit, EntregaDoArtefatoAppService.CommitEntregue(aprovacao));
    }

    [Fact]
    public async Task RepetirDevolveAMesmaEntregaSemPedirOutra()
    {
        // Só o primeiro gate: a entrega dele já existe.
        var unica = new Cenario(revisado: false);
        Assert.Equal(ResultadoDaSolicitacaoDeEntrega.JaEntregue, (await unica.SolicitarAsync()).Resultado);
        Assert.Null(unica.Solicitacao);

        // O revisado também já entregue: a mesma entrega, nenhum pedido novo.
        var cenario = new Cenario();
        cenario.Ledger.Add(cenario.Entrega(Primeiro, new string('3', 40), HashRevisado, cenario.GateRevisado));
        var repetida = await cenario.SolicitarAsync();
        Assert.Equal(ResultadoDaSolicitacaoDeEntrega.JaEntregue, repetida.Resultado);
        Assert.Null(cenario.Solicitacao);
    }

    // A → B → A: o gate que restaura o artefato da primeira entrega é uma revisão, não uma repetição. A entrega antiga com o
    // mesmo conteúdo não é devolvida (a PR ficaria em B); o pedido novo vai sobre a ponta B, e repeti-lo devolve essa última.
    [Fact]
    public async Task ReversaoRevisadaGeraNovoCommitSobreAPontaEARepeticaoDevolveAUltima()
    {
        var cenario = new Cenario();
        var segundo = new string('3', 40);
        var entregaB = cenario.Entrega(Primeiro, segundo, HashRevisado, cenario.GateRevisado);
        cenario.Ledger.Add(entregaB);
        cenario.Ledger.Add(cenario.Avanco(Primeiro, segundo));
        cenario.AprovarGate(HashPrimeiro);
        cenario.Artefato = new ArtefatoDaWorktreeDto(segundo, HashPrimeiro, false);

        var solicitada = await cenario.SolicitarAsync();
        Assert.Equal(ResultadoDaSolicitacaoDeEntrega.Solicitada, solicitada.Resultado);
        var parametros = JsonSerializer.Deserialize<Dictionary<string, string>>(cenario.Solicitacao!.ParametrosJson)!;
        Assert.Equal((segundo, HashPrimeiro), (parametros["base"], parametros["artefato"]));
        Assert.Null(cenario.Obtida);

        var aprovacao = cenario.Gravar(cenario.Solicitacao!);
        var executada = await cenario.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(Canal, Dono), aprovacao.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, executada!.Resultado);
        Assert.Equal(new CommitDoArtefatoDto(segundo, HashPrimeiro, Autor, parametros["mensagem"], ShaBase), cenario.Commitado);
        Assert.Equal(cenario.NovoCommit, EntregaDoArtefatoAppService.CommitEntregue(aprovacao));

        // Repetir o pedido: a última entrega (o filho de B), nenhum pedido novo.
        var pedidos = cenario.Pedidos;
        var repetida = await cenario.SolicitarAsync();
        Assert.Equal(ResultadoDaSolicitacaoDeEntrega.JaEntregue, repetida.Resultado);
        Assert.Equal(aprovacao.Id, cenario.Obtida);
        Assert.Equal(pedidos, cenario.Pedidos);
    }

    [Theory]
    [InlineData("conteudo_alheio", "mudou depois da aprovação no gate")]
    [InlineData("head_local_diferente", "não está no último commit entregue")]
    [InlineData("anterior_nao_publicada", "não é o head publicado pelo D.A.N.T.E.")]
    [InlineData("publicada_em_outro_commit", "não é o head publicado pelo D.A.N.T.E.")]
    [InlineData("entregas_bifurcadas", "duas entregas sobre o mesmo commit")]
    public async Task EntregaIncrementalRecusadaNaoChegaAoGateway(string caso, string motivo)
    {
        var cenario = new Cenario();
        switch (caso)
        {
            case "conteudo_alheio": cenario.Artefato = cenario.Artefato with { Hash = new string('c', 64) }; break;
            case "head_local_diferente": cenario.Artefato = cenario.Artefato with { Head = new string('9', 40) }; break;
            case "anterior_nao_publicada": cenario.Ledger.RemoveAll(a => a.Acao == CatalogoDeAcoes.PublicarBranch.Nome); break;
            case "publicada_em_outro_commit":
                cenario.Ledger.RemoveAll(a => a.Acao == CatalogoDeAcoes.PublicarBranch.Nome);
                cenario.Ledger.Add(cenario.Publicacao(new string('8', 40)));
                break;
            default: cenario.Ledger.Add(cenario.Entrega(ShaBase, new string('7', 40), new string('d', 64), cenario.GatePrimeiro)); break;
        }
        var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => cenario.SolicitarAsync());
        Assert.Contains(motivo, recusa.Message);
        Assert.Null(cenario.Solicitacao);
    }

    // O push da entrega anterior ficou sem resposta: com o commit no GitHub, ela conta como publicada, e a próxima vai sobre ela.
    // Sem confirmação (ausente ou ilegível), nada é pedido.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task EntregaSobreAvancoIncertoSoComOEfeitoConfirmadoNoProvedor(bool? confirmado)
    {
        var cenario = new Cenario { EfeitoNoProvedor = confirmado };
        var segundo = new string('3', 40);
        cenario.Ledger.Add(cenario.Entrega(Primeiro, segundo, HashRevisado, cenario.GateRevisado));
        var incerto = cenario.Avanco(Primeiro, segundo, incerto: true);
        cenario.Ledger.Add(incerto);
        cenario.AprovarGate(HashPrimeiro);
        cenario.Artefato = new ArtefatoDaWorktreeDto(segundo, HashPrimeiro, false);

        if (confirmado == true)
        {
            Assert.Equal(ResultadoDaSolicitacaoDeEntrega.Solicitada, (await cenario.SolicitarAsync()).Resultado);
            Assert.Equal(segundo, JsonSerializer.Deserialize<Dictionary<string, string>>(cenario.Solicitacao!.ParametrosJson)!["base"]);
        }
        else
        {
            var recusa = await Assert.ThrowsAsync<InvalidOperationException>(() => cenario.SolicitarAsync());
            Assert.Contains("não é o head publicado pelo D.A.N.T.E.", recusa.Message);
            Assert.Null(cenario.Solicitacao);
        }
        Assert.Equal([incerto.Id], cenario.Conferidas);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Incerto, incerto.Estado);
    }

    // Um ledger, uma worktree e um Git de commit simulados, com a primeira entrega executada e publicada e o gate revisado
    // aprovado depois dela.
    private sealed class Cenario
    {
        private readonly DateTimeOffset agora = DateTimeOffset.UtcNow;
        private readonly Execucao execucao;
        private readonly ReservaDeWorktree reserva;
        private readonly List<PedidoDeAprovacao> gates = [];
        private readonly Dictionary<Guid, EtapaDaExecucao> etapas = [];
        private readonly EtapaDaExecucao gate3;

        public Cenario(bool revisado = true)
        {
            execucao = new Execucao(1, TipoDeExecucao.Roteiro, Canal, Dono, "{}", null, agora, null, Guid.NewGuid());
            var escrita = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.TurnoDeAgente, true, PoliticaDeRetomada.ComConfirmacao, agora);
            var gate1 = new EtapaDaExecucao(execucao, 2, TipoDeEtapa.AprovacaoHumana, false, PoliticaDeRetomada.Nunca, agora);
            var gate2 = new EtapaDaExecucao(execucao, 3, TipoDeEtapa.AprovacaoHumana, false, PoliticaDeRetomada.Nunca, agora);
            // A etapa de um gate posterior (a reversão do artefato), criada antes de a execução encerrar.
            gate3 = new EtapaDaExecucao(execucao, 4, TipoDeEtapa.AprovacaoHumana, false, PoliticaDeRetomada.Nunca, agora);
            etapas[gate1.Id] = gate1;
            etapas[gate2.Id] = gate2;
            etapas[gate3.Id] = gate3;
            reserva = new ReservaDeWorktree(execucao, escrita, "@app", true, "/srv/repos/app", "/srv/worktrees/app-e1", Branch,
                ShaBase, Environment.MachineName, agora);
            reserva.Liberar(agora);
            GatePrimeiro = new PedidoDeAprovacao(execucao, gate1, 0, new string('e', 64), HashPrimeiro, agora);
            GatePrimeiro.Aprovar(Canal, Dono, HashPrimeiro, agora.AddMinutes(1));
            gates.Add(GatePrimeiro);
            GateRevisado = new PedidoDeAprovacao(execucao, gate2, 1, new string('f', 64), HashRevisado, agora.AddMinutes(2));
            if (revisado)
            {
                GateRevisado.Aprovar(Canal, Dono, HashRevisado, agora.AddMinutes(3));
                gates.Add(GateRevisado);
            }
            execucao.Iniciar(agora);
            execucao.Concluir(agora);
            Ledger.Add(Entrega(ShaBase, Primeiro, HashPrimeiro, GatePrimeiro));
            Ledger.Add(Publicacao(Primeiro));
            Artefato = new ArtefatoDaWorktreeDto(Primeiro, revisado ? HashRevisado : HashPrimeiro, false);
            Servico = Montar();
        }

        public PedidoDeAprovacao GatePrimeiro { get; }
        public PedidoDeAprovacao GateRevisado { get; }
        public List<AprovacaoDeAcao> Ledger { get; } = [];
        public ArtefatoDaWorktreeDto Artefato { get; set; }
        public SolicitacaoDeAcaoDto? Solicitacao { get; private set; }
        public int Pedidos { get; private set; }
        // A aprovação que o serviço devolveu pelo gateway (a entrega já feita, na repetição).
        public Guid? Obtida { get; private set; }
        public CommitDoArtefatoDto? Commitado { get; private set; }
        // O que o provedor responde sobre um push incerto, e quais foram consultados.
        public bool? EfeitoNoProvedor { get; init; }
        public List<Guid> Conferidas { get; } = [];
        public string NovoCommit { get; } = new('4', 40);
        public EntregaDoArtefatoAppService Servico { get; }

        public Task<SolicitacaoDeEntregaDto> SolicitarAsync() =>
            Servico.SolicitarAsync(new ProprietarioDaExecucao(Canal, Dono), execucao.Codigo, null);

        // A entrega executada, como o gateway a grava: o resultado traz o SHA do commit.
        public AprovacaoDeAcao Entrega(string baseDoCommit, string commit, string artefato, PedidoDeAprovacao gate)
        {
            var aprovacao = Aprovada(CatalogoDeAcoes.EntregarArtefatoDoRoteiro, etapas[gate.IdEtapa], EntregaDoArtefatoAppService.Capacidades,
                new Dictionary<string, string>
                {
                    ["artefato"] = artefato, ["autor_email"] = Autor.Email, ["autor_nome"] = Autor.Nome, ["base"] = baseDoCommit,
                    ["branch"] = Branch, ["mensagem"] = "Artefato"
                });
            aprovacao.IniciarExecucao(payloads[aprovacao.Id], agora);
            aprovacao.Concluir($"Commit {commit} na branch {Branch} sobre {baseDoCommit[..12]}, sem push.", agora);
            return aprovacao;
        }

        public AprovacaoDeAcao Publicacao(string commit)
        {
            var aprovacao = Aprovada(CatalogoDeAcoes.PublicarBranch, null, MutacoesDeCodigoAppService.Capacidades(CatalogoDeAcoes.PublicarBranch),
                new Dictionary<string, string>
                {
                    ["arquivos"] = "1", ["base"] = ShaBase, ["base_branch"] = "main", ["branch"] = Branch, ["commit"] = commit,
                    ["commits"] = "1", ["issue"] = "7", ["repositorio_id"] = "42"
                });
            aprovacao.IniciarExecucao(payloads[aprovacao.Id], agora);
            aprovacao.Concluir($"Branch {Branch} publicada em {commit[..12]}, sem --force.", agora);
            return aprovacao;
        }

        // O avanço executado da branch da PR, do head publicado ao commit da entrega seguinte.
        public AprovacaoDeAcao Avanco(string head, string commit, bool incerto = false)
        {
            var aprovacao = Aprovada(CatalogoDeAcoes.AtualizarBranch, null, MutacoesDeCodigoAppService.Capacidades(CatalogoDeAcoes.AtualizarBranch),
                new Dictionary<string, string>
                {
                    ["arquivos"] = "1", ["base"] = ShaBase, ["base_branch"] = "main", ["branch"] = Branch, ["commit"] = commit,
                    ["commits"] = "1", ["head"] = head, ["issue"] = "7", ["pull_request"] = "500", ["pull_request_id"] = "5000",
                    ["repositorio_id"] = "42"
                });
            aprovacao.IniciarExecucao(payloads[aprovacao.Id], agora);
            if (incerto) aprovacao.MarcarIncerta("Push sem resposta.", null, agora);
            else aprovacao.Concluir($"Branch {Branch} avançada de {head[..12]} para {commit[..12]}, sem --force.", agora);
            return aprovacao;
        }

        // O gate posterior do artefato, aprovado depois dos anteriores.
        public void AprovarGate(string hash)
        {
            var gate = new PedidoDeAprovacao(execucao, gate3, gates.Count, new string('0', 64), hash, agora.AddMinutes(10 * gates.Count));
            gate.Aprovar(Canal, Dono, hash, agora.AddMinutes(10 * gates.Count + 1));
            gates.Add(gate);
        }

        // O pedido capturado, gravado e aprovado pelo dono, como o gateway faria.
        public AprovacaoDeAcao Gravar(SolicitacaoDeAcaoDto pedido)
        {
            var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.EntregarArtefatoDoRoteiro, execucao.Id, pedido.IdEtapa, pedido.Alvo,
                pedido.Capacidades, SolicitanteDaAcao.Dono(Canal, Dono), pedido.ParametrosJson);
            var aprovacao = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, etapas[pedido.IdEtapa!.Value], agora);
            aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, agora);
            Ledger.Add(aprovacao);
            return aprovacao;
        }

        private AprovacaoDeAcao Aprovada(DefinicaoDeAcao acao, EtapaDaExecucao? etapa, IReadOnlyList<string> capacidades,
            Dictionary<string, string> parametros)
        {
            var payload = PayloadDaAcao.Montar(acao, execucao.Id, etapa?.Id, "@app", capacidades, SolicitanteDaAcao.Dono(Canal, Dono),
                JsonSerializer.Serialize(parametros));
            var aprovacao = AprovacaoDeAcao.Solicitar(payload, execucao, execucao, etapa, agora);
            aprovacao.Aprovar(Canal, Dono, aprovacao.Hash, agora);
            payloads[aprovacao.Id] = payload;
            return aprovacao;
        }

        private readonly Dictionary<Guid, PayloadDaAcao> payloads = [];

        private EntregaDoArtefatoAppService Montar()
        {
            var fila = Falso<IFilaDeTrabalho>.Criar((m, a) => m.Name == nameof(IFilaDeTrabalho.ExecutarEmTransacaoAsync)
                ? ((Func<CancellationToken, Task>)a[0]!)(CancellationToken.None) : throw new NotSupportedException(m.Name));
            var execucoes = Falso<IExecucaoRepository>.Criar((m, _) => m.Name switch
            {
                nameof(IExecucaoRepository.ObterParaAtualizarAsync) or nameof(IExecucaoRepository.ObterPorIdAsync) or
                    nameof(IExecucaoRepository.ConsultarPorNumeroAsync) => Task.FromResult<Execucao?>(execucao),
                _ => throw new NotSupportedException(m.Name)
            });
            var pedidos = Falso<IPedidoDeAprovacaoRepository>.Criar((m, _) => m.Name == nameof(IPedidoDeAprovacaoRepository.ListarDaExecucaoAsync)
                ? Task.FromResult<IReadOnlyList<PedidoDeAprovacao>>(gates.ToArray()) : throw new NotSupportedException(m.Name));
            var reservas = Falso<IReservaDeWorktreeRepository>.Criar((m, _) => m.Name == nameof(IReservaDeWorktreeRepository.ListarDaExecucaoAsync)
                ? Task.FromResult<IReadOnlyList<ReservaDeWorktree>>([reserva]) : throw new NotSupportedException(m.Name));
            var aprovacoes = Falso<IAprovacaoDeAcaoRepository>.Criar((m, a) => m.Name switch
            {
                nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync) => Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>(Ledger.ToArray()),
                nameof(IAprovacaoDeAcaoRepository.ObterPorIdAsync) => Task.FromResult(Ledger.FirstOrDefault(x => x.Id == (Guid)a[0]!)),
                _ => throw new NotSupportedException(m.Name)
            });
            // O gateway: captura o pedido e, na execução, confere o payload remontado com o gravado antes de executar.
            var gateway = Falso<IAprovacoesDeAcaoAppService>.Criar((m, a) =>
            {
                switch (m.Name)
                {
                    case nameof(IAprovacoesDeAcaoAppService.SolicitarAsync):
                        Solicitacao = (SolicitacaoDeAcaoDto)a[0]!;
                        Pedidos++;
                        return Task.FromResult(new PedidoDeAcaoDto(null!, true));
                    case nameof(IAprovacoesDeAcaoAppService.ObterAsync):
                        Obtida = (Guid)a[1]!;
                        return Task.FromResult<AprovacaoDeAcaoDto?>(null);
                    case nameof(IAprovacoesDeAcaoAppService.ExecutarAsync):
                        return ExecutarAsync(Ledger.Single(x => x.Id == (Guid)a[0]!), (ExecucaoDaAcaoProtegida)a[1]!);
                    default:
                        throw new NotSupportedException(m.Name);
                }
            });
            var commits = Falso<ICommitDeWorktree>.Criar((m, a) =>
            {
                switch (m.Name)
                {
                    case nameof(ICommitDeWorktree.LerArtefatoAsync):
                        return Task.FromResult(Artefato);
                    case nameof(ICommitDeWorktree.CommitarAsync):
                        Commitado = (CommitDoArtefatoDto)a[1]!;
                        return Task.FromResult<DesfechoDoCommitDto>(new DesfechoDoCommitDto.Commitado(NovoCommit));
                    default:
                        throw new NotSupportedException(m.Name);
                }
            });
            var mutacoes = Falso<IMutacoesDeCodigoAppService>.Criar((m, a) =>
            {
                if (m.Name != nameof(IMutacoesDeCodigoAppService.EfeitoConfirmadoAsync)) throw new NotSupportedException(m.Name);
                Conferidas.Add(((AprovacaoDeAcao)a[0]!).Id);
                return Task.FromResult(EfeitoNoProvedor);
            });
            return new EntregaDoArtefatoAppService(fila.Servico, execucoes.Servico, pedidos.Servico, reservas.Servico,
                aprovacoes.Servico, gateway.Servico, commits.Servico, new OpcoesDaEntrega(Autor), mutacoes: () => mutacoes.Servico);
        }

        private async Task<ExecucaoDeAcaoDto> ExecutarAsync(AprovacaoDeAcao aprovacao, ExecucaoDaAcaoProtegida execucaoDaAcao)
        {
            var atual = await execucaoDaAcao.RemontarPayload(aprovacao, CancellationToken.None);
            Assert.Equal(InicioDaExecucaoDaAcao.Iniciada, aprovacao.IniciarExecucao(atual, agora));
            var desfecho = Assert.IsType<DesfechoDaAcaoProtegida.Executada>(await execucaoDaAcao.Executar(aprovacao, CancellationToken.None));
            aprovacao.Concluir(desfecho.Resultado, agora);
            return new ExecucaoDeAcaoDto(ResultadoDaExecucaoDeAcao.Executada, null);
        }
    }
}
