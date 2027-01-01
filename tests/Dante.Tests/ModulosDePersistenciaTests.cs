using System.Data.Common;
using System.Text.RegularExpressions;
using Dante.Application;
using Dante.Infrastructure;
using Dante.Infrastructure.Banco;
using Dante.Infrastructure.Data;
using Dante.Infrastructure.Data.Automacao;
using Dante.Infrastructure.Data.Catalogo;
using Dante.Infrastructure.Data.Comunicacao;
using Dante.Infrastructure.Data.Conversas;
using Dante.Infrastructure.Data.Modulos;
using Dante.Infrastructure.Data.Orquestracao;
using Dante.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;

namespace Dante.Tests;

// AD-102 (#398): automação, conversas, catálogo e comunicação têm contexto, schema e histórico de migrations próprios no
// mesmo PostgreSQL, migram sozinhos pela mesma barreira de destino da AD-90 e só existem na composição com a orquestração
// ligada. Um módulo nunca mapeia entidade de outro.
[Collection("AdministracaoConsole")]
public sealed class ModulosDePersistenciaTests
{
    private const string BancoFicticio = "Host=localhost;Database=nao_conectar";
    private static readonly string[] Nomes = ["automacao", "conversas", "catalogo", "comunicacao"];
    private const string SentinelaDeTeste = MigracaoDaOrquestracaoComDestinoConfirmadoTests.SentinelaDeTeste;

    public static TheoryData<string> Modulos => new(Nomes);

    // Tabelas de negócio de cada módulo, em ordem ordinal: automacao ganhou as rotinas na #409 (AD-118), catalogo, as skills
    // na #408 (AD-115), e comunicacao, as mensagens externas na #429 (AD-127).
    private static readonly Dictionary<string, string[]> TabelasDeNegocio = new()
    {
        ["automacao"] = ["ativacoes_de_rotina", "rotinas", "versoes_de_rotina"],
        ["conversas"] = ["conversas", "mensagens_das_conversas"],
        ["catalogo"] = ["ativacoes_de_skill", "skills", "versoes_de_skill"],
        ["comunicacao"] = ["envios_de_mensagem", "limites_de_envio", "modelos_de_mensagem", "supressoes_de_destinatario",
            "versoes_de_modelo_de_mensagem"]
    };

    [Fact]
    public void QuatroModulosComSchemaContextoEHistoricoProprios()
    {
        Assert.Equal(Nomes, ModulosDePersistencia.Todos.Select(m => m.Nome));
        Assert.Equal(
            [typeof(AutomacaoDbContext), typeof(ConversasDbContext), typeof(CatalogoDbContext), typeof(ComunicacaoDbContext)],
            ModulosDePersistencia.Todos.Select(m => m.TipoDoContexto));
        foreach (var modulo in ModulosDePersistencia.Todos)
        {
            using var contexto = modulo.CriarContexto(BancoFicticio);
            Assert.IsType(modulo.TipoDoContexto, contexto);
            Assert.Equal(modulo.Schema, contexto.Model.GetDefaultSchema());
            var npgsql = contexto.GetService<IDbContextOptions>().FindExtension<NpgsqlOptionsExtension>()!;
            Assert.Equal((ModulosDePersistencia.TabelaDeHistorico, modulo.Schema),
                (npgsql.MigrationsHistoryTableName, npgsql.MigrationsHistoryTableSchema));
            // Cada módulo nasce só com a migration que cria o schema; as tabelas são exatamente as das Issues do módulo, todas
            // no schema dele, e nenhuma sequência.
            Assert.Equal(TabelasDeNegocio[modulo.Nome], contexto.Model.GetEntityTypes().Select(e => e.GetTableName()!).Order(StringComparer.Ordinal));
            Assert.All(contexto.Model.GetEntityTypes(), e => Assert.Equal(modulo.Schema, e.GetSchema()));
            Assert.Empty(contexto.Model.GetSequences());
        }
        Assert.DoesNotContain(OrquestracaoDbContext.Schema, Nomes);
        Assert.Equal(Nomes.Length, Nomes.Distinct().Count());
    }

