using System.Globalization;
using System.Text.Json;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

public enum TipoDeRecuperacaoAutomatica
{
    // Mais uma rodada de correção depois do limite do roteiro (#450, AD-142).
    RodadaAdicional,
    // O passo de escrita continuou na mesma worktree depois de a sessão acabar antes do fim.
    RetomadaDaEscrita,
    // A esteira reabriu uma Issue encerrada cuja execução ainda era recuperável (#454, AD-144).
    Reabertura,
    // A esteira tirou da espera uma Issue que não precisava mais de pessoa (#497, AD-163).
    RetomadaAutomatica
}

public sealed record ValidacoesDoRelatorioDto(int Aprovadas, int Reprovadas, int Indisponiveis);

public sealed record RecuperacaoDoRelatorioDto(TipoDeRecuperacaoAutomatica Tipo, int Quantidade);

// Decisões: o dono decidiu o resultado revisado (a decisão automática, pela autorização prévia, não conta). Retomadas: o dono tirou a
// Issue da espera ou a reabriu. Trocas: autorizações confirmadas no lugar de outra. Ajustes: confirmação nova, pausa, retomada,
// revogação ou mudança de capacidade.
public sealed record IntervencoesDoRelatorioDto(int Decisoes, int Retomadas, int TrocasDeAutorizacao, int AjustesDeAutorizacao)
{
    public int Total => Decisoes + Retomadas + TrocasDeAutorizacao + AjustesDeAutorizacao;
}

// Por projeto (ou o total, com Alias nulo). Issues contam uma vez por número em cada coluna; revisões e correções são as das execuções
// entregues no período, inteiras.
public sealed record ProjetoNoRelatorioDto(string? Alias, int Assumidas, int Entregues, int Paradas, int Encerradas, int PrsComCiVerde,
    int Revisoes, int Correcoes, double? RevisoesPorEntregue, double? CorrecoesPorEntregue, ValidacoesDoRelatorioDto Validacoes,
    IReadOnlyList<RecuperacaoDoRelatorioDto> Recuperacoes, IntervencoesDoRelatorioDto Intervencoes);

public sealed record HorasPorMotivoDto(MotivoDaOciosidade Motivo, double Horas);

// Horas de vaga (vagas × horas) de um provedor no tempo disponível: ocupadas por sessões de execução, e as ociosas pelo motivo do
// instante, com trabalho elegível que uma vaga apta poderia ter assumido ou sem ele.
public sealed record VagasDoRelatorioDto(AgentKind Provedor, double HorasDisponiveis, double HorasOcupadas, double OciosoComTrabalho,
    double OciosoSemTrabalho, IReadOnlyList<HorasPorMotivoDto> ComTrabalho, IReadOnlyList<HorasPorMotivoDto> SemTrabalho)
{
    public double? Ocupacao => HorasDisponiveis > 0 ? HorasOcupadas / HorasDisponiveis : null;
}

// Relatório da operação contínua (#478, AD-153), só do ledger. Horas do relógio: o período se divide em sem medição (antes do primeiro
// marco), indisponível (o Worker não estava rodando a esteira) e disponível. OciosoComTrabalho é a soma dos provedores: o número do aceite.
public sealed record RelatorioDaEsteiraDto(DateTimeOffset Desde, DateTimeOffset Ate, DateTimeOffset? MedidoDesde, double HorasDoPeriodo,
    double HorasSemMedicao, double HorasIndisponiveis, double HorasDisponiveis, double OciosoComTrabalho,
    IReadOnlyList<ProjetoNoRelatorioDto> Projetos, ProjetoNoRelatorioDto Total, IReadOnlyList<VagasDoRelatorioDto> Vagas);

// Fatos lidos do banco para um período. Marcos: os do período e o último de cada chave antes dele (o estado no início). Eventos e
// autorizações: só os do período, das execuções da esteira. Revisões e correções: das execuções que a esteira entregou no período.
public sealed record SessaoNoRelatorio(AgentKind Provedor, DateTimeOffset Inicio, DateTimeOffset? Fim);

