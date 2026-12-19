using Dante.Application.Execucoes;

namespace Dante.WebApi.EventosWeb;

public sealed class EventosWebIndisponiveisException() : Exception("Eventos da web indisponíveis.");

public enum SituacaoDaLeituraWeb
{
    // Eventos depois do cursor do cliente (talvez nenhum) e o cursor seguinte.
    Ok,
    // O cursor do cliente é anterior ao histórico guardado (ou não é deste ledger): o cliente recarrega o estado.
    Recarregar,
    // O leitor do banco falhou: a conexão é recusada e fecha.
    Indisponivel
}

// Uma partida do leitor do banco. Cada conexão fica presa à partida que encontrou ao entrar: se ela falhar, a conexão
// recebe "indisponivel" mesmo que outra conexão já tenha dado uma partida nova, que ainda não provou que o banco voltou.
public sealed class PartidaDoLeitorWeb
{
    internal bool Falhou;
}

// Uma leitura do histórico para um cliente. Avanco completa quando o leitor do banco publicar algo depois desta leitura.
public sealed record LeituraDeEventosWeb(SituacaoDaLeituraWeb Situacao, IReadOnlyList<EventoAoVivoDto> Eventos, long Cursor,
    Task Avanco);

// Leitor único do banco por processo para os eventos da web (#418, AD-138). Reutiliza o leitor da Application (#410,
// AD-135), que já entrega na ordem global, atravessa lacuna só com prova e devolve só os eventos do dono; aqui ele roda uma
// vez por processo, com o dono da web, e o resultado fica num histórico limitado do qual cada conexão lê a partir do próprio
// cursor. Nenhuma conexão tem fila própria: um cliente lento só fica para trás no mesmo histórico e, se o mais antigo
// guardado passar do cursor dele, recebe "recarregar" em vez de uma lacuna silenciosa.
//
// O leitor só roda enquanto há conexão. Ao parar (sem conexões ou por falha), guarda o cursor e o histórico: a próxima
// conexão retoma do mesmo ponto, sem perder o que foi gravado no meio-tempo. Falha do banco fecha todas as conexões com uma
// recusa; não há alternativa silenciosa.
public sealed class DistribuidorDeEventosWeb(
    IServiceScopeFactory escopos,
    DonoDaWeb dono,
    OpcoesDosEventosWeb opcoes,
    ILogger<DistribuidorDeEventosWeb> logger) : IAsyncDisposable
{
    private readonly Lock trava = new();
    private readonly Queue<EventoAoVivoDto> historico = new();
    private readonly Dictionary<string, int> conexoes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource parada = new();
    private TaskCompletionSource avanco = Novo();
    private TaskCompletionSource pronto = Novo();
    private Task? leitura;
    private PartidaDoLeitorWeb? partida;
    // O histórico cobre (inicio, cursor]; os dois valem -1 antes da primeira partida.
    private long inicio = -1;
    private long cursor = -1;

    public int EventosGuardados
    {
        get
        {
            lock (trava) return historico.Count;
        }
    }

    // Verdadeiro enquanto o leitor do banco está rodando.
    public bool Lendo
    {
        get
        {
            lock (trava) return leitura is not null;
        }
    }

    public long Cursor
    {
        get
        {
            lock (trava) return cursor;
        }
    }

    // Reserva uma vaga de conexão da sessão; falso acima do limite.
    public bool Reservar(string sessao)
    {
        lock (trava)
        {
            var abertas = conexoes.GetValueOrDefault(sessao);
            if (abertas >= opcoes.ConexoesPorSessao) return false;
            conexoes[sessao] = abertas + 1;
            return true;
        }
    }

    public void Liberar(string sessao)
    {
        lock (trava)
        {
            if (!conexoes.TryGetValue(sessao, out var abertas)) return;
            if (abertas <= 1) conexoes.Remove(sessao);
            else conexoes[sessao] = abertas - 1;
        }
    }

    // Garante o leitor rodando e espera a primeira leitura dele; devolve a partida à qual a conexão fica presa. Falha (sem
    // dono, sem banco, sem prova do ponto de partida) lança EventosWebIndisponiveisException. Quem chama já reservou a vaga:
    // o leitor não para enquanto ela existir. Uma partida nova nunca apaga a falha da anterior: as conexões da anterior
    // continuam recebendo "indisponivel".
    public Task<PartidaDoLeitorWeb> IniciarAsync(CancellationToken cancellationToken)
    {
        if (dono.Proprietario is null) throw new EventosWebIndisponiveisException();
        Task espera;
        PartidaDoLeitorWeb atual;
        lock (trava)
        {
            if (parada.IsCancellationRequested) throw new EventosWebIndisponiveisException();
            if (leitura is null)
            {
                partida = new PartidaDoLeitorWeb();
                pronto = Novo();
                var (sinal, nova) = (pronto, partida);
                leitura = Task.Run(() => LerAsync(dono.Proprietario, nova, sinal, parada.Token), CancellationToken.None);
            }
            espera = pronto.Task;
            atual = partida!;
        }
        return Aguardar(espera, atual, cancellationToken);

        static async Task<PartidaDoLeitorWeb> Aguardar(Task espera, PartidaDoLeitorWeb atual, CancellationToken token)
        {
            await espera.WaitAsync(token);
            return atual;
        }
    }

    // Até maximo eventos do dono depois de depoisDe, do histórico guardado, e o cursor seguinte.
    public LeituraDeEventosWeb Ler(PartidaDoLeitorWeb partidaDaConexao, long depoisDe, int maximo)
    {
        ArgumentNullException.ThrowIfNull(partidaDaConexao);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximo, 1);
        lock (trava)
        {
            if (partidaDaConexao.Falhou) return new(SituacaoDaLeituraWeb.Indisponivel, [], depoisDe, avanco.Task);
            // Antes do mais antigo guardado, ou adiante do que este leitor já viu: não há como garantir a continuidade.
            if (cursor < 0 || depoisDe < inicio || depoisDe > cursor)
                return new(SituacaoDaLeituraWeb.Recarregar, [], depoisDe, avanco.Task);
            var eventos = historico.Where(e => e.Sequencia > depoisDe).Take(maximo).ToArray();
            var seguinte = eventos.Length == maximo ? eventos[^1].Sequencia : cursor;
            return new(SituacaoDaLeituraWeb.Ok, eventos, seguinte, avanco.Task);
        }
    }

    private async Task LerAsync(ProprietarioDaExecucao proprietario, PartidaDoLeitorWeb esta, TaskCompletionSource sinal,
        CancellationToken token)
    {
        try
        {
            long atual;
            lock (trava) atual = cursor;
            if (atual < 0)
            {
                var ponto = await NoEscopoAsync(s => s.InicioAsync(token));
                lock (trava) inicio = cursor = atual = ponto.Sequencia;
            }
            while (true)
            {
                var lote = await NoEscopoAsync(s => s.LerAsync(proprietario, new CursorDeEventos(atual), token));
                lock (trava)
                {
                    Publicar(lote);
                    atual = cursor;
                }
                sinal.TrySetResult();
                // Conferido depois de cada lote, inclusive numa sequência de lotes cheios: sem conexões, o leitor para
                // (o cursor e o histórico ficam para a próxima).
                if (Parar(token)) return;
                if (lote.HaMais) continue;
                await Task.Delay(opcoes.Intervalo, token);
                if (Parar(token)) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Falhar(esta);
            sinal.TrySetException(new EventosWebIndisponiveisException());
        }
        catch (Exception erro)
        {
            // Exceptions do provider podem conter dados de conexão: só o tipo vai para o log.
            logger.LogWarning("Eventos da web indisponíveis ({Tipo}); conexões abertas recusadas.", erro.GetType().Name);
            Falhar(esta);
            sinal.TrySetException(new EventosWebIndisponiveisException());
        }
    }

    private bool Parar(CancellationToken token)
    {
        lock (trava)
        {
            if (conexoes.Count > 0 && !token.IsCancellationRequested) return false;
            leitura = null;
            return true;
        }
    }

    // A partida falhou: as conexões presas a ela recebem "indisponivel", independentemente de partidas novas.
    private void Falhar(PartidaDoLeitorWeb esta)
    {
        lock (trava)
        {
            esta.Falhou = true;
            leitura = null;
            Avancar();
        }
    }

    // Sob a trava. Guarda os eventos do lote, descarta os mais antigos acima da capacidade e acorda as conexões.
    private void Publicar(LoteDeEventosAoVivoDto lote)
    {
        foreach (var evento in lote.Eventos)
        {
            historico.Enqueue(evento);
            while (historico.Count > opcoes.CapacidadeDoHistorico) inicio = historico.Dequeue().Sequencia;
        }
        if (lote.Cursor.Sequencia == cursor && lote.Eventos.Count == 0) return;
        cursor = lote.Cursor.Sequencia;
        Avancar();
    }

    private void Avancar() => Interlocked.Exchange(ref avanco, Novo()).TrySetResult();

    private async Task<T> NoEscopoAsync<T>(Func<IEventosAoVivoAppService, Task<T>> acao)
    {
        await using var escopo = escopos.CreateAsyncScope();
        return await acao(escopo.ServiceProvider.GetRequiredService<IEventosAoVivoAppService>());
    }

    private static TaskCompletionSource Novo() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        Task? rodando;
        lock (trava)
        {
            if (parada.IsCancellationRequested) return;
            parada.Cancel();
            rodando = leitura;
            Avancar();
        }
        if (rodando is not null)
            try
            {
                await rodando;
            }
            catch (Exception)
            {
                // Já tratado no próprio laço.
            }
        parada.Dispose();
    }
}
