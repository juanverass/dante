using Dante.Domain.Execucoes;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Execucoes;

// Autorização prévia (#369, AD-97). O hash é o SHA-256 do conteúdo canônico, recalculado pelo banco, e os limites das colunas
// são os do conteúdo. O trigger (migration AutorizacoesPrevias) recusa DELETE, mudança de conteúdo e transição inválida.
public sealed class AutorizacaoPreviaDbMapping : EntidadeConfiguration<AutorizacaoPrevia>
{
    public override void Configure(EntityTypeBuilder<AutorizacaoPrevia> b)
    {
        base.Configure(b);
        b.ToTable("autorizacoes_previas", t =>
        {
            t.HasCheckConstraint("ck_autorizacoes_previas_hash",
                "hash ~ '^[0-9a-f]{64}$' AND hash = encode(sha256(convert_to(conteudo, 'UTF8')), 'hex')");
            t.HasCheckConstraint("ck_autorizacoes_previas_conteudo",
                "conteudo::jsonb ->> 'alias' = alias AND conteudo::jsonb ->> 'canal' = canal_do_dono AND " +
                "conteudo::jsonb ->> 'dono' = id_do_dono::text AND conteudo::jsonb ->> 'politica' = hash_da_politica::text AND " +
                "conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND " +
                "conteudo::jsonb -> 'issues' = to_jsonb(issues) AND (valida_ate IS NULL OR conteudo::jsonb ->> 'paralelismo' = paralelismo::text) AND " +
                "conteudo::jsonb ->> 'maximoDeIssues' IS NOT DISTINCT FROM maximo_de_issues::text AND " +
                "(conteudo::jsonb ->> 'validaAte')::timestamptz IS NOT DISTINCT FROM valida_ate AND " +
                "(conteudo::jsonb ->> 'formato' IS NOT DISTINCT FROM '3') = (valida_ate IS NULL) AND " +
                "conteudo::jsonb ->> 'substitui' IS NOT DISTINCT FROM substitui::text AND " +
                "COALESCE(conteudo::jsonb -> 'refazer', '[]'::jsonb) = to_jsonb(refazer)");
            t.HasCheckConstraint("ck_autorizacoes_previas_substituicao",
                "(substitui IS NULL OR substitui <> id) AND (cardinality(refazer) = 0 OR substitui IS NOT NULL) AND " +
                "(cardinality(issues) = 0 OR refazer <@ issues)");
            t.HasCheckConstraint("ck_autorizacoes_previas_limites",
                // Com prazo, lista e total, ou nenhum dos três: a operação permanente não tem meio-termo (AD-154).
                $"paralelismo BETWEEN 1 AND {AutorizacaoPrevia.TetoDeParalelismo} AND " +
                $"((valida_ate IS NOT NULL AND maximo_de_issues IS NOT NULL AND sessoes IS NULL AND " +
                $"maximo_de_issues BETWEEN 1 AND {AutorizacaoPrevia.TetoDeIssues} AND valida_ate > criada_em AND " +
                $"valida_ate <= criada_em + interval '{(int)AutorizacaoPrevia.ValidadeMaxima.TotalHours} hours') OR " +
                "(valida_ate IS NULL AND maximo_de_issues IS NULL AND sessoes IS NOT NULL AND " +
                $"sessoes BETWEEN 1 AND {AutorizacaoPrevia.TetoDeParalelismo} AND cardinality(issues) = 0 AND cardinality(refazer) = 0)) AND " +
                "cardinality(grupos) >= 1 AND " +
                $"cardinality(acoes) >= 1 AND acoes <@ ARRAY[{string.Join(", ", AutorizacaoPrevia.AcoesAutorizaveis.Select(a => $"'{a}'"))}]::text[]");
            t.HasCheckConstraint("ck_autorizacoes_previas_estado",
                $"estado BETWEEN 0 AND {(int)EstadoDaAutorizacaoPrevia.Revogada} AND " +
                $"(estado = {(int)EstadoDaAutorizacaoPrevia.Revogada}) = (encerrada_em IS NOT NULL) AND " +
                $"(estado NOT IN ({(int)EstadoDaAutorizacaoPrevia.Ativa}, {(int)EstadoDaAutorizacaoPrevia.Pausada}) OR confirmada_em IS NOT NULL)");
        });
        b.Property(x => x.Alias).HasColumnName("alias").HasMaxLength(ReservaDeWorktree.TamanhoMaximoDoAlias);
        b.Property(x => x.CanalDoDono).HasColumnName("canal_do_dono").HasMaxLength(Execucao.TamanhoMaximoDoCanal);
        b.Property(x => x.IdDoDono).HasColumnName("id_do_dono");
        b.Property(x => x.HashDaPolitica).HasColumnName("hash_da_politica").HasMaxLength(64).IsFixedLength();
        b.Ignore(x => x.Grupos);
        b.Ignore(x => x.Acoes);
        b.Ignore(x => x.Issues);
        b.Ignore(x => x.GruposAutorizados);
        b.Ignore(x => x.Refazer);
        b.Property<List<string>>("grupos").HasField("grupos").HasColumnName("grupos").HasColumnType("text[]");
        b.Property<List<string>>("acoes").HasField("acoes").HasColumnName("acoes").HasColumnType("text[]");
        b.Property<List<int>>("issues").HasField("issues").HasColumnName("issues").HasColumnType("integer[]");
        b.Property<List<int>>("refazer").HasField("refazer").HasColumnName("refazer").HasColumnType("integer[]").HasDefaultValueSql("'{}'");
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
    }
}
