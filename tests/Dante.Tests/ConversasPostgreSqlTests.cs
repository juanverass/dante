using Dante.Application;
using Dante.Application.Comum;
using Dante.Application.Conversas;
using Dante.Application.Execucoes;
using Dante.Domain.Conversas;
using Dante.Infrastructure;
using Dante.Infrastructure.Data.Modulos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Dante.Tests;

// #415 (AD-122): conversas contra PostgreSQL real e descartável (DANTE_TEST_POSTGRES), só no schema conversas. Os índices
// únicos garantem uma mensagem por chave e uma resposta por mensagem; o token da conversa impede duas gravações com a mesma
// sequência; excluir a conversa apaga o texto.
[Collection("AdministracaoConsole")]
public sealed class ConversasPostgreSqlTests
{
    private static readonly DateTimeOffset Agora = DateTimeOffset.UtcNow;

    [PostgreSqlFact]
    public async Task MensagemPorChaveERespostaPorMensagemSaoUnicasEExcluirApagaOTexto()
    {
        await using var banco = await ModuloAsync();
        await using var provider = Provider(banco.ConnectionString);
        var (conversa, pergunta) = await ComUmaPerguntaAsync(provider);

        // A mesma chave outra vez, por outra gravação: o índice único recusa.
        await using (var escopo = provider.CreateAsyncScope())
        {
            var lida = (await Conversas(escopo).ObterPorIdAsync(conversa))!;
            Assert.Equal(1L, lida.UltimaSequencia);
            await Mensagens(escopo).AdicionarAsync(lida.ReceberDoDono("de novo", "k-1", Agora));
            Conversas(escopo).Atualizar(lida);
            await Assert.ThrowsAsync<ConflitoDeConcorrenciaException>(() => Unidade(escopo).SalvarAlteracoesAsync());
        }
        await using (var escopo = provider.CreateAsyncScope())
        {
            var lida = (await Conversas(escopo).ObterPorIdAsync(conversa))!;
            var mensagem = (await Mensagens(escopo).ObterPorIdAsync(pergunta))!;
            await Mensagens(escopo).AdicionarAsync(lida.ResponderCom(mensagem, "resposta", Agora));
            Conversas(escopo).Atualizar(lida);
            await Unidade(escopo).SalvarAlteracoesAsync();
        }
        // Segunda resposta para a mesma mensagem: recusada pelo índice da respondida.
        await using (var escopo = provider.CreateAsyncScope())
        {
            var lida = (await Conversas(escopo).ObterPorIdAsync(conversa))!;
            var mensagem = (await Mensagens(escopo).ObterPorIdAsync(pergunta))!;
            await Mensagens(escopo).AdicionarAsync(lida.ResponderCom(mensagem, "outra resposta", Agora));
            Conversas(escopo).Atualizar(lida);
            await Assert.ThrowsAsync<ConflitoDeConcorrenciaException>(() => Unidade(escopo).SalvarAlteracoesAsync());
        }
        await using (var escopo = provider.CreateAsyncScope())
        {
            Assert.Equal(["pergunta", "resposta"],
                (await Mensagens(escopo).ListarRecentesAsync(conversa, 10)).Select(m => m.Texto));
            Assert.Equal("resposta", (await Mensagens(escopo).ObterRespostaAsync(pergunta))!.Texto);
            Assert.Equal("pergunta", (await Mensagens(escopo).ObterPorChaveAsync(conversa, "k-1"))!.Texto);
            Assert.Single(await Conversas(escopo).ListarDoDonoAsync([new IdentidadeDeCanal("telegram", 42)]));
            Assert.Empty(await Conversas(escopo).ListarDoDonoAsync([new IdentidadeDeCanal("telegram", 77)]));
        }

        // Excluir a conversa apaga as mensagens (o texto), também pela FK em cascata.
        await using (var escopo = provider.CreateAsyncScope())
        {
            var lida = (await Conversas(escopo).ObterPorIdAsync(conversa))!;
            Conversas(escopo).Remover(lida);
            await Unidade(escopo).SalvarAlteracoesAsync();
        }
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM conversas.mensagens_das_conversas"));
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM conversas.conversas"));
    }

