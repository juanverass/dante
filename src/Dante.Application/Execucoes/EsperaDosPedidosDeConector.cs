using System.Globalization;
using System.Text.Json;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// O desfecho de uma chamada de conector com efeito volta à demanda numa etapa nova (#426, AD-125), no arranjo das delegações
// (CicloDaDelegacao): o agente não espera com a sessão aberta. Só conta a tentativa de uma demanda (execução raiz Tarefa ligada a
// uma demanda) e só os pedidos conector.executar gravados pela etapa dela. Fonte de verdade: o ledger.
// * A etapa que conclui com pedido dela ainda aberto (pendente, aprovado ou em execução) leva a execução a AguardandoAprovacao;
//   com todos já terminais, a execução é retomada na hora.
// * Um pedido que termina (executado, falho, incerto, recusado, expirado ou cancelado) retoma a execução que espera, quando não
//   resta pedido aberto daquela etapa: etapa nova de leitura, execução Pendente e trabalho com chave determinística (retomar duas
//   vezes não cria duas etapas nem dois trabalhos). A etapa nova recebe os desfechos (ExecucaoDeDemandasAppService.ObterPedidoAsync).
// Sempre com a execução travada (TravarComAncestraisAsync), na transação de quem chama, e com o estado de agora: quem chama pode ter
// lido a execução, a etapa ou os pedidos antes (o gateway lê a execução ao remontar), e a retomada relê tudo sob a trava.
// A retomada é durável: além do gancho logo depois de cada desfecho gravado, a manutenção das aprovações varre as tentativas que
// esperam (RetomarProntasAsync). Uma queda entre o desfecho e a retomada, ou uma falha capturada nela, só atrasa a etapa nova até a
// próxima varredura; nunca repete o efeito (o pedido já é terminal) nem cria duas etapas (trava, estado e chave determinística).
internal static class EsperaDosPedidosDeConector
{
    internal sealed record Servicos(
        IAprovacaoDeAcaoRepository Aprovacoes,
        IExecucaoRepository Execucoes,
        IEtapaDaExecucaoRepository Etapas,
        IEventoDeOrquestracaoRepository Eventos,
        IFilaDeTrabalho Fila,
        // Releitura sob a trava do que o escopo já rastreava; sem ela, as leituras são as do repositório.
        IUnitOfWorkDaOrquestracao? Unidade = null);

    // Quantas tentativas em espera cada varredura confere.
    public const int LimiteDaVarredura = 100;

    public const string MotivoDaEspera =
        "Aguardando o desfecho de pedido de ação em conector externo; a demanda continua numa etapa nova.";

    public static string ChaveDaRetomada(Execucao execucao, EtapaDaExecucao etapaDosPedidos) =>
        $"retomar-pedidos:{execucao.Id:N}:{etapaDosPedidos.Numero.ToString(CultureInfo.InvariantCulture)}";

    // A tentativa de uma demanda: só ela recebe a ferramenta que pede (o Worker fixa a etapa na sessão da demanda).
    internal static bool Conta(Execucao execucao) =>
        execucao is { Tipo: TipoDeExecucao.Tarefa, Raiz: true, IdDemanda: not null };

    // Execução com a etapa recém-concluída e travada. Falso: a etapa não pediu nada e quem chama segue a conclusão comum. Quem
    // chama registra a transição da execução.
    public static async Task<bool> AoConcluirEtapaAsync(Servicos s, Execucao execucao, EtapaDaExecucao etapa, DateTimeOffset agora,
        CancellationToken cancellationToken)
    {
        if (!Conta(execucao)) return false;
        var daEtapa = DaEtapa(await s.Aprovacoes.ListarDaExecucaoAsync(execucao.Id, cancellationToken), etapa.Id);
        if (daEtapa.Count == 0) return false;
        if (daEtapa.Any(p => !p.Terminal))
        {
            execucao.AguardarAprovacao(MotivoDaEspera);
            return true;
        }
        await RetomarAsync(s, execucao, etapa, daEtapa.Count, agora, cancellationToken, registrarTransicao: false);
        return true;
    }

    // Um pedido conector.executar acabou de ficar terminal (gravado). A execução que espera é retomada se nenhum pedido da etapa
    // continua aberto. Idempotente: só sai de AguardandoAprovacao uma vez, com a execução travada.
    public static async Task<bool> RetomarSeProntaAsync(Servicos s, Guid idExecucao, DateTimeOffset agora,
        CancellationToken cancellationToken)
    {
        var execucao = await s.Execucoes.TravarComAncestraisAsync(idExecucao, cancellationToken);
        if (execucao is null) return false;
        // A trava relê a execução (ObterParaAtualizarAsync); etapas e pedidos mudam só com ela travada (a conclusão da etapa) ou já foram gravados antes
        // desta transação (o desfecho), então relidos agora mostram o estado atual.
        var etapas = await s.Etapas.ListarDaExecucaoAsync(execucao.Id, cancellationToken);
        var aprovacoes = await s.Aprovacoes.ListarDaExecucaoAsync(execucao.Id, cancellationToken);
        if (s.Unidade is { } unidade) await unidade.RecarregarAsync([.. etapas, .. aprovacoes], cancellationToken);
        if (execucao.Estado != EstadoDaExecucao.AguardandoAprovacao || !Conta(execucao)) return false;
        var ultima = etapas.MaxBy(e => e.Numero);
        if (ultima is not { Estado: EstadoDaEtapa.Concluida }) return false;
        var daEtapa = DaEtapa(aprovacoes, ultima.Id);
        if (daEtapa.Count == 0 || daEtapa.Any(p => !p.Terminal)) return false;
        await RetomarAsync(s, execucao, ultima, daEtapa.Count, agora, cancellationToken);
        return true;
    }

