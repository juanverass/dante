using System.Runtime.ExceptionServices;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Uma etapa de escrita sem repositório na área de trabalho da execução (#414, AD-107). Quem executa já passou pela guarda
// (GuardaDeEscrita com a área pronta, PreparoDaEscritaNaArea); aqui a área é ocupada com exclusividade durante a escrita,
// e uma vigia mede o uso a cada intervalo. A escrita recebe a ocupação: é nela que a sessão e o processo se vinculam.
// Passar do limite de espaço ou de arquivos, ou a medição falhar, cancela a escrita e encerra a etapa como Falhou, com o
// motivo: a vigia começa na hora a parada dos processos vinculados, sem esperar a escrita observar o token. Antes de
// soltar a área, todo processo vinculado é parado. A área nunca é apagada: concluída dentro do limite,
// volta a pronta; falha, cancelamento, limite ou queda a deixam interrompida e preservada, e só o dono libera a
// continuação (IAreasDeTrabalho.ConfirmarContinuacao). A área que não pode ser ocupada encerra a etapa sem processo.
public sealed class EscritaNaAreaDeTrabalho
{
    internal const string MedicaoFalhou = "a medição da área de trabalho falhou; a escrita foi encerrada";
    internal const string DesfechoNaoGravado =
        "o desfecho da área de trabalho não pôde ser gravado; a área ficou interrompida, à espera do dono";

    private readonly IAreasDeTrabalho areas;
    private readonly TimeSpan intervalo;
    private readonly TimeProvider relogio;

    public EscritaNaAreaDeTrabalho(IAreasDeTrabalho areas, TimeSpan intervalo, TimeProvider? relogio = null)
    {
        ArgumentNullException.ThrowIfNull(areas);
        if (intervalo <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(intervalo), "Intervalo da vigia inválido.");
        this.areas = areas;
        this.intervalo = intervalo;
        this.relogio = relogio ?? TimeProvider.System;
    }

    // escrita recebe a ocupação e o token que a vigia cancela no limite; o cancelamento de quem chama continua propagando.
    public async Task<ResultadoDaEtapaDto> ExecutarAsync(AreaDeTrabalhoDaExecucaoDto area,
        Func<OcupacaoDaAreaDeTrabalho, CancellationToken, Task<ResultadoDaEtapaDto>> escrita, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(area);
        ArgumentNullException.ThrowIfNull(escrita);
        OcupacaoDaAreaDeTrabalho ocupacao;
        try
        {
            ocupacao = areas.Ocupar(area);
        }
        catch (InvalidOperationException recusa)
        {
            return new ResultadoDaEtapaDto(EstadoDaEtapa.Falhou, Erro: recusa.Message);
        }
        using var posse = ocupacao;
        using var limite = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var fimDaVigia = new CancellationTokenSource();
        string? excedido = null;
        var vigia = VigiarAsync();
        var concluida = false;
        ResultadoDaEtapaDto? final = null;
        ExceptionDispatchInfo? erro = null;
        var cancelada = false;
        try
        {
            ResultadoDaEtapaDto? resultado = null;
            try
            {
                resultado = await escrita(ocupacao, limite.Token);
            }
            catch (Exception falha)
            {
                // Guardada até a medição do fim: a escrita que lança (encerrada pela vigia ou não) ainda passa pelo limite.
                erro = ExceptionDispatchInfo.Capture(falha);
            }
            await fimDaVigia.CancelAsync();
            await vigia;
            // Nenhum processo continua gravando depois daqui: a medição do fim vale para o conteúdo final, inclusive quando
            // a escrita lançou antes de a vigia medir pela primeira vez.
            await ocupacao.PararVinculadosAsync(CancellationToken.None);
            var motivo = Volatile.Read(ref excedido) ?? Medir(ocupacao);
            if (erro is not null)
            {
                // Com o cancelamento de quem chama, ou dentro do limite, a exceção original segue; acima dele, o motivo
                // do limite é o desfecho.
                if (motivo is not null && !cancellationToken.IsCancellationRequested)
                {
                    final = new ResultadoDaEtapaDto(EstadoDaEtapa.Falhou, Erro: motivo);
                    erro = null;
                }
            }
            else if (motivo is not null) final = new ResultadoDaEtapaDto(EstadoDaEtapa.Falhou, Erro: motivo);
            else if (cancellationToken.IsCancellationRequested)
            {
                // Cancelada por quem chama enquanto os vinculados paravam: a escrita não terminou de fato, e a área fica
                // interrompida, à espera do dono, mesmo se a escrita devolveu concluída.
                cancelada = true;
            }
            else
            {
                concluida = resultado!.EstadoFinal == EstadoDaEtapa.Concluida;
                final = resultado;
            }
        }
        finally
        {
            await fimDaVigia.CancelAsync();
            await vigia;
            // Para os processos vinculados (de novo, se a parada lançou) e só então grava e solta a posse. A gravação
            // que falha já soltou a posse e deixou a área interrompida: o motivo do limite (ou da falha) continua sendo o
            // desfecho, e a escrita concluída vira Falhou, porque a área não voltou a pronta. Sem desfecho (a escrita
            // lançou dentro do limite ou quem chama cancelou), a exceção original segue.
            try
            {
                await ocupacao.LiberarAsync(concluida, CancellationToken.None);
            }
            catch (OcupacaoDaAreaDeTrabalho.DesfechoNaoGravadoException)
            {
                if (final is { EstadoFinal: EstadoDaEtapa.Concluida })
                    final = new ResultadoDaEtapaDto(EstadoDaEtapa.Falhou, Erro: DesfechoNaoGravado);
            }
        }
        erro?.Throw();
        if (cancelada) throw new OperationCanceledException(cancellationToken);
        return final!;

        async Task VigiarAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(intervalo, relogio, fimDaVigia.Token);
                    if (Medir(ocupacao) is not { } motivo) continue;
                    Volatile.Write(ref excedido, motivo);
                    Encerrar();
                    return;
                }
            }
            catch (OperationCanceledException) when (fimDaVigia.IsCancellationRequested)
            {
            }
            catch (Exception) when (!fimDaVigia.IsCancellationRequested)
            {
                // A vigia nunca falha em silêncio: sem ela, a escrita não continua.
                Interlocked.CompareExchange(ref excedido, MedicaoFalhou, null);
                Encerrar();
            }
        }

        // No limite ou sem medida, a vigia não depende de a escrita observar o token: começa logo a parada dos vinculados
        // (a mesma que o fim espera), que recusa novos lançamentos e mata o processo, e só então cancela o token.
        void Encerrar()
        {
            _ = ocupacao.PararVinculadosAsync(CancellationToken.None);
            try { limite.Cancel(); }
            catch (AggregateException) { }
        }
    }

    // A medição que lança também encerra, qualquer que seja a falha (inclusive falta de memória): sem medida, a escrita não
    // continua.
    private static string? Medir(OcupacaoDaAreaDeTrabalho ocupacao)
    {
        try
        {
            return ocupacao.LimiteExcedido();
        }
        catch (Exception)
        {
            return MedicaoFalhou;
        }
    }
}
