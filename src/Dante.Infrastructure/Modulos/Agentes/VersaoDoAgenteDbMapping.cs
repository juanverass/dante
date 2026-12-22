using System.Text.Json;
using System.Text.Json.Serialization;
using Dante.Domain.Agentes;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Agentes;

// Versões imutáveis (AD-68): (agente, número) único e um trigger da migration recusa UPDATE e DELETE. Listas como
// text[] com os nomes dos valores, na ordem canônica da configuração. Concessões da AD-116: skills e conectores em jsonb
// (lista de objetos na ordem canônica), memória pelo nome; o mesmo trigger torna as três imutáveis.
public sealed class VersaoDoAgenteDbMapping : EntidadeConfiguration<VersaoDoAgente>
{
    // Toda IReadOnlyList lida do jsonb, em qualquer nível (a lista de concessões e as ferramentas de cada conector), vira
    // ReadOnlyCollection: o padrão do System.Text.Json materializa List<T>, que um cast alteraria na versão carregada.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new ListaSomenteLeitura() }
    };

    public override void Configure(EntityTypeBuilder<VersaoDoAgente> b)
    {
        base.Configure(b);
        b.ToTable("versoes_de_agente", t =>
        {
            t.HasCheckConstraint("ck_versoes_de_agente_numero_positivo", "numero > 0");
            t.HasCheckConstraint("ck_versoes_de_agente_hash", "hash_da_configuracao ~ '^[0-9a-f]{64}$'");
            // Delegação (AD-70, #309): limites todos presentes ou todos ausentes, dentro do teto; paralelismo 1.
            var teto = LimitesDeDelegacao.Teto;
            t.HasCheckConstraint("ck_versoes_de_agente_limites_de_delegacao",
                "(profundidade_maxima_de_delegacao IS NULL AND delegacoes_por_execucao IS NULL AND " +
                "minutos_para_iniciar_delegacao IS NULL AND minutos_de_delegacao IS NULL AND paralelismo_de_delegacoes IS NULL) OR " +
                "(profundidade_maxima_de_delegacao IS NOT NULL AND delegacoes_por_execucao IS NOT NULL AND " +
                "minutos_para_iniciar_delegacao IS NOT NULL AND minutos_de_delegacao IS NOT NULL AND paralelismo_de_delegacoes IS NOT NULL AND " +
                $"profundidade_maxima_de_delegacao BETWEEN 1 AND {teto.ProfundidadeMaxima} AND " +
                $"delegacoes_por_execucao BETWEEN 1 AND {teto.DelegacoesPorExecucao} AND " +
                $"minutos_para_iniciar_delegacao BETWEEN 1 AND {teto.MinutosParaIniciar} AND " +
                $"minutos_de_delegacao BETWEEN 1 AND {teto.MinutosDeDuracao} AND " +
                $"paralelismo_de_delegacoes BETWEEN 1 AND {teto.Paralelismo})");
            t.HasCheckConstraint("ck_versoes_de_agente_consulta_com_coordenacao",
                $"cardinality(pode_consultar) = 0 OR '{nameof(FerramentaDoDante.Coordenacao)}' = ANY (ferramentas)");
            // Concessões (AD-116): memória só com a concessão brain; skills e conectores sempre listas. IS TRUE: com NULL em
            // ferramentas, ANY dá NULL quando Brain falta, e CHECK aceitaria NULL; a presença precisa ser verdadeira.
            t.HasCheckConstraint("ck_versoes_de_agente_memoria",
                "memoria IN (" + string.Join(", ", Enum.GetNames<EscopoDeMemoria>().Select(nome => $"'{nome}'")) + ")");
            t.HasCheckConstraint("ck_versoes_de_agente_memoria_com_brain",
                $"memoria = '{nameof(EscopoDeMemoria.Nenhuma)}' OR ('{nameof(FerramentaDoDante.Brain)}' = ANY (ferramentas)) IS TRUE");
            t.HasCheckConstraint("ck_versoes_de_agente_concessoes_em_lista",
                "jsonb_typeof(skills) = 'array' AND jsonb_typeof(conectores) = 'array'");
        });
        b.Property(x => x.IdAgente).HasColumnName("id_agente");
        b.Property(x => x.Numero).HasColumnName("numero");
        b.Property(x => x.Driver).HasColumnName("driver");
        b.Property(x => x.Modelo).HasColumnName("modelo").HasMaxLength(ConfiguracaoDoAgente.TamanhoMaximoDoModelo);
        b.Property(x => x.Esforco).HasColumnName("esforco").HasMaxLength(ConfiguracaoDoAgente.TamanhoMaximoDoModelo);
        b.Property(x => x.Instrucoes).HasColumnName("instrucoes").HasMaxLength(ConfiguracaoDoAgente.TamanhoMaximoDasInstrucoes);
        b.Property(x => x.Capacidades).HasColumnName("capacidades").HasColumnType("text[]")
            .HasConversion(x => x.Select(valor => valor.ToString()).ToArray(),
                x => Array.AsReadOnly(x.Select(Enum.Parse<CapacidadeDoAgente>).ToArray()), Comparador<CapacidadeDoAgente>());
        b.Property(x => x.PerfilPadrao).HasColumnName("perfil_padrao");
        b.Property(x => x.PerfilMaximo).HasColumnName("perfil_maximo");
        b.Property(x => x.PodeEscrever).HasColumnName("pode_escrever");
        b.Property(x => x.Ferramentas).HasColumnName("ferramentas").HasColumnType("text[]")
            .HasConversion(x => x.Select(valor => valor.ToString()).ToArray(),
                x => Array.AsReadOnly(x.Select(Enum.Parse<FerramentaDoDante>).ToArray()), Comparador<FerramentaDoDante>());
        b.Property(x => x.Repositorios).HasColumnName("repositorios").HasColumnType("text[]")
            .HasConversion(x => x.ToArray(), x => Array.AsReadOnly(x), Comparador<string>());
        b.Property(x => x.ExecucoesSimultaneas).HasColumnName("execucoes_simultaneas");
        b.Property(x => x.TokensPorExecucao).HasColumnName("tokens_por_execucao");
        b.Property(x => x.TurnosPorEtapa).HasColumnName("turnos_por_etapa");
        b.Property(x => x.MinutosPorEtapa).HasColumnName("minutos_por_etapa");
        b.Property(x => x.PodeConsultar).HasColumnName("pode_consultar").HasColumnType("text[]").HasDefaultValueSql("'{}'")
            .HasConversion(x => x.ToArray(), x => Array.AsReadOnly(x), Comparador<string>());
        b.Property(x => x.ProfundidadeMaximaDeDelegacao).HasColumnName("profundidade_maxima_de_delegacao");
        b.Property(x => x.DelegacoesPorExecucao).HasColumnName("delegacoes_por_execucao");
        b.Property(x => x.MinutosParaIniciarDelegacao).HasColumnName("minutos_para_iniciar_delegacao");
        b.Property(x => x.MinutosDeDelegacao).HasColumnName("minutos_de_delegacao");
        b.Property(x => x.ParalelismoDeDelegacoes).HasColumnName("paralelismo_de_delegacoes");
        b.Property(x => x.Skills).HasColumnName("skills").HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb")
            .HasConversion(x => Escrever(x), x => Ler<SkillConcedida>(x), ComparadorJson<SkillConcedida>());
        b.Property(x => x.Conectores).HasColumnName("conectores").HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb")
            .HasConversion(x => Escrever(x), x => Ler<ConectorConcedido>(x), ComparadorJson<ConectorConcedido>());
        // Default Nenhuma no banco: linha inserida sem memória (versões antigas ou SQL direto) não concede memória.
        b.Property(x => x.Memoria).HasColumnName("memoria").HasConversion<string>().HasMaxLength(20)
            .HasDefaultValueSql($"'{nameof(EscopoDeMemoria.Nenhuma)}'");
        b.Property(x => x.HashDaConfiguracao).HasColumnName("hash_da_configuracao").HasMaxLength(VersaoDoAgente.TamanhoDoHash)
            .IsFixedLength();
        b.Property(x => x.IdDoAutor).HasColumnName("id_do_autor");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.Ignore(x => x.Configuracao);
        b.Ignore(x => x.Integra);
        b.HasOne<Agente>().WithMany().HasForeignKey(x => x.IdAgente).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdAgente, x.Numero }).IsUnique();
    }

    private static string Escrever<T>(IReadOnlyList<T> lista) => JsonSerializer.Serialize(lista, Json);

    private static IReadOnlyList<T> Ler<T>(string json) =>
        JsonSerializer.Deserialize<IReadOnlyList<T>>(json, Json) ?? Array.AsReadOnly(Array.Empty<T>());

    // Registros com listas não têm igualdade por conteúdo: compara pelo JSON gravado.
    private static ValueComparer<IReadOnlyList<T>> ComparadorJson<T>() => new(
        (a, b) => Escrever(a!) == Escrever(b!),
        lista => Escrever(lista).GetHashCode(),
        lista => Ler<T>(Escrever(lista)));

    // Listas convertidas não são coleções primitivas para o EF: a comparação é pelo conteúdo, na ordem gravada.
    private static ValueComparer<IReadOnlyList<T>> Comparador<T>() => new(
        (a, b) => a!.SequenceEqual(b!),
        lista => lista.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
        lista => Array.AsReadOnly(lista.ToArray()));

    private sealed class ListaSomenteLeitura : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) =>
            typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(IReadOnlyList<>);

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(
                typeof(Conversor<>).MakeGenericType(typeToConvert.GetGenericArguments()[0]))!;

        private sealed class Conversor<T> : JsonConverter<IReadOnlyList<T>>
        {
            public override IReadOnlyList<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                Array.AsReadOnly(JsonSerializer.Deserialize<T[]>(ref reader, options)!);

            public override void Write(Utf8JsonWriter writer, IReadOnlyList<T> value, JsonSerializerOptions options) =>
                JsonSerializer.Serialize(writer, value.ToArray(), options);
        }
    }
}
