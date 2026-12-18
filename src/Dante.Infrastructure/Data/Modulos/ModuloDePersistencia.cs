using Microsoft.EntityFrameworkCore;
using AutomacaoDb = Dante.Infrastructure.Data.Automacao.AutomacaoDbContext;
using ConversasDb = Dante.Infrastructure.Data.Conversas.ConversasDbContext;
using CatalogoDb = Dante.Infrastructure.Data.Catalogo.CatalogoDbContext;
using ComunicacaoDb = Dante.Infrastructure.Data.Comunicacao.ComunicacaoDbContext;

namespace Dante.Infrastructure.Data.Modulos;

// Módulo de persistência independente (AD-102): mesmo PostgreSQL, schema e histórico de migrations próprios. O nome é
// o schema e o argumento do `--orquestracao migrate --modulo`. Os mappings vivem em Dante.Infrastructure.Modulos.<Pasta>
// e só podem mapear entidades de Dante.Domain.<Pasta>; outro módulo é referenciado só por Id, sem FK nem transação.
public sealed class ModuloDePersistencia
{
    private readonly Func<string, DbContext> criarContexto;

    internal ModuloDePersistencia(string nome, string pasta, Type tipoDoContexto, Func<string, DbContext> criarContexto)
    {
        Nome = nome;
        TipoDoContexto = tipoDoContexto;
        NamespaceDosMappings = "Dante.Infrastructure.Modulos." + pasta;
        NamespaceDoDominio = "Dante.Domain." + pasta;
        this.criarContexto = criarContexto;
    }

    public string Nome { get; }
    public string Schema => Nome;
    public Type TipoDoContexto { get; }
    public string NamespaceDosMappings { get; }
    public string NamespaceDoDominio { get; }

    // O contexto administrativo da migração; quem cria descarta.
    internal DbContext CriarContexto(string connectionString) => criarContexto(connectionString);

    internal bool MapeiaComEsteModulo(Type tipo) => Pertence(tipo.Namespace, NamespaceDosMappings);

    public bool EhEntidadeDoModulo(Type tipo) => Pertence(tipo.Namespace, NamespaceDoDominio);

    private static bool Pertence(string? ns, string raiz) =>
        ns is not null && (ns == raiz || ns.StartsWith(raiz + ".", StringComparison.Ordinal));
}

public static class ModulosDePersistencia
{
    public const string TabelaDeHistorico = "__historico_de_migrations";

    public static readonly ModuloDePersistencia Automacao = new(AutomacaoDb.Schema, "Automacao", typeof(AutomacaoDb),
        conexao => new AutomacaoDb(Opcoes<AutomacaoDb>(conexao, AutomacaoDb.Schema)));
    public static readonly ModuloDePersistencia Conversas = new(ConversasDb.Schema, "Conversas", typeof(ConversasDb),
        conexao => new ConversasDb(Opcoes<ConversasDb>(conexao, ConversasDb.Schema)));
    public static readonly ModuloDePersistencia Catalogo = new(CatalogoDb.Schema, "Catalogo", typeof(CatalogoDb),
        conexao => new CatalogoDb(Opcoes<CatalogoDb>(conexao, CatalogoDb.Schema)));
    public static readonly ModuloDePersistencia Comunicacao = new(ComunicacaoDb.Schema, "Comunicacao", typeof(ComunicacaoDb),
        conexao => new ComunicacaoDb(Opcoes<ComunicacaoDb>(conexao, ComunicacaoDb.Schema)));

    public static IReadOnlyList<ModuloDePersistencia> Todos { get; } = [Automacao, Conversas, Catalogo, Comunicacao];

    public static ModuloDePersistencia? Por(string nome) => Todos.FirstOrDefault(modulo => modulo.Nome == nome);

    // O Brain carrega por exclusão; nenhum mapping de módulo pode entrar nele.
    internal static bool PertenceAAlgumModulo(Type tipo) => Todos.Any(modulo => modulo.MapeiaComEsteModulo(tipo));

    // Única definição das opções de cada módulo: DI, design-time, migração e testes usam o mesmo histórico.
    internal static DbContextOptions<TContexto> Opcoes<TContexto>(string connectionString, string schema)
        where TContexto : DbContext =>
        new DbContextOptionsBuilder<TContexto>().UseNpgsql(connectionString,
            provider => provider.MigrationsHistoryTable(TabelaDeHistorico, schema)).Options;
}
