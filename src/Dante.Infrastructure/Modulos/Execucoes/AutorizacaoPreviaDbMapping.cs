using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Execucoes;

// Autorização prévia (#369, AD-97). O hash é o SHA-256 do conteúdo canônico, recalculado pelo banco, e os limites das colunas
// são os do conteúdo. O trigger (migration AutorizacoesPrevias) recusa DELETE, mudança de conteúdo e transição inválida.
public sealed class AutorizacaoPreviaDbMapping : EntidadeConfiguration<AutorizacaoPrevia>
{
    // Estas exigem modelo aprovado no formato por projeto (texto longo); as de texto livre, também JSON, admitem modelos.
    private static IEnumerable<string> AcoesQueExigemModelo => AutorizacaoPrevia.AcoesAutorizaveisPorProjeto
        .Where(a => AutorizacaoPrevia.ExigeModeloDeclarado(CatalogoDeAcoes.Obter(a)!));

    private static IEnumerable<string> AcoesDeTextoLivre => AutorizacaoPrevia.AcoesAutorizaveisPorProjeto
        .Where(a => AutorizacaoPrevia.TextoLivre(CatalogoDeAcoes.Obter(a)!));

    private static string Lista(IEnumerable<string> acoes) => string.Join(", ", acoes.Select(a => $"'{a}'"));