public sealed record IssueNoRelatorio(Guid Id, Guid IdExecucao, string Alias, int Issue);

public sealed record EventoNoRelatorio(Guid IdExecucao, TipoDeEventoDeOrquestracao Tipo, string? Dados, DateTimeOffset Quando);

// Troca: a confirmação de uma autorização no lugar de outra, ou a revogação da substituída.
public sealed record EventoDeAutorizacaoNoRelatorio(string Alias, TipoDeEventoDaAutorizacao Tipo, bool Troca, DateTimeOffset Quando);

public sealed record FatosDoRelatorio
{
    public DateTimeOffset? InicioDaMedicao { get; init; }
    public IReadOnlyList<MarcoDaEsteira> Marcos { get; init; } = [];
    public IReadOnlyList<SessaoNoRelatorio> Sessoes { get; init; } = [];
    public IReadOnlyList<IssueNoRelatorio> Issues { get; init; } = [];
    public IReadOnlyList<EventoNoRelatorio> Eventos { get; init; } = [];
    public IReadOnlyDictionary<Guid, int> RevisoesPorExecucao { get; init; } = new Dictionary<Guid, int>();
    public IReadOnlyDictionary<Guid, int> CorrecoesPorExecucao { get; init; } = new Dictionary<Guid, int>();
    public IReadOnlyList<EventoDeAutorizacaoNoRelatorio> Autorizacoes { get; init; } = [];
}

// Lê do banco os fatos de um período, com as datas já em UTC.
public interface ILeituraDoRelatorioDaEsteira
{
    Task<FatosDoRelatorio> LerAsync(DateTimeOffset desde, DateTimeOffset ate, CancellationToken cancellationToken = default);
}

public interface IRelatorioDaEsteiraAppService
{
    // Sem período, as últimas 24 horas. Datas em qualquer fuso viram UTC; o fim nunca passa de agora.
    Task<RelatorioDaEsteiraDto> GerarAsync(DateTimeOffset? desde = null, DateTimeOffset? ate = null, CancellationToken cancellationToken = default);
}

public sealed class RelatorioDaEsteiraAppService(ILeituraDoRelatorioDaEsteira leitura, TimeProvider? relogio = null) : IRelatorioDaEsteiraAppService
{
    public static readonly TimeSpan PeriodoPadrao = TimeSpan.FromHours(24);
    public static readonly TimeSpan PeriodoMaximo = TimeSpan.FromDays(31);

    public async Task<RelatorioDaEsteiraDto> GerarAsync(DateTimeOffset? desde = null, DateTimeOffset? ate = null,
        CancellationToken cancellationToken = default)
    {
        var agora = (relogio ?? TimeProvider.System).GetUtcNow();
        var fim = (ate ?? agora).ToUniversalTime();
        if (fim > agora) fim = agora;
        var inicio = (desde ?? fim - PeriodoPadrao).ToUniversalTime();
        if (inicio >= fim) throw new ArgumentException("O início do período precisa ser antes do fim (e do agora).");
        if (fim - inicio > PeriodoMaximo) throw new ArgumentException($"O período vai até {PeriodoMaximo.TotalDays:0} dias.");
        return RelatorioDaEsteira.Calcular(await leitura.LerAsync(inicio, fim, cancellationToken), inicio, fim);
    }

    // [desde] [até] do pedido: data (aaaa-mm-dd) ou data e hora ISO 8601, com ou sem fuso. Sem fuso, é a hora deste host.
    public static (DateTimeOffset? Desde, DateTimeOffset? Ate) Interpretar(IReadOnlyList<string> argumentos, TimeZoneInfo? fuso = null)
    {
        if (argumentos.Count > 2) throw new ArgumentException("Use: esteira-relatorio [desde] [até].");
        return (argumentos.Count > 0 ? Instante(argumentos[0], fuso) : null, argumentos.Count > 1 ? Instante(argumentos[1], fuso) : null);
    }

