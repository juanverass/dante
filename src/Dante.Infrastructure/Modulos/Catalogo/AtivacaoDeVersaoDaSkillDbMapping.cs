using Dante.Domain.Catalogo;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Catalogo;

// Decisões humanas de ativação de skill (AD-115): só acrescentadas. Um trigger recusa UPDATE e DELETE e confere, na
// inserção, que versão, número e hash aprovado são exatamente os da versão gravada.
public sealed class AtivacaoDeVersaoDaSkillDbMapping : EntidadeConfiguration<AtivacaoDeVersaoDaSkill>
{
    public override void Configure(EntityTypeBuilder<AtivacaoDeVersaoDaSkill> b)
    {
        base.Configure(b);
        b.ToTable("ativacoes_de_skill",
            t => t.HasCheckConstraint("ck_ativacoes_de_skill_hash", "hash_aprovado ~ '^[0-9a-f]{64}$'"));
        b.Property(x => x.IdSkill).HasColumnName("id_skill");
        b.Property(x => x.IdVersaoDaSkill).HasColumnName("id_versao_da_skill");
        b.Property(x => x.NumeroDaVersao).HasColumnName("numero_da_versao");
        b.Property(x => x.HashAprovado).HasColumnName("hash_aprovado").HasMaxLength(VersaoDaSkill.TamanhoDoHash)
            .IsFixedLength();
        b.Property(x => x.IdDoAutor).HasColumnName("id_do_autor");
        b.Property(x => x.Em).HasColumnName("em");
        b.HasOne<Skill>().WithMany().HasForeignKey(x => x.IdSkill).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<VersaoDaSkill>().WithMany().HasForeignKey(x => x.IdVersaoDaSkill).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdSkill, x.Em });
    }
}
