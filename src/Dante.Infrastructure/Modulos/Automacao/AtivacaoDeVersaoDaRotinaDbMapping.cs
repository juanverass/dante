using Dante.Domain.Automacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Automacao;

// Decisões humanas de ativação de rotina (AD-118): só acrescentadas. Um trigger recusa UPDATE e DELETE e confere, na
// inserção, que versão, número e hash aprovado são exatamente os da versão gravada.
public sealed class AtivacaoDeVersaoDaRotinaDbMapping : EntidadeConfiguration<AtivacaoDeVersaoDaRotina>
{
    public override void Configure(EntityTypeBuilder<AtivacaoDeVersaoDaRotina> b)
    {
        base.Configure(b);
        b.ToTable("ativacoes_de_rotina",
            t => t.HasCheckConstraint("ck_ativacoes_de_rotina_hash", "hash_aprovado ~ '^[0-9a-f]{64}$'"));
        b.Property(x => x.IdRotina).HasColumnName("id_rotina");
        b.Property(x => x.IdVersaoDaRotina).HasColumnName("id_versao_da_rotina");
        b.Property(x => x.NumeroDaVersao).HasColumnName("numero_da_versao");
        b.Property(x => x.HashAprovado).HasColumnName("hash_aprovado").HasMaxLength(VersaoDaRotina.TamanhoDoHash)
            .IsFixedLength();
        b.Property(x => x.IdDoAutor).HasColumnName("id_do_autor");
        b.Property(x => x.Em).HasColumnName("em");
        b.HasOne<Rotina>().WithMany().HasForeignKey(x => x.IdRotina).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<VersaoDaRotina>().WithMany().HasForeignKey(x => x.IdVersaoDaRotina).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdRotina, x.Em });
    }
}