    private static DateTimeOffset Instante(string texto, TimeZoneInfo? fuso)
    {
        texto = texto.Trim();
        if (TemFuso(texto) && DateTimeOffset.TryParse(texto, CultureInfo.InvariantCulture, DateTimeStyles.None, out var comFuso))
            return comFuso.ToUniversalTime();
        if (!DateTime.TryParse(texto, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            throw new ArgumentException($"Data inválida: use aaaa-mm-dd ou aaaa-mm-ddThh:mm, com fuso opcional.");
        var zona = fuso ?? TimeZoneInfo.Local;
        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zona.GetUtcOffset(local)).ToUniversalTime();
    }

    private static bool TemFuso(string texto) =>
        texto.EndsWith('Z') || texto.EndsWith('z') || (texto.Length > 10 && (texto.LastIndexOf('+') > 10 || texto.LastIndexOf('-') > 10));
}

// O cálculo, função pura dos fatos e do período: o mesmo banco dá o mesmo relatório, de qualquer processo.
public static class RelatorioDaEsteira
{
    // O sinal de vida da esteira: depois do último, o Worker vale como disponível até um intervalo e uma folga; daí em diante é
    // indisponível, até o próximo início. O encerramento normal corta no instante exato. O sinal tem relógio próprio, independente do
    // ritmo da volta (que chega a 300 s): conferido a cada poucos segundos, o próximo sempre chega antes de a folga acabar, então o
    // relatório cortado antes dele não acusa queda de um Worker funcionando.
    public static readonly TimeSpan IntervaloDaPresenca = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ToleranciaDaPresenca = IntervaloDaPresenca + TimeSpan.FromMinutes(1);

    // Entre motivos do mesmo instante, o que mais diz sobre a vaga ociosa.
    private static readonly MotivoDaOciosidade[] OrdemComTrabalho =
    [
        MotivoDaOciosidade.Credencial, MotivoDaOciosidade.Cota, MotivoDaOciosidade.Disco, MotivoDaOciosidade.Vaga,
        MotivoDaOciosidade.PlanoRecusado, MotivoDaOciosidade.GrupoIndisponivel, MotivoDaOciosidade.Outro
    ];

    private static readonly MotivoDaOciosidade[] OrdemSemTrabalho =
    [
        MotivoDaOciosidade.Disco, MotivoDaOciosidade.Vaga, MotivoDaOciosidade.SelecaoIndisponivel, MotivoDaOciosidade.FreioDeFalhas,
        MotivoDaOciosidade.PoliticaDoProjeto, MotivoDaOciosidade.SemValidacao, MotivoDaOciosidade.LimiteDaAutorizacao,
        MotivoDaOciosidade.OutroProvedor, MotivoDaOciosidade.GrupoIndisponivel, MotivoDaOciosidade.PlanoRecusado,
        MotivoDaOciosidade.CandidataRecusada, MotivoDaOciosidade.SemAutorizacaoHumana, MotivoDaOciosidade.MarcacoesImpeditivas,
        MotivoDaOciosidade.DependenciaInvalida, MotivoDaOciosidade.JaTeveAVez, MotivoDaOciosidade.IssuesParadas,
        MotivoDaOciosidade.IssuesEncerradas, MotivoDaOciosidade.NaoAvaliadas, MotivoDaOciosidade.DependenciaPendente,
        MotivoDaOciosidade.SemIssueElegivel, MotivoDaOciosidade.SemAutorizacao, MotivoDaOciosidade.ReservaParaPessoas,
        MotivoDaOciosidade.Outro, MotivoDaOciosidade.SemMotivoRegistrado
    ];