    [Theory]
    [InlineData("automacao")]
    [InlineData("comunicacao")]
    public void ModuloPorNomeSoAceitaOsQuatro(string nome)
    {
        Assert.Same(ModulosDePersistencia.Todos.Single(m => m.Nome == nome), ModulosDePersistencia.Por(nome));
        Assert.Null(ModulosDePersistencia.Por(nome.ToUpperInvariant()));
        Assert.Null(ModulosDePersistencia.Por(OrquestracaoDbContext.Schema));
        Assert.Null(ModulosDePersistencia.Por("brain_data"));
    }

    // Arquitetura: cada contexto de módulo só tem entidades do domínio do próprio módulo; o Brain e o ledger não têm
    // nenhuma entidade de módulo; nenhuma entidade é mapeada por dois contextos.
    [Fact]
    public void NenhumModuloMapeiaEntidadeDeOutro()
    {
        var modelos = new List<(string Dono, IModel Modelo)>();
        foreach (var modulo in ModulosDePersistencia.Todos)
        {
            using var contexto = modulo.CriarContexto(BancoFicticio);
            Assert.Empty(EntidadesForaDoModulo(contexto.Model, modulo));
            modelos.Add((modulo.Nome, contexto.Model));
        }
        using (var brain = Banco.Contexto(BancoFicticio)) modelos.Add(("brain", brain.Model));
        using (var ledger = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(BancoFicticio))) modelos.Add(("orquestracao", ledger.Model));

