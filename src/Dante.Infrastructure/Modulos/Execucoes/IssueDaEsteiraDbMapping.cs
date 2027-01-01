using Dante.Domain.Execucoes;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Execucoes;

// Issue assumida pela esteira (#369, AD-97). O trigger confere, na inserção e com a autorização travada, vigência, dono,
// repositório, Issue coberta, máximo e paralelismo; depois, só o acompanhamento muda.
public sealed class IssueDaEsteiraDbMapping : EntidadeConfiguration<IssueDaEsteira>
{
    public override void Configure(EntityTypeBuilder<IssueDaEsteira> b)
    {
        base.Configure(b);
        b.ToTable("issues_da_esteira", t => t.HasCheckConstraint("ck_issues_da_esteira_estado",
            $"issue > 0 AND estado BETWEEN 0 AND {(int)EstadoDaIssueDaEsteira.Encerrada} AND (pull_request IS NULL OR pull_request > 0) AND tentativa > 0"));
        b.Property(x => x.IdAutorizacao).HasColumnName("id_autorizacao");
        b.Property(x => x.IdExecucao).HasColumnName("id_execucao");
        b.Property(x => x.Alias).HasColumnName("alias").HasMaxLength(ReservaDeWorktree.TamanhoMaximoDoAlias);
        b.Property(x => x.Issue).HasColumnName("issue");
        b.Property(x => x.Tentativa).HasColumnName("tentativa").HasDefaultValue(1);
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.Motivo).HasColumnName("motivo").HasMaxLength(Execucao.TamanhoMaximoDoTexto);
        b.Property(x => x.PullRequest).HasColumnName("pull_request");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.Property(x => x.AtualizadaEm).HasColumnName("atualizada_em");
        // Só vai para o marco da transição (#478, AD-153): a tabela da Issue não muda.
        b.Ignore(x => x.Origem);
        b.HasOne<AutorizacaoPrevia>().WithMany().HasForeignKey(x => x.IdAutorizacao).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Execucao>().WithMany().HasForeignKey(x => x.IdExecucao).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.IdExecucao).IsUnique();
        b.HasIndex(x => new { x.IdAutorizacao, x.Issue, x.Tentativa }).IsUnique();
        // Uma Issue nunca tem duas execuções da esteira em curso, nem sob autorizações diferentes.
        b.HasIndex(x => new { x.Alias, x.Issue }).IsUnique()
            .HasFilter($"estado IN ({(int)EstadoDaIssueDaEsteira.EmAndamento}, {(int)EstadoDaIssueDaEsteira.AguardandoPessoa})")
            .HasDatabaseName("ux_issues_da_esteira_em_curso");
    }
}