    // A espera de uma Issue vale só no andamento em que foi gravada: sem transição antes, ela estava em andamento; depois de a Issue sair
    // do andamento, a espera acabou, e a volta a ele (retomada, reabertura) precisa de espera nova.
    public static bool EsperaValeNoAndamento(MarcoDaEsteira espera, MarcoDaEsteira? transicao)
    {
        ArgumentNullException.ThrowIfNull(espera);
        return transicao is null || (transicao.Para == EstadoDaIssueDaEsteira.EmAndamento && espera.Quando >= transicao.Quando);
    }

    private sealed record Disponibilidade(Guid Boot, DateTimeOffset Inicio, DateTimeOffset Fim);

    public static RelatorioDaEsteiraDto Calcular(FatosDoRelatorio fatos, DateTimeOffset desde, DateTimeOffset ate)
    {
        ArgumentNullException.ThrowIfNull(fatos);
        (desde, ate) = (desde.ToUniversalTime(), ate.ToUniversalTime());
        if (ate < desde) throw new ArgumentException("Período invertido.");
        // Antes do primeiro marco não há medição: nem ocioso nem disponível, e nada é contado.
        var medido = fatos.InicioDaMedicao is { } primeiro ? Max(desde, primeiro.ToUniversalTime()) : ate;
        if (medido > ate) medido = ate;
        var marcos = fatos.Marcos.Where(m => m.Quando < ate).ToArray();
        var boots = Boots(marcos);
        // As vagas de cada Boot e provedor, e quantas delas a conta reservava para pessoas: o contínuo não as usa.
        var capacidades = marcos.Where(m => m.Tipo == TipoDeMarcoDaEsteira.Capacidade && m.Boot is not null)
            .GroupBy(m => (m.Boot!.Value, m.Provedores!.Value))
            .ToDictionary(g => g.Key, g => g.MaxBy(m => m.Quando) is var c ? (Vagas: c!.Valor ?? 0, Reserva: c.Reserva ?? 0) : default);
        var selecoes = Linhas(marcos.Where(m => m.Tipo == TipoDeMarcoDaEsteira.MotivoDaSelecao), m => m.Alias!);
        var esperas = Linhas(marcos.Where(m => m.Tipo == TipoDeMarcoDaEsteira.EsperaDaIssue), m => m.IdIssueDaEsteira!.Value.ToString());
        var estados = Linhas(marcos.Where(m => m.Tipo == TipoDeMarcoDaEsteira.IssueTransitou), m => m.IdIssueDaEsteira!.Value.ToString());
        var sessoes = fatos.Sessoes.Select(s => (s.Provedor, Inicio: s.Inicio.ToUniversalTime(), Fim: s.Fim?.ToUniversalTime() ?? DateTimeOffset.MaxValue))
            .Where(s => s.Fim > s.Inicio).ToArray();
        var provedores = Enum.GetValues<AgentKind>().OrderBy(p => p.ToString(), StringComparer.Ordinal).ToArray();

        var cortes = new SortedSet<DateTimeOffset> { desde, ate, medido };
        foreach (var b in boots) { cortes.Add(b.Inicio); cortes.Add(b.Fim); }
        foreach (var s in sessoes) { cortes.Add(s.Inicio); if (s.Fim != DateTimeOffset.MaxValue) cortes.Add(s.Fim); }
        foreach (var m in marcos) cortes.Add(m.Quando);
        var instantes = cortes.Where(c => c >= desde && c <= ate).ToArray();

        double semMedicao = 0, indisponivel = 0, disponivel = 0;
        var vagas = provedores.ToDictionary(p => p, _ => (Disponivel: 0d, Ocupado: 0d, Com: new Dictionary<MotivoDaOciosidade, double>(),
            Sem: new Dictionary<MotivoDaOciosidade, double>()));
        for (var i = 0; i + 1 < instantes.Length; i++)
        {
            var (a, b) = (instantes[i], instantes[i + 1]);
            var horas = (b - a).TotalHours;
            if (a < medido)
            {
                semMedicao += horas;
                continue;
            }
            if (boots.FirstOrDefault(x => x.Inicio <= a && a < x.Fim) is not { } boot)
            {
                indisponivel += horas;
                continue;
            }
            disponivel += horas;
            foreach (var p in provedores)
            {
                var (capacidade, reserva) = capacidades.GetValueOrDefault((boot.Boot, MarcoDaEsteira.Bit(p)));
                var ocupadas = Math.Min(capacidade, sessoes.Count(s => s.Provedor == p && s.Inicio <= a && a < s.Fim));
                var conta = vagas[p];
                conta.Disponivel += capacidade * horas;
                conta.Ocupado += ocupadas * horas;
                vagas[p] = conta;
                // Das vagas livres, as reservadas para pessoas nunca atendem o trabalho da esteira: não entram no ocioso com trabalho.
                var livres = capacidade - ocupadas;
                var aptas = Math.Max(0, livres - reserva);
                if (livres - aptas > 0)
                    conta.Sem[MotivoDaOciosidade.ReservaParaPessoas] = conta.Sem.GetValueOrDefault(MotivoDaOciosidade.ReservaParaPessoas) +
                        (livres - aptas) * horas;
                if (aptas <= 0) continue;
                var (motivo, comTrabalho) = Atribuir(p, a, selecoes, esperas, estados);
                var destino = comTrabalho ? conta.Com : conta.Sem;
                destino[motivo] = destino.GetValueOrDefault(motivo) + aptas * horas;
            }
        }

        var listaDeVagas = provedores.Select(p => vagas[p]).Zip(provedores, (v, p) => new VagasDoRelatorioDto(p, v.Disponivel, v.Ocupado,
            v.Com.Values.Sum(), v.Sem.Values.Sum(), Horas(v.Com, OrdemComTrabalho), Horas(v.Sem, OrdemSemTrabalho))).ToArray();
        var (projetos, total) = Contar(fatos, marcos, medido, ate);
        return new(desde, ate, fatos.InicioDaMedicao?.ToUniversalTime(), (ate - desde).TotalHours, semMedicao, indisponivel, disponivel,
            listaDeVagas.Sum(v => v.OciosoComTrabalho), projetos, total, listaDeVagas);
    }

