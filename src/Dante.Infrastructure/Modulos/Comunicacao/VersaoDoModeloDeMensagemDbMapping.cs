using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Comunicacao;

// Versões imutáveis (#429, AD-127): (modelo, número) e (modelo, hash) únicos, e um trigger recusa UPDATE e DELETE. A definição é a
// forma canônica em text (jsonb reordenaria as chaves e mudaria o texto do hash).
public sealed class VersaoDoModeloDeMensagemDbMapping : EntidadeConfiguration<VersaoDoModeloDeMensagem>
{
    public override void Configure(EntityTypeBuilder<VersaoDoModeloDeMensagem> b)
    {
        base.Configure(b);
        b.ToTable("versoes_de_modelo_de_mensagem", t =>
        {
            t.HasCheckConstraint("ck_versoes_de_modelo_de_mensagem_numero_positivo", "numero > 0");
            t.HasCheckConstraint("ck_versoes_de_modelo_de_mensagem_hash", "hash ~ '^[0-9a-f]{64}$'");
        });
        b.Property(x => x.IdModelo).HasColumnName("id_modelo");
        b.Property(x => x.Numero).HasColumnName("numero");
        b.Property(x => x.Definicao).HasColumnName("definicao").HasColumnType("text");
        b.Property(x => x.Hash).HasColumnName("hash").HasMaxLength(VersaoDoModeloDeMensagem.TamanhoDoHash).IsFixedLength();
        b.Property(x => x.IdDoAutor).HasColumnName("id_do_autor");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.HasOne<ModeloDeMensagem>().WithMany().HasForeignKey(x => x.IdModelo).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdModelo, x.Numero }).IsUnique();
        b.HasIndex(x => new { x.IdModelo, x.Hash }).IsUnique();
    }
}
