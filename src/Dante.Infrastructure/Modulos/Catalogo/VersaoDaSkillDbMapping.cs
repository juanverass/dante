using Dante.Domain.Catalogo;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Catalogo;

// Versões imutáveis de skill (AD-115): (skill, número) e (skill, hash) únicos, e um trigger da migration recusa UPDATE e
// DELETE. O conteúdo é o JSON canônico em text (jsonb reordenaria as chaves e mudaria o texto do hash); a descrição fica
// numa coluna só para a lista curta.
public sealed class VersaoDaSkillDbMapping : EntidadeConfiguration<VersaoDaSkill>
{
    public override void Configure(EntityTypeBuilder<VersaoDaSkill> b)
    {
        base.Configure(b);
        b.ToTable("versoes_de_skill", t =>
        {
            t.HasCheckConstraint("ck_versoes_de_skill_numero_positivo", "numero > 0");
            t.HasCheckConstraint("ck_versoes_de_skill_hash", "hash_do_conteudo ~ '^[0-9a-f]{64}$'");
        });
        b.Property(x => x.IdSkill).HasColumnName("id_skill");
        b.Property(x => x.Numero).HasColumnName("numero");
        b.Property(x => x.Descricao).HasColumnName("descricao").HasMaxLength(ConteudoDaSkill.TamanhoMaximoDaDescricao);
        b.Property(x => x.Conteudo).HasColumnName("conteudo").HasColumnType("text");
        b.Property(x => x.HashDoConteudo).HasColumnName("hash_do_conteudo").HasMaxLength(VersaoDaSkill.TamanhoDoHash)
            .IsFixedLength();
        b.Property(x => x.IdDoAutor).HasColumnName("id_do_autor");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.HasOne<Skill>().WithMany().HasForeignKey(x => x.IdSkill).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdSkill, x.Numero }).IsUnique();
        // Reimportar o mesmo conteúdo não cria versão, nem numa corrida.
        b.HasIndex(x => new { x.IdSkill, x.HashDoConteudo }).IsUnique();
    }
}