    // Cada Boot vale do início até o encerramento, ou até o último sinal mais a folga; nunca depois do início do Boot seguinte.
    private static IReadOnlyList<Disponibilidade> Boots(IEnumerable<MarcoDaEsteira> marcos)
    {
        var lista = marcos.Where(m => m.Boot is not null && m.Tipo is TipoDeMarcoDaEsteira.WorkerIniciado or TipoDeMarcoDaEsteira.WorkerAtivo
                or TipoDeMarcoDaEsteira.WorkerEncerrado)
            .GroupBy(m => m.Boot!.Value)
            .Select(g =>
            {
                var inicio = g.Where(m => m.Tipo == TipoDeMarcoDaEsteira.WorkerIniciado).Select(m => (DateTimeOffset?)m.Quando).Min() ?? g.Min(m => m.Quando);
                var fim = g.Where(m => m.Tipo == TipoDeMarcoDaEsteira.WorkerEncerrado).Select(m => (DateTimeOffset?)m.Quando).Min() ??
                    g.Max(m => m.Quando) + ToleranciaDaPresenca;
                return new Disponibilidade(g.Key, inicio, fim);
            })
            .OrderBy(b => b.Inicio).ToList();
        for (var i = 0; i + 1 < lista.Count; i++)
            if (lista[i].Fim > lista[i + 1].Inicio) lista[i] = lista[i] with { Fim = lista[i + 1].Inicio };
        return lista.Where(b => b.Fim > b.Inicio).ToArray();
    }

    private static Dictionary<string, MarcoDaEsteira[]> Linhas(IEnumerable<MarcoDaEsteira> marcos, Func<MarcoDaEsteira, string> chave) =>
        marcos.GroupBy(chave, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.OrderBy(m => m.Quando).ToArray(), StringComparer.Ordinal);