        foreach (var (dono, modelo) in modelos.Where(m => m.Dono is "brain" or "orquestracao"))
            Assert.DoesNotContain(modelo.GetEntityTypes(), entidade =>
                ModulosDePersistencia.Todos.Any(modulo => modulo.EhEntidadeDoModulo(entidade.ClrType)));
        var repetidas = modelos.SelectMany(m => m.Modelo.GetEntityTypes().Select(e => (m.Dono, e.ClrType)))
            .GroupBy(par => par.ClrType).Where(grupo => grupo.Select(par => par.Dono).Distinct().Count() > 1)
            .Select(grupo => grupo.Key.FullName);
        Assert.Empty(repetidas);
    }

    // Os mappings de cada pasta de módulo configuram só entidades do domínio do mesmo módulo, e nenhum outro contexto os
    // carrega.
    [Fact]
    public void MappingsDeModuloSoConfiguramEntidadesDoMesmoModulo()
    {
        var configuracoes = typeof(DanteDbContext).Assembly.GetTypes()
            .SelectMany(tipo => tipo.GetInterfaces().Where(i => i.IsGenericType &&
                i.GetGenericTypeDefinition() == typeof(IEntityTypeConfiguration<>)).Select(i => (Mapping: tipo, Entidade: i.GetGenericArguments()[0])));
        foreach (var (mapping, entidade) in configuracoes)
            foreach (var modulo in ModulosDePersistencia.Todos.Where(m => m.MapeiaComEsteModulo(mapping)))
                Assert.True(modulo.EhEntidadeDoModulo(entidade), $"{mapping.FullName} mapeia {entidade.FullName} fora de {modulo.Nome}.");
        Assert.DoesNotContain(configuracoes, c => OrquestracaoDbContext.PertenceAoLedger(c.Mapping) &&
            (ModulosDePersistencia.PertenceAAlgumModulo(c.Mapping) || ModulosDePersistencia.Todos.Any(m => m.EhEntidadeDoModulo(c.Entidade))));
        Assert.False(ModulosDePersistencia.PertenceAAlgumModulo(typeof(Dante.Infrastructure.Modulos.Execucoes.ExecucaoRepository)));
    }

    // A verificação de arquitetura não é vazia: uma entidade fora do domínio do módulo é apontada.
    [Fact]
    public void VerificacaoApontaEntidadeDeOutroModulo()
    {
        using var contexto = new ContextoQueMapeiaOutroModulo();
        Assert.All(ModulosDePersistencia.Todos, modulo =>
            Assert.Equal([typeof(EntidadeDeOutroModulo)], EntidadesForaDoModulo(contexto.Model, modulo)));
        // Entidade de outro módulo do domínio também é apontada.
        Assert.False(ModulosDePersistencia.Conversas.EhEntidadeDoModulo(typeof(Dante.Domain.Execucoes.Execucao)));
    }

    private static Type[] EntidadesForaDoModulo(IModel modelo, ModuloDePersistencia modulo) =>
        modelo.GetEntityTypes().Select(e => e.ClrType).Where(tipo => !modulo.EhEntidadeDoModulo(tipo)).ToArray();

    [Fact]
    public void LerModuloSeparaOModuloDaConfirmacao()
    {
        string[] confirmacao = ["--destino", "127.0.0.1:55434/dante_lab_e4", "--usuario", "lab_migrador", "--cluster", "dante-lab-e4"];
        var (semModulo, resto) = ComandosDoBanco.LerModulo(confirmacao);
        Assert.Null(semModulo);
        Assert.Equal(confirmacao, resto);
        foreach (var modulo in ModulosDePersistencia.Todos)
        {
            var (lido, restoDoModulo) = ComandosDoBanco.LerModulo(["--modulo", modulo.Nome, .. confirmacao]);
            Assert.Same(modulo, lido);
            Assert.Equal(confirmacao, restoDoModulo);
        }
        Assert.Throws<MigracaoRecusadaException>(() => ComandosDoBanco.LerModulo(["--modulo"]));
        Assert.Throws<MigracaoRecusadaException>(() => ComandosDoBanco.LerModulo(["--modulo", "--destino", "x"]));
        Assert.Throws<MigracaoRecusadaException>(() => ComandosDoBanco.LerModulo(["--modulo", "orquestracao", .. confirmacao]));
        Assert.Throws<MigracaoRecusadaException>(() => ComandosDoBanco.LerModulo(["--modulo", "brain", .. confirmacao]));
        // O módulo vem logo depois de migrate; em outra posição ou repetido, a confirmação recusa o argumento.
        Assert.Throws<MigracaoRecusadaException>(() => BarreiraDeDestinoDaMigracao.LerConfirmacao(
            ComandosDoBanco.LerModulo([.. confirmacao, "--modulo", "automacao"]).Confirmacao));
        Assert.Throws<MigracaoRecusadaException>(() => BarreiraDeDestinoDaMigracao.LerConfirmacao(
            ComandosDoBanco.LerModulo(["--modulo", "automacao", "--modulo", "catalogo", .. confirmacao]).Confirmacao));
    }

    public static TheoryData<string[]> ComandosRecusadosSemCompor => new()
    {
        new[] { "--orquestracao", "migrate", "--modulo" },
        new[] { "--orquestracao", "migrate", "--modulo", "desconhecido", "--destino", "127.0.0.1:55434/x", "--usuario", "u", "--cluster", "c" },
        new[] { "--orquestracao", "migrate", "--modulo", "automacao" },
        new[] { "--orquestracao", "migrate", "--modulo", "conversas", "--destino", "127.0.0.1:5432/x", "--usuario", "u", "--cluster", "c" },
        new[] { "--orquestracao", "migrate", "--modulo", "catalogo", "--destino", "127.0.0.1:55434/x", "--usuario", "u" },
        new[] { "--orquestracao", "migrate", "--modulo", "comunicacao", "--destino", "127.0.0.1:55434/x", "--usuario", "u", "--cluster", "c", "--forcar" },
    };

    [Theory]
    [MemberData(nameof(ComandosRecusadosSemCompor))]
    public async Task ModuloSemDestinoConfirmadoERecusadoAntesDeComporOBanco(string[] args)
    {
        var composicoes = 0;
        using var provider = new ServiceCollection().AddScoped<AdministracaoDoBanco>(_ =>
        {
            composicoes++;
            throw new InvalidOperationException("não deveria compor");
        }).BuildServiceProvider();
        var (codigo, erro) = await ExecutarCapturandoAsync(() => ComandosDoBanco.ExecutarAsync(provider, args));
        Assert.Equal(ComandosDoBanco.MigracaoRecusada, codigo);
        Assert.StartsWith("Migração recusada:", erro);
        Assert.Equal(0, composicoes);
    }

    [Theory]
    [MemberData(nameof(Modulos))]
    public async Task ModuloComConexaoForaDoAmbienteERecusadoSemConectar(string nome)
    {
        // Porta 1 sem servidor: se a barreira deixasse conectar, a falha seria a genérica (1), não a recusa (2).
        const string configurada = "Host=127.0.0.1;Port=1;Database=dante_lab_e4;Username=lab_migrador;Password=senha-ficticia-398;Timeout=1";
        await using var provider = LedgerDeExecucoesPostgreSqlTests.Provider(configurada);
        string[] args = ["--orquestracao", "migrate", "--modulo", nome, "--destino", "127.0.0.1:1/dante_lab_e4", "--usuario", "lab_migrador",
            "--cluster", "dante-lab-e4"];
        foreach (var ambiente in new Func<string, string?>[]
                 {
                     _ => null,
                     n => n == BarreiraDeDestinoDaMigracao.VariavelDaConexao ? configurada.Replace("Port=1", "Port=2") : null,
                     n => n == BarreiraDeDestinoDaMigracao.VariavelDaConexao ? configurada : n == "PGHOST" ? "127.0.0.1" : null
                 })
        {
            var (codigo, erro) = await ExecutarCapturandoAsync(() =>
                ComandosDoBanco.ExecutarAsync(provider, args, ambiente, BarreiraDeDestinoDaMigracao.ExpressaoDaSentinela));
            Assert.Equal(ComandosDoBanco.MigracaoRecusada, codigo);
            Assert.StartsWith("Migração recusada:", erro);
            Assert.DoesNotContain("senha-ficticia", erro);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("true")]
    public void SemBancoNadaDosModulosEComposto(string? habilitada)
    {
        var configuracao = Configuracao(null, habilitada);
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao).AddWorker(configuracao);
        Assert.DoesNotContain(services, descritor => TiposDo(descritor).Any(DeModulo));
    }

    // Com banco e a orquestração desligada (chave ausente, falsa ou inválida), nada dos módulos é composto: nem contexto,
    // nem unidade de trabalho, nem tipo do Worker de módulo. O Worker fica exatamente como o de hoje.
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("sim")]
    public void ComAOrquestracaoDesligadaOWorkerNaoCompoeNadaDosModulos(string? habilitada)
    {
        var configuracao = Configuracao(BancoFicticio, habilitada);
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao).AddWorker(configuracao);
        Assert.DoesNotContain(services, descritor => TiposDo(descritor).Any(DeModulo));
        Assert.All(ModulosDePersistencia.Todos, modulo =>
            Assert.DoesNotContain(services, d => d.ServiceType == modulo.TipoDoContexto));
        foreach (var unidade in new[]
                 {
                     typeof(Dante.Application.Automacao.IUnitOfWorkDaAutomacao), typeof(Dante.Application.Conversas.IUnitOfWorkDaConversas),
                     typeof(Dante.Application.Catalogo.IUnitOfWorkDaCatalogo), typeof(Dante.Application.Comunicacao.IUnitOfWorkDaComunicacao)
                 })
            Assert.DoesNotContain(services, d => d.ServiceType == unidade);
    }

    [Fact]
    public void ComBancoEOrquestracaoOsModulosSaoCompostosSemConectar()
    {
        var configuracao = Configuracao(BancoFicticio, "true");
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao).AddWorker(configuracao);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var escopo = provider.CreateScope();
        foreach (var (contexto, unidade) in new[]
                 {
                     (typeof(AutomacaoDbContext), typeof(Dante.Application.Automacao.IUnitOfWorkDaAutomacao)),
                     (typeof(ConversasDbContext), typeof(Dante.Application.Conversas.IUnitOfWorkDaConversas)),
                     (typeof(CatalogoDbContext), typeof(Dante.Application.Catalogo.IUnitOfWorkDaCatalogo)),
                     (typeof(ComunicacaoDbContext), typeof(Dante.Application.Comunicacao.IUnitOfWorkDaComunicacao))
                 })
        {
            Assert.Single(services, s => s.ServiceType == contexto && s.Lifetime == ServiceLifetime.Scoped);
            var resolvido = (DbContext)escopo.ServiceProvider.GetRequiredService(contexto);
            Assert.Equal(BancoFicticio, resolvido.Database.GetConnectionString());
            Assert.NotNull(escopo.ServiceProvider.GetRequiredService(unidade));
        }
        // Cada unidade de trabalho é a do próprio módulo, sobre o contexto do próprio módulo.
        Assert.NotSame(escopo.ServiceProvider.GetRequiredService<Dante.Application.Automacao.IUnitOfWorkDaAutomacao>(),
            escopo.ServiceProvider.GetRequiredService<Dante.Application.Conversas.IUnitOfWorkDaConversas>());
    }

    // Conversa individual persistente (#415, AD-122): caso de uso, portas e runtime compostos só com banco e orquestração,
    // sem conectar; nenhum serviço hospedado do módulo.
    [Fact]
    public void ComBancoEOrquestracaoAsConversasPersistentesSaoCompostasSemServicoHospedado()
    {
        var configuracao = Configuracao(BancoFicticio, "true");
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(configuracao).AddWorker(configuracao);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using (var escopo = provider.CreateScope())
            Assert.IsType<Dante.Application.Conversas.ConversasAppService>(
                escopo.ServiceProvider.GetRequiredService<Dante.Application.Conversas.IConversasAppService>());
        Assert.Single(services, s => s.ServiceType == typeof(Dante.Worker.Conversas.ConversasAoVivo));
        Assert.DoesNotContain(services, s => s.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
            TiposDo(s).Any(tipo => tipo.Namespace == "Dante.Worker.Conversas"));
    }

    private static bool DeModulo(Type tipo) => ModulosDePersistencia.Todos.Any(modulo =>
        tipo == modulo.TipoDoContexto || new[] { "Dante.Infrastructure.Data.", "Dante.Application.", "Dante.Worker.", "Dante.Infrastructure.Modulos.", "Dante.Domain." }
            .Any(raiz => tipo.Namespace is { } ns && (ns == raiz + Pasta(modulo) || ns.StartsWith(raiz + Pasta(modulo) + ".", StringComparison.Ordinal))));

    private static string Pasta(ModuloDePersistencia modulo) => modulo.NamespaceDoDominio["Dante.Domain.".Length..];

    private static IEnumerable<Type> TiposDo(ServiceDescriptor descritor) =>
        new[] { descritor.ServiceType, descritor.IsKeyedService ? descritor.KeyedImplementationType : descritor.ImplementationType,
            descritor.IsKeyedService ? null : descritor.ImplementationInstance?.GetType() }.OfType<Type>();

    private static IConfiguration Configuracao(string? banco, string? habilitada) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Dante"] = banco,
            ["Orquestracao:Habilitada"] = habilitada
        }).Build();

    [PostgreSqlFact]
    public async Task CadaModuloMigraSozinhoERepetirNaoMudaNada()
    {
        foreach (var modulo in ModulosDePersistencia.Todos)
        {
            await using var banco = await Banco.CriarAsync(migrar: false);
            await using var brain = banco.Contexto();
            var destino = BarreiraDeDestinoDaMigracao.LerConfirmacao(MigracaoDaOrquestracaoComDestinoConfirmadoTests.Confirmacao(banco));
            var admin = new AdministracaoDoBanco(brain);
            var ambiente = Ambiente(banco.ConnectionString);

            await admin.MigrarModuloAsync(modulo, destino, ambiente, SentinelaDeTeste, CancellationToken.None);
            var depoisDaPrimeira = await EstadoAsync(banco);
            Assert.Equal([modulo.Schema], depoisDaPrimeira.Schemas);
            Assert.Equal(TabelasDeNegocio[modulo.Nome].Append(ModulosDePersistencia.TabelaDeHistorico)
                .Select(tabela => $"{modulo.Schema}.{tabela}").Order(StringComparer.Ordinal), depoisDaPrimeira.Tabelas);
            await using (var contexto = modulo.CriarContexto(banco.ConnectionString))
                Assert.Equal(contexto.Database.GetMigrations().Count(), depoisDaPrimeira.Historico);

            // A segunda migração não executa DDL e não muda nada.
            var gravador = new GravadorDeComandos();
            await using (var contexto = ContextoComGravador(modulo, banco.ConnectionString, gravador))
            {
                await AdministracaoDoBanco.MigrarComDestinoConfirmadoAsync(contexto, destino, ambiente, SentinelaDeTeste, CancellationToken.None);
                Assert.Empty(await contexto.Database.GetPendingMigrationsAsync());
            }
            // O EF 10 sempre envia a garantia idempotente do histórico (schema e tabela com IF NOT EXISTS). Só essa
            // garantia, e só sobre o próprio schema do módulo, é tolerada no texto; qualquer outro DDL ou INSERT reprova.
            Assert.DoesNotContain(gravador.Comandos, sql => TemDdlForaDaGarantiaDoHistorico(sql, modulo.Schema));
            // E no catálogo: a garantia não recriou nem alterou o schema nem a tabela de histórico.
            Assert.Equal(depoisDaPrimeira.Catalogo, (await EstadoAsync(banco)).Catalogo);
            await admin.MigrarModuloAsync(modulo, destino, ambiente, SentinelaDeTeste, CancellationToken.None);
            Assert.Equivalent(depoisDaPrimeira, await EstadoAsync(banco), strict: true);
        }
    }

    [PostgreSqlFact]
    public async Task OsQuatroModulosConvivemComOLedgerNoMesmoBanco()
    {
        await using var banco = await Banco.CriarAsync(migrar: false);
        await using var brain = banco.Contexto();
        var destino = BarreiraDeDestinoDaMigracao.LerConfirmacao(MigracaoDaOrquestracaoComDestinoConfirmadoTests.Confirmacao(banco));
        var ambiente = Ambiente(banco.ConnectionString);
        await using var ledger = new OrquestracaoDbContext(OrquestracaoDbContextFactory.Opcoes(banco.ConnectionString));
        var admin = new AdministracaoDoBanco(brain, ledger);
        await admin.MigrarOrquestracaoAsync(destino, ambiente, SentinelaDeTeste, CancellationToken.None);
        var historicoDoLedger = (await ledger.Database.GetAppliedMigrationsAsync()).ToArray();
        foreach (var modulo in ModulosDePersistencia.Todos)
            await admin.MigrarModuloAsync(modulo, destino, ambiente, SentinelaDeTeste, CancellationToken.None);

        var estado = await EstadoAsync(banco);
        Assert.Equal([.. Nomes.Append(OrquestracaoDbContext.Schema).Order(StringComparer.Ordinal)], estado.Schemas);
        Assert.Equal(historicoDoLedger, await ledger.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await ledger.Database.GetPendingMigrationsAsync());
        foreach (var modulo in ModulosDePersistencia.Todos)
        {
            await using var contexto = modulo.CriarContexto(banco.ConnectionString);
            Assert.Equal(contexto.Database.GetMigrations(), await contexto.Database.GetAppliedMigrationsAsync());
            Assert.NotEmpty(contexto.Database.GetMigrations());
        }
    }

    [PostgreSqlFact]
    public async Task DestinoNaoConfirmadoNaSessaoNaoExecutaNenhumaDdlEmNenhumModulo()
    {
        await using var banco = await Banco.CriarAsync(migrar: false);
        var ambiente = Ambiente(banco.ConnectionString);
        var certo = BarreiraDeDestinoDaMigracao.LerConfirmacao(MigracaoDaOrquestracaoComDestinoConfirmadoTests.Confirmacao(banco));
        foreach (var modulo in ModulosDePersistencia.Todos)
        {
            foreach (var (errado, sentinela) in new[]
                     {
                         (certo with { Cluster = "dante-lab-e4" }, SentinelaDeTeste),
                         (certo, BarreiraDeDestinoDaMigracao.ExpressaoDaSentinela),
                         (certo with { Database = "dante_lab_e4" }, SentinelaDeTeste)
                     })
            {
                var gravador = new GravadorDeComandos();
                await using var contexto = ContextoComGravador(modulo, banco.ConnectionString, gravador);
                await Assert.ThrowsAsync<MigracaoRecusadaException>(() =>
                    AdministracaoDoBanco.MigrarComDestinoConfirmadoAsync(contexto, errado, ambiente, sentinela, CancellationToken.None));
                Assert.DoesNotContain(gravador.Comandos, sql => !sql.StartsWith("SELECT current_database()", StringComparison.Ordinal));
            }
            await using var brain = banco.Contexto();
            await Assert.ThrowsAsync<MigracaoRecusadaException>(() => new AdministracaoDoBanco(brain)
                .MigrarModuloAsync(modulo, certo with { Cluster = "dante-lab-e4" }, ambiente, CancellationToken.None));
        }
        Assert.Empty((await EstadoAsync(banco)).Schemas);
    }

    [PostgreSqlFact]
    public async Task HostRealRecusaModuloSemDestinoOuComClusterErradoSemCriarOSchema()
    {
        await using var banco = await Banco.CriarAsync(migrar: false);
        var worker = typeof(Dante.Worker.Worker).Assembly.Location;
        var confirmacao = MigracaoDaOrquestracaoComDestinoConfirmadoTests.Confirmacao(banco);
        Assert.Equal(ComandosDoBanco.MigracaoRecusada, await BrainEfTests.ExecutarHostAsync(worker, banco.ConnectionString,
            "--orquestracao", "migrate", "--modulo", "automacao"));
        // A composição de produção usa cluster_name, que o contêiner de testes não tem.
        Assert.Equal(ComandosDoBanco.MigracaoRecusada, await BrainEfTests.ExecutarHostAsync(worker, banco.ConnectionString,
            ["--orquestracao", "migrate", "--modulo", "catalogo", .. confirmacao]));
        Assert.Empty((await EstadoAsync(banco)).Schemas);
    }

    private static Func<string, string?> Ambiente(string conexao) =>
        nome => nome == BarreiraDeDestinoDaMigracao.VariavelDaConexao ? conexao : null;

    private sealed record Estado(string[] Schemas, string[] Tabelas, long Historico, string[] Catalogo);

    // Remove a garantia do histórico que o Npgsql emite a cada migração (bloco DO que só cria o schema se ele não existir
    // e CREATE TABLE IF NOT EXISTS do histórico do próprio schema) e procura DDL ou INSERT no que sobrar.
    private static bool TemDdlForaDaGarantiaDoHistorico(string sql, string schema)
    {
        var identificador = $"\"?{Regex.Escape(schema)}\"?";
        var restante = Regex.Replace(sql,
            $@"DO \$EF\$\s*BEGIN\s*IF NOT EXISTS\s*\(\s*SELECT 1 FROM pg_namespace WHERE nspname = '{Regex.Escape(schema)}'\s*\)\s*THEN\s*" +
            $@"CREATE SCHEMA {identificador}\s*;\s*END IF\s*;\s*END \$EF\$\s*;", "", RegexOptions.CultureInvariant);
        restante = Regex.Replace(restante,
            $@"CREATE TABLE IF NOT EXISTS {identificador}\.""?{Regex.Escape(ModulosDePersistencia.TabelaDeHistorico)}""?\s*\(", "(",
            RegexOptions.CultureInvariant);
        return new[] { "CREATE ", "ALTER ", "DROP ", "INSERT ", "TRUNCATE ", "COMMENT ", "GRANT ", "REVOKE " }
            .Any(palavra => restante.Contains(palavra, StringComparison.OrdinalIgnoreCase));
    }

    // Schemas e tabelas de usuário do banco descartável (sem os do sistema) e o total de linhas de histórico dos módulos.
    private static async Task<Estado> EstadoAsync(Banco banco)
    {
        await using var conexao = new NpgsqlConnection(banco.ConnectionString);
        await conexao.OpenAsync();
        async Task<string[]> ListarAsync(string sql)
        {
            await using var comando = new NpgsqlCommand(sql, conexao);
            await using var leitor = await comando.ExecuteReaderAsync();
            var itens = new List<string>();
            while (await leitor.ReadAsync()) itens.Add(leitor.GetString(0));
            return [.. itens];
        }
        var schemas = await ListarAsync("SELECT nspname::text FROM pg_namespace WHERE nspname NOT LIKE 'pg\\_%' " +
            "AND nspname NOT IN ('information_schema', 'public') ORDER BY nspname COLLATE \"C\"");
        var tabelas = await ListarAsync("SELECT schemaname::text || '.' || tablename::text FROM pg_tables " +
            "WHERE schemaname NOT IN ('pg_catalog', 'information_schema') " +
            "ORDER BY (schemaname::text || '.' || tablename::text) COLLATE \"C\"");
        long historico = 0;
        foreach (var modulo in ModulosDePersistencia.Todos.Where(m => schemas.Contains(m.Schema)))
        {
            await using var comando = new NpgsqlCommand($"SELECT count(*) FROM {modulo.Schema}.\"{ModulosDePersistencia.TabelaDeHistorico}\"", conexao);
            historico += (long)(await comando.ExecuteScalarAsync())!;
        }
        // Identidade e versão de linha no catálogo dos schemas e relações dos módulos: DDL efetivo muda oid ou xmin.
        var catalogo = await ListarAsync("SELECT n.nspname::text || '|' || n.oid::text || '|' || n.xmin::text || '|' || " +
            "coalesce(c.relname::text || '|' || c.oid::text || '|' || c.xmin::text, '') FROM pg_namespace n " +
            "LEFT JOIN pg_class c ON c.relnamespace = n.oid WHERE n.nspname NOT LIKE 'pg\\_%' " +
            "AND n.nspname NOT IN ('information_schema', 'public') " +
            "ORDER BY n.nspname COLLATE \"C\", c.relname COLLATE \"C\"");
        return new Estado(schemas, tabelas, historico, catalogo);
    }

    private static DbContext ContextoComGravador(ModuloDePersistencia modulo, string conexao, GravadorDeComandos gravador) => modulo.Nome switch
    {
        "automacao" => new AutomacaoDbContext(Opcoes<AutomacaoDbContext>(modulo, conexao, gravador)),
        "conversas" => new ConversasDbContext(Opcoes<ConversasDbContext>(modulo, conexao, gravador)),
        "catalogo" => new CatalogoDbContext(Opcoes<CatalogoDbContext>(modulo, conexao, gravador)),
        "comunicacao" => new ComunicacaoDbContext(Opcoes<ComunicacaoDbContext>(modulo, conexao, gravador)),
        _ => throw new ArgumentOutOfRangeException(nameof(modulo))
    };

    private static DbContextOptions<T> Opcoes<T>(ModuloDePersistencia modulo, string conexao, GravadorDeComandos gravador) where T : DbContext =>
        new DbContextOptionsBuilder<T>(ModulosDePersistencia.Opcoes<T>(conexao, modulo.Schema)).AddInterceptors(gravador).Options;

    private static async Task<(int Codigo, string Erro)> ExecutarCapturandoAsync(Func<Task<int>> acao)
    {
        var writer = new StringWriter();
        var anterior = Console.Error;
        try
        {
            Console.SetError(writer);
            return (await acao(), writer.ToString());
        }
        finally { Console.SetError(anterior); }
    }

    private sealed class GravadorDeComandos : DbCommandInterceptor
    {
        public List<string> Comandos { get; } = [];

        private void Gravar(DbCommand comando) { lock (Comandos) Comandos.Add(comando.CommandText); }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Gravar(command); return ValueTask.FromResult(result); }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { Gravar(command); return ValueTask.FromResult(result); }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        { Gravar(command); return ValueTask.FromResult(result); }
    }

    private sealed class ContextoQueMapeiaOutroModulo : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => optionsBuilder.UseNpgsql(BancoFicticio);
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<EntidadeDeOutroModulo>();
    }

    // Fora de qualquer domínio de módulo; nenhum contexto de produção a mapeia.
    private sealed class EntidadeDeOutroModulo
    {
        public Guid Id { get; set; }
    }
}

