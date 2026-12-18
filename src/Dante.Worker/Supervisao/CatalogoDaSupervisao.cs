using Dante.Application.Supervisao;
using Dante.Worker.Execucoes;
using static Dante.Worker.Supervisao.ArgumentosDaSupervisao;

namespace Dante.Worker.Supervisao;

// AD-104: catálogo dos comandos registrados pelos módulos. Valida o pedido e aplica a concorrência pelo tipo do comando.
internal sealed class CatalogoDaSupervisao
{
    internal const string Canal = "cli-local";
    internal const int MaximoDeArgumentos = 8;
    internal const int LimiteDeLeiturasPadrao = 4;

    private readonly IReadOnlyDictionary<string, ComandoDaSupervisao> comandos;
    private readonly IServiceScopeFactory escopos;
    private readonly IdentidadesDoHost identidades;
    private readonly SemaphoreSlim leituras;
    private readonly Lock travaDaFila = new();
    private Task ultimaAlteracao = Task.CompletedTask;

    internal CatalogoDaSupervisao(IEnumerable<IModuloDaSupervisao> modulos, IServiceScopeFactory escopos,
        int limiteDeLeituras = LimiteDeLeiturasPadrao, IdentidadesDoHost? identidades = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limiteDeLeituras, 1);
        var registrados = new Dictionary<string, ComandoDaSupervisao>(StringComparer.Ordinal);
        foreach (var comando in modulos.SelectMany(modulo => modulo.Comandos()))
        {
            if (string.IsNullOrWhiteSpace(comando.Nome) || comando.Nome.Any(char.IsWhiteSpace) ||
                comando.MinimoDeArgumentos < 0 || comando.MaximoDeArgumentos < comando.MinimoDeArgumentos ||
                comando.MaximoDeArgumentos > MaximoDeArgumentos - 1 || !Enum.IsDefined(comando.Tipo))
                throw new InvalidOperationException($"Comando da supervisão mal declarado: '{comando.Nome}'.");
            // Nome repetido impede a partida: dois módulos nunca disputam o mesmo comando em silêncio.
            if (!registrados.TryAdd(comando.Nome, comando))
                throw new InvalidOperationException($"Comando da supervisão registrado mais de uma vez: '{comando.Nome}'.");
        }
        comandos = registrados;
        this.escopos = escopos;
        this.identidades = identidades ?? IdentidadesDoHost.Nenhuma;
        leituras = new SemaphoreSlim(limiteDeLeituras, limiteDeLeituras);
    }

    internal IReadOnlyCollection<ComandoDaSupervisao> Comandos => comandos.Values.ToArray();

    internal async Task<RespostaDaSupervisao> AtenderAsync(uint uid, PedidoDaSupervisao pedido, CancellationToken token)
    {
        if (pedido.Versao != ProtocoloDaSupervisao.Versao ||
            pedido.Argumentos is not { Length: >= 1 and <= MaximoDeArgumentos } args ||
            args.Any(valor => string.IsNullOrWhiteSpace(valor) || valor.Contains('\0')))
            return Recusar("Comando local inválido.", 2);

        var cauda = args[1..];
        if (!comandos.TryGetValue(args[0], out var comando) ||
            cauda.Length < comando.MinimoDeArgumentos || cauda.Length > comando.MaximoDeArgumentos)
            return Recusar("Comando ou argumentos inválidos. Consulte dante supervisionar --help.", 2);

        return comando.Tipo == TipoDeComandoDaSupervisao.Leitura
            ? await LerAsync(() => ExecutarAsync(comando, uid, cauda, token), token)
            : await AlterarEmOrdemAsync(() => ExecutarAsync(comando, uid, cauda, token), token);
    }

    private async Task<RespostaDaSupervisao> ExecutarAsync(ComandoDaSupervisao comando, uint uid, string[] cauda,
        CancellationToken token)
    {
        // Ponto único da identidade (#402, AD-106): o UID veio do kernel (SO_PEERCRED) e já foi conferido pelo socket;
        // aqui vira o dono canônico, com as identidades de outras interfaces ligadas a ele pela configuração do host.
        var dono = identidades.Resolver(Canal, uid);
        await using var escopo = escopos.CreateAsyncScope();
        return await comando.Executar(new(comando.Nome, cauda, uid, dono, escopo.ServiceProvider), token);
    }

    private async Task<RespostaDaSupervisao> LerAsync(Func<Task<RespostaDaSupervisao>> leitura, CancellationToken token)
    {
        await leituras.WaitAsync(token);
        try { return await leitura(); }
        finally { leituras.Release(); }
    }

    // Fila FIFO: cada alteração espera a anterior terminar. Quem desiste na espera só passa a vez quando a anterior acabar,
    // para que a seguinte nunca rode junto com uma alteração ainda em curso.
    private async Task<RespostaDaSupervisao> AlterarEmOrdemAsync(Func<Task<RespostaDaSupervisao>> alteracao,
        CancellationToken token)
    {
        var vez = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task anterior;
        lock (travaDaFila)
        {
            anterior = ultimaAlteracao;
            ultimaAlteracao = vez.Task;
        }
        try
        {
            await anterior.WaitAsync(token);
        }
        catch
        {
            _ = anterior.ContinueWith(_ => vez.TrySetResult(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
        try { return await alteracao(); }
        finally { vez.TrySetResult(); }
    }
}