    private static MarcoDaEsteira? Vigente(MarcoDaEsteira[] linha, DateTimeOffset instante) => linha.LastOrDefault(m => m.Quando <= instante);

    // A seleção vigente de um projeto: todas as causas gravadas no último instante, uma por grupo de provedores.
    private static MarcoDaEsteira[] Conjunto(MarcoDaEsteira[] linha, DateTimeOffset instante) =>
        Vigente(linha, instante) is { } ultimo ? linha.Where(m => m.Quando == ultimo.Quando).ToArray() : [];

    // O motivo de uma vaga ociosa no instante. Com trabalho: alguma Issue em andamento espera vaga deste provedor (ou de qualquer um), ou
    // a seleção de algum projeto tinha Issue elegível que este provedor poderia assumir. Sem trabalho: o motivo das seleções, e o trabalho
    // que só outro provedor poderia assumir.
    private static (MotivoDaOciosidade Motivo, bool ComTrabalho) Atribuir(AgentKind provedor, DateTimeOffset instante,
        Dictionary<string, MarcoDaEsteira[]> selecoes, Dictionary<string, MarcoDaEsteira[]> esperas, Dictionary<string, MarcoDaEsteira[]> estados)
    {
        var com = new List<MotivoDaOciosidade>();
        var sem = new List<MotivoDaOciosidade>();
        foreach (var (issue, linha) in esperas)
        {
            if (Vigente(linha, instante) is not { Motivo: { } motivo and not MotivoDaOciosidade.Nenhum } espera) continue;
            // Só a Issue em andamento espera vaga, e só no andamento em que a espera foi gravada: a reabertura não a reativa.
            if (estados.TryGetValue(issue, out var transicoes) && !EsperaValeNoAndamento(espera, Vigente(transicoes, instante)))
                continue;
            // Com trabalho só para os provedores aptos ao trabalho dela; a espera sem provedor apto conhecido não ocupa ninguém com trabalho.
            var aplica = espera.AplicaSe(provedor);
            if (aplica && espera.ComTrabalho != false) com.Add(motivo);
            else sem.Add(aplica ? motivo : MotivoDaOciosidade.OutroProvedor);
        }
        foreach (var linha in selecoes.Values)
        {
            // A causa deste provedor; sem uma, o trabalho elegível que outro provedor poderia assumir é de outro provedor.
            var conjunto = Conjunto(linha, instante);
            if (conjunto.FirstOrDefault(m => m.AplicaSe(provedor)) is { Motivo: { } motivo } propria)
            {
                if (motivo == MotivoDaOciosidade.Nenhum) continue;
                (propria.ComTrabalho == true ? com : sem).Add(motivo);
            }
            else if (conjunto.Any(m => m.ComTrabalho == true)) sem.Add(MotivoDaOciosidade.OutroProvedor);
        }
        if (com.Count > 0) return (Primeiro(com, OrdemComTrabalho), true);
        return (sem.Count > 0 ? Primeiro(sem, OrdemSemTrabalho) : MotivoDaOciosidade.SemMotivoRegistrado, false);
    }

    private static MotivoDaOciosidade Primeiro(IEnumerable<MotivoDaOciosidade> motivos, MotivoDaOciosidade[] ordem) =>
        motivos.OrderBy(m => Array.IndexOf(ordem, m) is var i and >= 0 ? i : int.MaxValue).ThenBy(m => m).First();

    private static IReadOnlyList<HorasPorMotivoDto> Horas(Dictionary<MotivoDaOciosidade, double> horas, MotivoDaOciosidade[] ordem) =>
        horas.Where(h => h.Value > 0).OrderBy(h => Array.IndexOf(ordem, h.Key) is var i and >= 0 ? i : int.MaxValue).ThenBy(h => h.Key)
            .Select(h => new HorasPorMotivoDto(h.Key, h.Value)).ToArray();

