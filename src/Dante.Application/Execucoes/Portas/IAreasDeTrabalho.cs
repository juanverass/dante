namespace Dante.Application.Execucoes;

// Áreas de trabalho das execuções sem repositório (#414, AD-107). A implementação do host guarda o estado no disco, fora do
// que o sandbox monta: sem banco e sem migration. Toda falta (raiz não configurada, caminho proibido, entrada inexistente,
// em uso ou interrompida) recusa com o motivo, sem alternativa.
public interface IAreasDeTrabalho
{
    // Cria a área da execução na primeira vez, ou a reabre como está. Entradas: execuções anteriores cuja área entra só
    // leitura; cada uma precisa existir, estar pronta e livre, e nunca é a própria execução.
    AreaDeTrabalhoDaExecucaoDto Preparar(Guid idExecucao, IReadOnlyList<Guid> entradas);

    // Segura a área com exclusividade e a marca em uso; cada entrada fica segura só para leitura pela ocupação inteira, o
    // que impede outra escrita nela até a ocupação terminar. Só a área pronta, dentro do limite, é ocupada.
    OcupacaoDaAreaDeTrabalho Ocupar(AreaDeTrabalhoDaExecucaoDto area);

    // Libera a continuação de uma escrita interrompida. Quem confere o dono é o caso de uso; aqui só a transição.
    bool ConfirmarContinuacao(Guid idExecucao);
}

// Posse exclusiva da área durante uma escrita. Todo processo lançado nela é vinculado à ocupação (pelo próprio
// lançamento, LancamentoNaArea.Vincular) e parado antes de a posse ser solta: ninguém escreve na área, nem lê as
// entradas, depois de liberada. O
// encerramento é um só: quem chama PararVinculadosAsync, LiberarAsync ou Dispose durante uma parada em curso espera a
// mesma parada, e a posse só é solta uma vez, depois dela. Se a parada falhar, a posse fica presa até o fim do Worker
// (falha fechada): a ocupação fica referenciada pelo processo, e as travas não são soltas nem pelo coletor de lixo.
// Descartada sem Liberar, a área fica em uso no disco e a próxima preparação a vê interrompida: o mesmo que acontece
// quando o Worker cai no meio.
public abstract class OcupacaoDaAreaDeTrabalho : IDisposable
{
    // Ocupações cuja parada falhou: referência forte até o processo do Worker terminar, para nenhuma trava ser finalizada.
    private static readonly List<OcupacaoDaAreaDeTrabalho> Presas = [];

    private const string MensagemDePresa =
        "Um processo da área de trabalho não pôde ser parado; a área continua presa até o fim do Worker.";

    private readonly object gate = new();
    private readonly List<Func<CancellationToken, Task>> paradas = [];
    private int lancamentos;
    private TaskCompletionSource? semLancamentos;
    private Task? encerramento;
    private bool liberada;
    private bool presa;

    protected OcupacaoDaAreaDeTrabalho(AreaDeTrabalhoDaExecucaoDto area)
    {
        ArgumentNullException.ThrowIfNull(area);
        ArgumentNullException.ThrowIfNull(area.Entradas);
        // Cópia própria e somente leitura das entradas: a coleção de quem pediu pode mudar depois sem mudar a ocupação.
        Area = area with { Entradas = Array.AsReadOnly(area.Entradas.ToArray()) };
    }

    // A área como foi ocupada: caminho e entradas que o sandbox pode montar enquanto a ocupação estiver ativa, fixados
    // na ocupação (uma cópia imutável, nunca a coleção recebida).
    public AreaDeTrabalhoDaExecucaoDto Area { get; }

    // Ativa: a posse continua e nenhum encerramento começou. Só uma ocupação ativa abre sessão ou lança processo.
    public bool Ativa
    {
        get { lock (gate) return encerramento is null; }
    }

    // Presa: uma parada falhou e a posse nunca é solta neste processo.
    public bool Presa
    {
        get { lock (gate) return presa; }
    }

    // Motivo, quando a área passa do limite de espaço ou de arquivos agora; nulo dentro do limite. A medição que falha
    // também devolve motivo: o que não se mede não cabe no limite.
    public abstract string? LimiteExcedido();

    // Um lançamento em curso: o encerramento espera que ele termine antes de parar os vinculados. O processo lançado é
    // vinculado pelo próprio lançamento (LancamentoNaArea.Vincular), que nunca recusa enquanto ele não terminou, mesmo com
    // o encerramento já começado: a parada dele fica com o encerramento, que comunica a falha e prende a posse. Nenhum
    // processo lançado durante o encerramento é parado por fora dele.
    public LancamentoNaArea IniciarLancamento()
    {
        lock (gate)
        {
            if (encerramento is not null)
                throw new InvalidOperationException("A ocupação da área de trabalho terminou; nada foi lançado.");
            lancamentos++;
            return new LancamentoNaArea(this);
        }
    }

    // Vincula a parada de um processo (ou sessão) à ocupação. Falso: o encerramento já começou e quem chamou para o processo.
    public bool Vincular(Func<CancellationToken, Task> parar)
    {
        ArgumentNullException.ThrowIfNull(parar);
        lock (gate)
        {
            if (encerramento is not null) return false;
            paradas.Add(parar);
            return true;
        }
    }