    [PostgreSqlFact]
    public async Task DuasGravacoesSimultaneasNaMesmaConversaNaoRepetemASequencia()
    {
        await using var banco = await ModuloAsync();
        await using var provider = Provider(banco.ConnectionString);
        var (conversa, _) = await ComUmaPerguntaAsync(provider);
        await using var a = provider.CreateAsyncScope();
        await using var b = provider.CreateAsyncScope();
        var emA = (await Conversas(a).ObterPorIdAsync(conversa))!;
        var emB = (await Conversas(b).ObterPorIdAsync(conversa))!;
        await Mensagens(a).AdicionarAsync(emA.ReceberDoDono("de A", "k-a", Agora));
        Conversas(a).Atualizar(emA);
        await Mensagens(b).AdicionarAsync(emB.ReceberDoDono("de B", "k-b", Agora));
        Conversas(b).Atualizar(emB);
        await Unidade(a).SalvarAlteracoesAsync();
        await Assert.ThrowsAsync<ConflitoDeConcorrenciaException>(() => Unidade(b).SalvarAlteracoesAsync());
        Assert.Equal(2L, await Escalar(banco, "SELECT count(*) FROM conversas.mensagens_das_conversas"));
        Assert.Equal(2L, await Escalar(banco, "SELECT max(sequencia) FROM conversas.mensagens_das_conversas"));
    }

    [PostgreSqlFact]
    public async Task BancoRecusaMensagemSemAutoriaCoerente()
    {
        await using var banco = await ModuloAsync();
        await using var provider = Provider(banco.ConnectionString);
        var (conversa, _) = await ComUmaPerguntaAsync(provider);
        // Mensagem do agente com chave e sem respondida: recusada pelo check de autoria.
        var erro = await Assert.ThrowsAsync<PostgresException>(() => Escalar(banco,
            "INSERT INTO conversas.mensagens_das_conversas (id, id_conversa, sequencia, autor, texto, chave_de_idempotencia, " +
            $"instante) VALUES ('{Guid.NewGuid()}', '{conversa}', 9, 2, 'x', 'k', now())"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, erro.SqlState);
    }

    private static async Task<(Guid Conversa, Guid Pergunta)> ComUmaPerguntaAsync(ServiceProvider provider)
    {
        await using var escopo = provider.CreateAsyncScope();
        var conversa = new Conversa("telegram", 42, Guid.NewGuid(), "conselheiro", null, Agora);
        await Conversas(escopo).AdicionarAsync(conversa);
        var pergunta = conversa.ReceberDoDono("pergunta", "k-1", Agora);
        await Mensagens(escopo).AdicionarAsync(pergunta);
        await Unidade(escopo).SalvarAlteracoesAsync();
        return (conversa.Id, pergunta.Id);
    }

    private static IConversaRepository Conversas(AsyncServiceScope escopo) =>
        escopo.ServiceProvider.GetRequiredService<IConversaRepository>();

    private static IMensagemDaConversaRepository Mensagens(AsyncServiceScope escopo) =>
        escopo.ServiceProvider.GetRequiredService<IMensagemDaConversaRepository>();

    private static IUnitOfWorkDaConversas Unidade(AsyncServiceScope escopo) =>
        escopo.ServiceProvider.GetRequiredService<IUnitOfWorkDaConversas>();

    private static ServiceProvider Provider(string connectionString) =>
        new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Dante"] = connectionString,
                ["Orquestracao:Habilitada"] = "true"
            }).Build()).BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    // Banco descartável da suíte: migra só o módulo, direto pelo contexto (a barreira do comando é coberta em
    // ModulosDePersistenciaTests).
    private static async Task<Banco> ModuloAsync()
    {
        var banco = await Banco.CriarAsync(migrar: false);
        await using var contexto = ModulosDePersistencia.Conversas.CriarContexto(banco.ConnectionString);
        await contexto.Database.MigrateAsync();
        return banco;
    }

    private static async Task<long> Escalar(Banco banco, string sql)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexao);
        return Convert.ToInt64(await comando.ExecuteScalarAsync() ?? 0L);
    }
}