    // ---- contagens, só no período medido ----

    private sealed class Contagem
    {
        public HashSet<int> Assumidas { get; } = [];
        public HashSet<int> Entregues { get; } = [];
        public HashSet<int> Paradas { get; } = [];
        public HashSet<int> Encerradas { get; } = [];
        public HashSet<Guid> EntreguesPorVez { get; } = [];
        public HashSet<int> PrsVerdes { get; } = [];
        public int Revisoes, Correcoes, Aprovadas, Reprovadas, Indisponiveis, Decisoes, Retomadas, Trocas, Ajustes;
        public Dictionary<TipoDeRecuperacaoAutomatica, int> Recuperacoes { get; } = [];
    }

    private static (IReadOnlyList<ProjetoNoRelatorioDto> Projetos, ProjetoNoRelatorioDto Total) Contar(FatosDoRelatorio fatos,
        IReadOnlyList<MarcoDaEsteira> marcos, DateTimeOffset medido, DateTimeOffset ate)
    {
        bool NoPeriodo(DateTimeOffset quando) => quando.ToUniversalTime() >= medido && quando.ToUniversalTime() < ate;
        var porProjeto = new SortedDictionary<string, Contagem>(StringComparer.Ordinal);
        Contagem De(string alias) => porProjeto.TryGetValue(alias, out var c) ? c : porProjeto[alias] = new Contagem();
        var issues = fatos.Issues.ToDictionary(i => i.Id);
        var daExecucao = fatos.Issues.GroupBy(i => i.IdExecucao).ToDictionary(g => g.Key, g => g.First());

        foreach (var m in marcos.Where(m => NoPeriodo(m.Quando) && m.Alias is not null))
        {
            var c = De(m.Alias!);
            switch (m.Tipo)
            {
                case TipoDeMarcoDaEsteira.IssueTransitou:
                    var numero = m.Issue ?? 0;
                    if (m.De is null) c.Assumidas.Add(numero);
                    switch (m.Para)
                    {
                        case EstadoDaIssueDaEsteira.Entregue:
                            c.Entregues.Add(numero);
                            if (c.EntreguesPorVez.Add(m.IdIssueDaEsteira!.Value) && issues.TryGetValue(m.IdIssueDaEsteira.Value, out var entregue))
                            {
                                c.Revisoes += fatos.RevisoesPorExecucao.GetValueOrDefault(entregue.IdExecucao);
                                c.Correcoes += fatos.CorrecoesPorExecucao.GetValueOrDefault(entregue.IdExecucao);
                            }
                            break;
                        case EstadoDaIssueDaEsteira.AguardandoPessoa:
                            c.Paradas.Add(numero);
                            break;
                        case EstadoDaIssueDaEsteira.Encerrada:
                            c.Encerradas.Add(numero);
                            break;
                        case EstadoDaIssueDaEsteira.EmAndamento when m.De is not null:
                            if (m.Origem == OrigemDaTransicao.Pessoa) c.Retomadas++;
                            else if (m.Origem == OrigemDaTransicao.Esteira)
                                Somar(c, m.De == EstadoDaIssueDaEsteira.Encerrada ? TipoDeRecuperacaoAutomatica.Reabertura
                                    : TipoDeRecuperacaoAutomatica.RetomadaAutomatica);
                            break;
                    }
                    break;
                case TipoDeMarcoDaEsteira.CiVerde:
                    c.PrsVerdes.Add(m.PullRequest ?? 0);
                    break;
            }
        }
        foreach (var e in fatos.Eventos.Where(e => NoPeriodo(e.Quando)))
        {
            if (!daExecucao.TryGetValue(e.IdExecucao, out var issue)) continue;
            var c = De(issue.Alias);
            switch (e.Tipo)
            {
                case TipoDeEventoDeOrquestracao.ArtefatoValidado:
                    switch (Campo(e.Dados, "situacao"))
                    {
                        case "Aprovada": c.Aprovadas++; break;
                        case "Reprovada": c.Reprovadas++; break;
                        case "Indisponivel": c.Indisponiveis++; break;
                    }
                    break;
                // A decisão pela autorização prévia leva a autorização nos dados; a do dono, não.
                case TipoDeEventoDeOrquestracao.SolicitacaoResolvida when Campo(e.Dados, "decisao") is not null &&
                                                                          Campo(e.Dados, "autorizacaoPrevia") is null:
                    c.Decisoes++;
                    break;
                case TipoDeEventoDeOrquestracao.RodadaAdicionalConcedida:
                    Somar(c, TipoDeRecuperacaoAutomatica.RodadaAdicional);
                    break;
                case TipoDeEventoDeOrquestracao.EscritaRetomada:
                    Somar(c, TipoDeRecuperacaoAutomatica.RetomadaDaEscrita);
                    break;
            }
        }
        foreach (var a in fatos.Autorizacoes.Where(a => NoPeriodo(a.Quando)))
        {
            var c = De(a.Alias);
            if (a.Tipo == TipoDeEventoDaAutorizacao.Confirmada && a.Troca) c.Trocas++;
            // A revogação da substituída é a mesma troca; a proposta ainda não decide nada.
            else if (a.Tipo != TipoDeEventoDaAutorizacao.Proposta && !(a.Tipo == TipoDeEventoDaAutorizacao.Revogada && a.Troca)) c.Ajustes++;
        }

        var projetos = porProjeto.Select(p => Dto(p.Key, [p.Value])).ToArray();
        return (projetos, Dto(null, porProjeto.Values.ToArray()));
    }