    public override void Configure(EntityTypeBuilder<AutorizacaoPrevia> b)
    {
        base.Configure(b);
        b.ToTable("autorizacoes_previas", t =>
        {
            t.HasCheckConstraint("ck_autorizacoes_previas_hash",
                "hash ~ '^[0-9a-f]{64}$' AND hash = encode(sha256(convert_to(conteudo, 'UTF8')), 'hex')");
            // A autorização por projeto (#419, AD-112) tem a sua forma, e cada linha cabe em exatamente uma das duas: as colunas nulas dela
            // não passam pela forma do repositório, e as expressões dela não aceitam nulo (COALESCE), porque um CHECK nulo é aceito.
            // O início faz parte do conteúdo confirmado: criada_em diferente dele mudaria a vigência sem mudar o hash.
            t.HasCheckConstraint("ck_autorizacoes_previas_conteudo",
                "COALESCE((id_projeto IS NULL AND alias IS NOT NULL AND hash_da_politica IS NOT NULL AND paralelismo IS NOT NULL AND " +
                "(conteudo::jsonb ->> 'criadaEm')::timestamptz = criada_em AND " +
                "cardinality(agentes) = 0 AND cardinality(modelos) = 0 AND maximo_de_usos IS NULL AND maximo_de_usos_por_dia IS NULL AND " +
                "conteudo::jsonb ->> 'alias' = alias AND conteudo::jsonb ->> 'canal' = canal_do_dono AND " +
                "conteudo::jsonb ->> 'dono' = id_do_dono::text AND conteudo::jsonb ->> 'politica' = hash_da_politica::text AND " +
                "conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND " +
                "conteudo::jsonb -> 'issues' = to_jsonb(issues) AND (valida_ate IS NULL OR conteudo::jsonb ->> 'paralelismo' = paralelismo::text) AND " +
                "conteudo::jsonb ->> 'maximoDeIssues' IS NOT DISTINCT FROM maximo_de_issues::text AND " +
                "(conteudo::jsonb ->> 'validaAte')::timestamptz IS NOT DISTINCT FROM valida_ate AND " +
                "(conteudo::jsonb ->> 'formato' IS NOT DISTINCT FROM '3') = (valida_ate IS NULL) AND " +
                "conteudo::jsonb ->> 'substitui' IS NOT DISTINCT FROM substitui::text AND " +
                "COALESCE(conteudo::jsonb -> 'refazer', '[]'::jsonb) = to_jsonb(refazer)), false) OR " +
                "COALESCE((id_projeto IS NOT NULL AND alias IS NULL AND hash_da_politica IS NULL AND " +
                $"conteudo::jsonb ->> 'formato' = '{AutorizacaoPrevia.FormatoPorProjeto}' AND conteudo::jsonb ->> 'projeto' = id_projeto::text AND " +
                "(conteudo::jsonb ->> 'criadaEm')::timestamptz = criada_em AND " +
                "conteudo::jsonb ->> 'canal' = canal_do_dono AND conteudo::jsonb ->> 'dono' = id_do_dono::text AND " +
                "conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND " +
                "conteudo::jsonb -> 'agentes' = to_jsonb(agentes) AND conteudo::jsonb -> 'modelos' = to_jsonb(modelos) AND " +
                "conteudo::jsonb ->> 'maximoDeUsos' = maximo_de_usos::text AND " +
                "conteudo::jsonb ->> 'maximoDeUsosPorDia' = maximo_de_usos_por_dia::text AND " +
                "(conteudo::jsonb ->> 'validaAte')::timestamptz = valida_ate), false)");
            t.HasCheckConstraint("ck_autorizacoes_previas_substituicao",
                "(substitui IS NULL OR substitui <> id) AND (cardinality(refazer) = 0 OR substitui IS NOT NULL) AND " +
                "(cardinality(issues) = 0 OR refazer <@ issues)");
            t.HasCheckConstraint("ck_autorizacoes_previas_limites",
                // Com prazo, lista e total, ou nenhum dos três: a operação permanente não tem meio-termo (AD-154). A autorização por projeto
                // (#419, AD-112) tem sempre prazo e os dois limites de uso, e nada da esteira.
                "COALESCE(id_projeto IS NULL AND " +
                $"paralelismo BETWEEN 1 AND {AutorizacaoPrevia.TetoDeParalelismo} AND " +
                $"((valida_ate IS NOT NULL AND maximo_de_issues IS NOT NULL AND sessoes IS NULL AND " +
                $"maximo_de_issues BETWEEN 1 AND {AutorizacaoPrevia.TetoDeIssues} AND valida_ate > criada_em AND " +
                $"valida_ate <= criada_em + interval '{(int)AutorizacaoPrevia.ValidadeMaxima.TotalHours} hours') OR " +
                "(valida_ate IS NULL AND maximo_de_issues IS NULL AND sessoes IS NOT NULL AND " +
                $"sessoes BETWEEN 1 AND {AutorizacaoPrevia.TetoDeParalelismo} AND cardinality(issues) = 0 AND cardinality(refazer) = 0)) AND " +
                "cardinality(grupos) >= 1 AND " +
                $"cardinality(acoes) >= 1 AND acoes <@ ARRAY[{string.Join(", ", AutorizacaoPrevia.AcoesAutorizaveis.Select(a => $"'{a}'"))}]::text[], false) OR " +
                "COALESCE(id_projeto IS NOT NULL AND paralelismo IS NULL AND sessoes IS NULL AND maximo_de_issues IS NULL AND " +
                "substitui IS NULL AND cardinality(issues) = 0 AND cardinality(refazer) = 0 AND valida_ate > criada_em AND " +
                $"valida_ate <= criada_em + interval '{(int)AutorizacaoPrevia.ValidadeMaxima.TotalHours} hours' AND " +
                // A vigência começa na criação: confirmar antes dela estenderia a cobertura além do prazo máximo.
                "(confirmada_em IS NULL OR (confirmada_em >= criada_em AND confirmada_em < valida_ate)) AND " +
                $"maximo_de_usos BETWEEN 1 AND {AutorizacaoPrevia.TetoDeUsos} AND maximo_de_usos_por_dia BETWEEN 1 AND maximo_de_usos AND " +
                $"cardinality(grupos) <= {AutorizacaoPrevia.MaximoDeGrupos} AND cardinality(agentes) <= {AutorizacaoPrevia.MaximoDeAgentes} AND " +
                $"cardinality(grupos) + cardinality(agentes) >= 1 AND cardinality(modelos) <= {AutorizacaoPrevia.MaximoDeModelos} AND " +
                $"cardinality(acoes) >= 1 AND acoes <@ ARRAY[{string.Join(", ", AutorizacaoPrevia.AcoesAutorizaveisPorProjeto.Select(a => $"'{a}'"))}]::text[] AND " +
                // Sem elemento nulo e com modelos só em SHA-256: um NULL tornaria desconhecida a conferência do texto no trigger.
                "array_position(grupos, NULL) IS NULL AND array_position(agentes, NULL) IS NULL AND " +
                "array_position(acoes, NULL) IS NULL AND array_position(modelos, NULL) IS NULL AND " +
                "(cardinality(modelos) = 0 OR array_to_string(modelos, ' ') ~ '^[0-9a-f]{64}( [0-9a-f]{64})*$') AND " +
                $"(cardinality(modelos) > 0 OR NOT (acoes && ARRAY[{Lista(AcoesQueExigemModelo)}]::text[])) AND " +
                $"(cardinality(modelos) = 0 OR acoes && ARRAY[{Lista(AcoesDeTextoLivre)}]::text[]), false)");
            t.HasCheckConstraint("ck_autorizacoes_previas_estado",
                $"estado BETWEEN 0 AND {(int)EstadoDaAutorizacaoPrevia.Revogada} AND " +
                $"(estado = {(int)EstadoDaAutorizacaoPrevia.Revogada}) = (encerrada_em IS NOT NULL) AND " +
                $"(estado NOT IN ({(int)EstadoDaAutorizacaoPrevia.Ativa}, {(int)EstadoDaAutorizacaoPrevia.Pausada}) OR confirmada_em IS NOT NULL)");
        });
        b.Property(x => x.Alias).HasColumnName("alias").HasMaxLength(ReservaDeWorktree.TamanhoMaximoDoAlias).IsRequired(false);
        b.Property(x => x.CanalDoDono).HasColumnName("canal_do_dono").HasMaxLength(Execucao.TamanhoMaximoDoCanal);
        b.Property(x => x.IdDoDono).HasColumnName("id_do_dono");
        b.Property(x => x.HashDaPolitica).HasColumnName("hash_da_politica").HasMaxLength(64).IsFixedLength().IsRequired(false);
        b.Ignore(x => x.Grupos);
        b.Ignore(x => x.Acoes);
        b.Ignore(x => x.Issues);
        b.Ignore(x => x.GruposAutorizados);
        b.Ignore(x => x.Refazer);
        b.Ignore(x => x.Agentes);
        b.Ignore(x => x.Modelos);
        // Limites de planilha (#430, AD-130): só no conteúdo canônico, sem coluna.
        b.Ignore(x => x.Planilhas);
        b.Ignore(x => x.PorProjeto);
        b.Property<List<string>>("grupos").HasField("grupos").HasColumnName("grupos").HasColumnType("text[]");
        b.Property<List<string>>("acoes").HasField("acoes").HasColumnName("acoes").HasColumnType("text[]");
        b.Property<List<int>>("issues").HasField("issues").HasColumnName("issues").HasColumnType("integer[]");
        b.Property<List<int>>("refazer").HasField("refazer").HasColumnName("refazer").HasColumnType("integer[]").HasDefaultValueSql("'{}'");
        b.Property<List<string>>("agentes").HasField("agentes").HasColumnName("agentes").HasColumnType("text[]").HasDefaultValueSql("'{}'");
        b.Property<List<string>>("modelos").HasField("modelos").HasColumnName("modelos").HasColumnType("text[]").HasDefaultValueSql("'{}'");
        b.Property(x => x.IdProjeto).HasColumnName("id_projeto");
        b.HasOne<ProjetoOperacional>().WithMany().HasForeignKey(x => x.IdProjeto).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.MaximoDeUsos).HasColumnName("maximo_de_usos");
        b.Property(x => x.MaximoDeUsosPorDia).HasColumnName("maximo_de_usos_por_dia");
        b.Property(x => x.Substitui).HasColumnName("substitui");
        b.HasOne<AutorizacaoPrevia>().WithMany().HasForeignKey(x => x.Substitui).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Paralelismo).HasColumnName("paralelismo");
        b.Property(x => x.MaximoDeIssues).HasColumnName("maximo_de_issues");
        b.Property(x => x.Sessoes).HasColumnName("sessoes");
        b.Ignore(x => x.EhPermanente);
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.Property(x => x.ValidaAte).HasColumnName("valida_ate");
        b.Property(x => x.Conteudo).HasColumnName("conteudo").HasColumnType("text");
        b.Property(x => x.Hash).HasColumnName("hash").HasMaxLength(64).IsFixedLength();
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.ConfirmadaEm).HasColumnName("confirmada_em");
        b.Property(x => x.EncerradaEm).HasColumnName("encerrada_em");
        b.Property(x => x.Motivo).HasColumnName("motivo").HasMaxLength(Execucao.TamanhoMaximoDoTexto);
        // Um projeto tem no máximo uma autorização em vigor (ativa ou pausada): nunca duas somando limites.
        b.HasIndex(x => x.Alias).IsUnique()
            .HasFilter($"estado IN ({(int)EstadoDaAutorizacaoPrevia.Ativa}, {(int)EstadoDaAutorizacaoPrevia.Pausada})")
            .HasDatabaseName("ux_autorizacoes_previas_em_vigor_por_alias");
        // O mesmo para a autorização por projeto (#419, AD-112): uma em vigor por projeto operacional.
        b.HasIndex(x => x.IdProjeto).IsUnique()
            .HasFilter($"estado IN ({(int)EstadoDaAutorizacaoPrevia.Ativa}, {(int)EstadoDaAutorizacaoPrevia.Pausada})")
            .HasDatabaseName("ux_autorizacoes_previas_em_vigor_por_projeto");
    }
}