    // Encerra a ocupação para novos lançamentos, espera os que estão em curso e para todos os vinculados, na ordem inversa.
    // Uma única parada por ocupação: quem chega durante ela espera a mesma, e quem chega depois recebe o mesmo desfecho.
    // O token só limita a espera de quem chama; a parada em si continua até o fim. Falha de qualquer parada prende a posse:
    // a área nunca é liberada com um processo talvez vivo nela.
    public Task PararVinculadosAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource? minha = null;
        Task espera;
        lock (gate)
        {
            if (encerramento is null)
            {
                minha = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                encerramento = minha.Task;
            }
            espera = encerramento;
        }
        if (minha is not null) _ = EncerrarAsync(minha);
        return espera.WaitAsync(cancellationToken);
    }

    // Para os vinculados e então grava o desfecho e solta a posse, uma vez só. Concluída: a área volta a pronta. Senão
    // fica interrompida e preservada, à espera do dono. Com a parada bem-sucedida, a posse é solta mesmo se a gravação
    // falhar (disco cheio, estado ilegível): o estado no disco continua em uso, que a próxima preparação vê interrompida,
    // e a falha chega a quem chamou como DesfechoNaoGravadoException, depois de soltar.
    public async Task LiberarAsync(bool concluida, CancellationToken cancellationToken = default)
    {
        await PararVinculadosAsync(cancellationToken);
        lock (gate)
        {
            if (presa || liberada) return;
            liberada = true;
        }
        Exception? falha = null;
        try
        {
            Gravar(concluida);
        }
        catch (Exception erro)
        {
            falha = erro;
        }
        finally
        {
            Soltar();
        }
        if (falha is not null) throw new DesfechoNaoGravadoException(falha);
    }

    public void Dispose()
    {
        try { PararVinculadosAsync().GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { }
        lock (gate)
        {
            if (presa || liberada) return;
            liberada = true;
        }
        Soltar();
        GC.SuppressFinalize(this);
    }

    // Grava o desfecho sem soltar a posse.
    protected abstract void Gravar(bool concluida);

    // Solta a posse sem mudar o estado gravado.
    protected abstract void Soltar();

    private async Task EncerrarAsync(TaskCompletionSource fim)
    {
        Task? espera;
        lock (gate)
            espera = lancamentos > 0 ? (semLancamentos ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task : null;
        if (espera is not null) await espera;
        Func<CancellationToken, Task>[] pendentes;
        lock (gate) pendentes = paradas.AsEnumerable().Reverse().ToArray();
        List<Exception>? falhas = null;
        foreach (var parar in pendentes)
        {
            try { await parar(CancellationToken.None); }
            catch (Exception falha) { (falhas ??= []).Add(falha); }
        }
        if (falhas is null)
        {
            fim.TrySetResult();
            return;
        }
        lock (gate) presa = true;
        lock (Presas) Presas.Add(this);
        fim.TrySetException(new InvalidOperationException(MensagemDePresa, new AggregateException(falhas)));
    }

    private void Terminar()
    {
        TaskCompletionSource? liberar = null;
        lock (gate)
        {
            if (--lancamentos == 0) (liberar, semLancamentos) = (semLancamentos, null);
        }
        liberar?.TrySetResult();
    }

    // Vincula a parada de um processo deste lançamento, ainda em curso: o encerramento só lê os vinculados depois de todos os
    // lançamentos terminarem, então a parada aceita aqui sempre roda dentro dele.
    private void VincularNoLancamento(LancamentoNaArea lancamento, Func<CancellationToken, Task> parar)
    {
        ArgumentNullException.ThrowIfNull(parar);
        lock (gate)
        {
            if (lancamento.Terminado)
                throw new InvalidOperationException("O lançamento na área de trabalho já terminou; nada foi vinculado.");
            paradas.Add(parar);
        }
    }

    // A parada terminou e a posse foi solta, mas o desfecho não foi gravado: a área fica interrompida e preservada.
    public sealed class DesfechoNaoGravadoException(Exception causa) : InvalidOperationException(
        "O desfecho da área de trabalho não pôde ser gravado; a área fica interrompida e preservada, à espera do dono.", causa);

    public sealed class LancamentoNaArea : IDisposable
    {
        private readonly OcupacaoDaAreaDeTrabalho ocupacao;
        private int terminado;

        internal LancamentoNaArea(OcupacaoDaAreaDeTrabalho ocupacao) => this.ocupacao = ocupacao;

        internal bool Terminado => Volatile.Read(ref terminado) != 0;

        // Vincula o processo lançado. Aceito sempre enquanto o lançamento não terminou; depois, recusa com exceção.
        public void Vincular(Func<CancellationToken, Task> parar) => ocupacao.VincularNoLancamento(this, parar);

        public void Dispose()
        {
            // Sob o gate da ocupação: um Vincular concorrente ou entra antes de o encerramento ler os vinculados, ou recusa.
            lock (ocupacao.gate)
            {
                if (terminado != 0) return;
                terminado = 1;
            }
            ocupacao.Terminar();
        }
    }
}
