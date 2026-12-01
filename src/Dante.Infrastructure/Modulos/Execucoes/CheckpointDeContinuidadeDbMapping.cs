using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Execucoes;

// Checkpoint de handoff da continuidade (#344): imutável (trigger da migration recusa UPDATE e DELETE), (execução,
// número) único, etapa da mesma execução por FK composta, reserva da worktree por FK. Nenhuma coluna guarda diretório,
// transcript nem conteúdo de arquivo.
public sealed class CheckpointDeContinuidadeDbMapping : EntidadeConfiguration<CheckpointDeContinuidade>
{
    public override void Configure(EntityTypeBuilder<CheckpointDeContinuidade> b)
    {
        base.Configure(b);
        b.ToTable("checkpoints_de_continuidade", t =>
        {
            t.HasCheckConstraint("ck_checkpoints_de_continuidade_numero", "numero > 0 AND rodada >= 0");
            t.HasCheckConstraint("ck_checkpoints_de_continuidade_hash",
                "hash_das_alteracoes IS NULL OR hash_das_alteracoes ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_checkpoints_de_continuidade_arquivos",
                $"cardinality(arquivos_alterados) <= {CheckpointDeContinuidade.MaximoDeArquivos} AND arquivos_omitidos >= 0");
        });
        b.Property(x => x.IdExecucao).HasColumnName("id_execucao");
        b.Property(x => x.IdEtapa).HasColumnName("id_etapa");
        b.Property(x => x.IdEtapaDeContinuacao).HasColumnName("id_etapa_de_continuacao");
        b.Property(x => x.Numero).HasColumnName("numero");
        b.Property(x => x.Motivo).HasColumnName("motivo");
        b.Property(x => x.Passo).HasColumnName("passo");
        b.Property(x => x.Rodada).HasColumnName("rodada");
        b.Property(x => x.PapelDeOrigem).HasColumnName("papel_de_origem").HasMaxLength(ConfiguracaoDoGrupo.TamanhoMaximoDoPapel);
        b.Property(x => x.PapelDeDestino).HasColumnName("papel_de_destino").HasMaxLength(ConfiguracaoDoGrupo.TamanhoMaximoDoPapel);
        b.Property(x => x.IdReservaDeWorktree).HasColumnName("id_reserva_de_worktree");
        b.Property(x => x.Alias).HasColumnName("alias").HasMaxLength(100);
        b.Property(x => x.Branch).HasColumnName("branch").HasMaxLength(255);
        b.Property(x => x.ShaBase).HasColumnName("sha_base").HasMaxLength(64);
        b.Property(x => x.HashDasAlteracoes).HasColumnName("hash_das_alteracoes")
            .HasMaxLength(CheckpointDeContinuidade.TamanhoDoHash).IsFixedLength();
        b.Property(x => x.ArquivosAlterados).HasColumnName("arquivos_alterados").HasColumnType("text[]")
            .HasConversion(x => x.ToArray(), x => Array.AsReadOnly(x), new ValueComparer<IReadOnlyList<string>>(
                (a, c) => a!.SequenceEqual(c!), lista => lista.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
                lista => Array.AsReadOnly(lista.ToArray())));
        b.Property(x => x.ArquivosOmitidos).HasColumnName("arquivos_omitidos");
        b.Property(x => x.Leituras).HasColumnName("leituras").HasMaxLength(CheckpointDeContinuidade.TamanhoMaximoDoTexto);
        b.Property(x => x.ProximaAcao).HasColumnName("proxima_acao").HasMaxLength(CheckpointDeContinuidade.TamanhoMaximoDoTexto);
        b.Property(x => x.CriadoEm).HasColumnName("criado_em");
        b.HasOne<Execucao>().WithMany().HasForeignKey(x => x.IdExecucao).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<EtapaDaExecucao>().WithMany().HasForeignKey(x => new { x.IdEtapa, x.IdExecucao })
            .HasPrincipalKey(x => new { x.Id, x.IdExecucao }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<EtapaDaExecucao>().WithMany().HasForeignKey(x => new { x.IdEtapaDeContinuacao, x.IdExecucao })
            .HasPrincipalKey(x => new { x.Id, x.IdExecucao }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ReservaDeWorktree>().WithMany().HasForeignKey(x => x.IdReservaDeWorktree).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdExecucao, x.Numero }).IsUnique();
    }
}