    private static void Somar(Contagem c, TipoDeRecuperacaoAutomatica tipo) => c.Recuperacoes[tipo] = c.Recuperacoes.GetValueOrDefault(tipo) + 1;

    // As médias por Issue entregue usam a mesma unidade da coluna Entregues (número da Issue, por projeto): a Issue refeita e entregue duas
    // vezes no período é uma entregue, com as revisões e correções das duas vezes.
    private static ProjetoNoRelatorioDto Dto(string? alias, IReadOnlyList<Contagem> partes)
    {
        var entregues = partes.Sum(p => p.Entregues.Count);
        var revisoes = partes.Sum(p => p.Revisoes);
        var correcoes = partes.Sum(p => p.Correcoes);
        return new(alias, partes.Sum(p => p.Assumidas.Count), partes.Sum(p => p.Entregues.Count), partes.Sum(p => p.Paradas.Count),
            partes.Sum(p => p.Encerradas.Count), partes.Sum(p => p.PrsVerdes.Count), revisoes, correcoes,
            entregues == 0 ? null : (double)revisoes / entregues, entregues == 0 ? null : (double)correcoes / entregues,
            new(partes.Sum(p => p.Aprovadas), partes.Sum(p => p.Reprovadas), partes.Sum(p => p.Indisponiveis)),
            Enum.GetValues<TipoDeRecuperacaoAutomatica>().Select(t => new RecuperacaoDoRelatorioDto(t, partes.Sum(p => p.Recuperacoes.GetValueOrDefault(t))))
                .Where(r => r.Quantidade > 0).ToArray(),
            new(partes.Sum(p => p.Decisoes), partes.Sum(p => p.Retomadas), partes.Sum(p => p.Trocas), partes.Sum(p => p.Ajustes)));
    }

    // Só o valor de um campo de primeiro nível: os dados do evento são metadados, e nada além disso é lido.
    private static string? Campo(string? dados, string campo)
    {
        if (string.IsNullOrWhiteSpace(dados)) return null;
        try
        {
            using var json = JsonDocument.Parse(dados);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(campo, out var valor) &&
                valor.ValueKind == JsonValueKind.String ? valor.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
