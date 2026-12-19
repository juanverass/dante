using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Banco;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Tests;

// #410 (AD-135): leitor ao vivo contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES). A sequência é reservada na
// transação do INSERT, sob a trava das reservas: a leitura para na que falta enquanto a transação vive, entrega quando ela
// confirma (por mais tarde que seja), atravessa a falta só depois de um rollback de verdade, e o início espera a prova.
[Collection("AdministracaoConsole")]
public sealed class EventosAoVivoPostgreSqlTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task ConfirmacaoTardiaNaoSePerdeRollbackEAtravessadoEOInicioEsperaAProva()
    {
        await using var banco = await Banco.CriarAsync(migrar: false);
        await using (var contexto = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(banco.ConnectionString)))
            await contexto.Database.MigrateAsync();
        using var provider = LedgerDeExecucoesPostgreSqlTests.Provider(banco.ConnectionString);
        var dono = new ProprietarioDaExecucao("telegram", 1001);
        var minha = ExecucoesDominioTests.Nova(await NumeroAsync(provider));
        var alheia = new Execucao(await NumeroAsync(provider), TipoDeExecucao.Avulsa, "telegram", 2002, "{}", null, Agora);
        await using (var escopo = provider.CreateAsyncScope())
        {
            await escopo.ServiceProvider.GetRequiredService<IExecucaoRepository>().AdicionarAsync(minha);
            await escopo.ServiceProvider.GetRequiredService<IExecucaoRepository>().AdicionarAsync(alheia);
            await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        }
        var inicio = await LerAsync(provider, s => s.InicioAsync());

        // A grava e segura a transação aberta; B reserva depois e confirma antes.
        await using var lenta = provider.CreateAsyncScope();
        var transacaoLenta = await GravarSemConfirmarAsync(lenta, EventoDeOrquestracao.DaExecucao(minha,
            TipoDeEventoDeOrquestracao.ExecucaoTransitou, "{\"de\":\"Pendente\",\"para\":\"EmExecucao\"}", Agora));
        await GravarAsync(provider,
            EventoDeOrquestracao.DaExecucao(alheia, TipoDeEventoDeOrquestracao.ExecucaoTransitou, null, Agora),
            EventoDeOrquestracao.DaExecucao(minha, TipoDeEventoDeOrquestracao.ExecucaoCriada, null, Agora));

        var segurado = await LerAsync(provider, s => s.LerAsync(dono, inicio));
        Assert.Empty(segurado.Eventos);
        Assert.Equal(inicio, segurado.Cursor);
        // Quem conecta agora sem cursor não começa acima da reserva aberta: espera a prova.
        var inicioDuranteALacuna = LerAsync(provider, s => s.InicioAsync());
        await Task.Delay(500);
        Assert.False(inicioDuranteALacuna.IsCompleted);
        // Reconectar com o cursor durante a lacuna também não pula nada.
        Assert.Empty((await LerAsync(provider, s => s.LerAsync(dono, new CursorDeEventos(segurado.Cursor.Sequencia)))).Eventos);

        await transacaoLenta.CommitAsync();
        var lote = await LerAsync(provider, s => s.LerAsync(dono, segurado.Cursor));
        Assert.Equal([(TipoDeEventoDeOrquestracao.ExecucaoTransitou, minha.Codigo), (TipoDeEventoDeOrquestracao.ExecucaoCriada, minha.Codigo)],
            lote.Eventos.Select(e => (e.Tipo, e.Execucao)));
        Assert.Equal(("Pendente", "EmExecucao"), (lote.Eventos[0].De, lote.Eventos[0].Para));
        Assert.Equal(inicio.Sequencia + 3, lote.Cursor.Sequencia);
        Assert.Equal(lote.Cursor, await inicioDuranteALacuna.WaitAsync(TimeSpan.FromSeconds(10)));

        // Rollback de verdade: a sequência reservada nunca vai existir, e só depois dele o cursor passa dela.
        await using (var desfeita = provider.CreateAsyncScope())
        {
            var transacao = await GravarSemConfirmarAsync(desfeita,
                EventoDeOrquestracao.DaExecucao(minha, TipoDeEventoDeOrquestracao.ExecucaoTransitou, null, Agora));
            await GravarAsync(provider, EventoDeOrquestracao.DaExecucao(minha, TipoDeEventoDeOrquestracao.CancelamentoSolicitado,
                "{\"motivo\":\"parar\"}", Agora));
            Assert.Empty((await LerAsync(provider, s => s.LerAsync(dono, lote.Cursor))).Eventos);
            await transacao.RollbackAsync();
        }
        var depois = await LerAsync(provider, s => s.LerAsync(dono, lote.Cursor));
        Assert.Equal([(TipoDeEventoDeOrquestracao.CancelamentoSolicitado, "parar")], depois.Eventos.Select(e => (e.Tipo, e.Motivo)));
        Assert.Equal(lote.Cursor.Sequencia + 2, depois.Cursor.Sequencia);
        Assert.Empty((await LerAsync(provider, s => s.LerAsync(dono, new CursorDeEventos(depois.Cursor.Sequencia)))).Eventos);
        Assert.Equal(depois.Cursor, await LerAsync(provider, s => s.InicioAsync()));
    }

    // Grava pela unidade de trabalho dentro de uma transação aberta e a devolve sem confirmar.
    private static async Task<IDbContextTransaction> GravarSemConfirmarAsync(AsyncServiceScope escopo, EventoDeOrquestracao evento)
    {
        var transacao = await escopo.ServiceProvider.GetRequiredService<OrquestracaoDbContext>().Database.BeginTransactionAsync();
        await escopo.ServiceProvider.GetRequiredService<IEventoDeOrquestracaoRepository>().AdicionarAsync(evento);
        await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
        return transacao;
    }

    private static async Task GravarAsync(IServiceProvider provider, params EventoDeOrquestracao[] eventos)
    {
        await using var escopo = provider.CreateAsyncScope();
        foreach (var evento in eventos)
            await escopo.ServiceProvider.GetRequiredService<IEventoDeOrquestracaoRepository>().AdicionarAsync(evento);
        await escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaOrquestracao>().SalvarAlteracoesAsync();
    }

    private static async Task<long> NumeroAsync(IServiceProvider provider)
    {
        await using var escopo = provider.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<ILedgerDeExecucoesAppService>().ReservarNumeroDeExecucaoAsync();
    }

    private static async Task<T> LerAsync<T>(IServiceProvider provider, Func<IEventosAoVivoAppService, Task<T>> leitura)
    {
        await using var escopo = provider.CreateAsyncScope();
        return await leitura(escopo.ServiceProvider.GetRequiredService<IEventosAoVivoAppService>());
    }
}