    // Cada execução numa transação própria, depois do desfecho já gravado. Falha (conflito com outra retomada, ledger fora do ar)
    // descarta o que a retomada preparou, para a próxima gravação do escopo não levar; a varredura retoma depois. Devolve quantas
    // foram retomadas aqui.
    public static async Task<int> RetomarEmTransacoesAsync(Servicos s, IUnitOfWorkDaOrquestracao unidade, IEnumerable<Guid> idsExecucao,
        TimeProvider relogio, CancellationToken cancellationToken)
    {
        var retomadas = 0;
        foreach (var id in idsExecucao.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var retomou = false;
                await s.Fila.ExecutarEmTransacaoAsync(async token =>
                {
                    retomou = await RetomarSeProntaAsync(s, id, relogio.GetUtcNow(), token);
                    if (retomou) await unidade.SalvarAlteracoesAsync(token);
                }, cancellationToken);
                if (retomou) retomadas++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                unidade.DescartarAlteracoesPendentes();
            }
        }
        return retomadas;
    }

    // A varredura durável: as tentativas que esperam pedidos de conector, retomadas se nenhum pedido da etapa continua aberto. O
    // repositório só devolve as sem pedido aberto, e cada página exclui as já conferidas nesta rodada: a varredura avança até a
    // última espera pronta, sem depender de as mais antigas terminarem. Uma espera conferida e não retomada (a etapa ainda não
    // concluiu, por exemplo) não volta nesta rodada; a próxima rodada confere de novo.
    public static async Task<int> RetomarProntasAsync(Servicos s, IUnitOfWorkDaOrquestracao unidade, TimeProvider relogio,
        CancellationToken cancellationToken)
    {
        var conferidas = new HashSet<Guid>();
        var retomadas = 0;
        while (true)
        {
            var pagina = (await s.Execucoes.ListarAguardandoAprovacaoAsync(MotivoDaEspera, conferidas, LimiteDaVarredura,
                cancellationToken)).Where(conferidas.Add).ToArray();
            if (pagina.Length == 0) return retomadas;
            retomadas += await RetomarEmTransacoesAsync(s, unidade, pagina, relogio, cancellationToken);
        }
    }

    private static List<AprovacaoDeAcao> DaEtapa(IEnumerable<AprovacaoDeAcao> aprovacoes, Guid idEtapa) =>
        aprovacoes.Where(a => a.IdEtapa == idEtapa && a.Acao == CatalogoDeAcoes.ExecutarConector.Nome).ToList();

    private static async Task RetomarAsync(Servicos s, Execucao execucao, EtapaDaExecucao etapaDosPedidos, int pedidos,
        DateTimeOffset agora, CancellationToken cancellationToken, bool registrarTransicao = true)
    {
        var numero = (await s.Etapas.ListarDaExecucaoAsync(execucao.Id, cancellationToken)).Max(e => e.Numero) + 1;
        var antes = execucao.Estado;
        if (antes == EstadoDaExecucao.AguardandoAprovacao) execucao.Retomar();
        else execucao.Reprogramar();
        // Leitura, como a etapa que pediu: a retomada entrega os desfechos ao agente, nunca escreve.
        var retomada = new EtapaDaExecucao(execucao, numero, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica,
            agora, etapaDosPedidos.Agente, etapaDosPedidos.Modelo, etapaDosPedidos.Esforco);
        await s.Etapas.AdicionarAsync(retomada, cancellationToken);
        if (registrarTransicao)
            await s.Eventos.AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao, TipoDeEventoDeOrquestracao.ExecucaoTransitou,
                JsonSerializer.Serialize(new Dictionary<string, string?>
                {
                    ["de"] = antes.ToString(),
                    ["para"] = execucao.Estado.ToString()
                }), agora), cancellationToken);
        await s.Eventos.AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao, TipoDeEventoDeOrquestracao.SolicitacaoResolvida,
            JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["acao"] = CatalogoDeAcoes.ExecutarConector.Nome,
                ["etapaDosPedidos"] = etapaDosPedidos.Numero.ToString(CultureInfo.InvariantCulture),
                ["etapa"] = numero.ToString(CultureInfo.InvariantCulture),
                ["pedidos"] = pedidos.ToString(CultureInfo.InvariantCulture)
            }), agora, retomada), cancellationToken);
        await s.Fila.EnfileirarAsync(TrabalhoDaFila.AvancarExecucao(execucao, retomada, ChaveDaRetomada(execucao, etapaDosPedidos),
            agora), cancellationToken);
    }
}
