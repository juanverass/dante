using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Comunicacao;

// Supressões (#429, AD-127): (canal, destinatário) único; imutáveis e nunca removidas (trigger).
public sealed class SupressaoDeDestinatarioDbMapping : EntidadeConfiguration<SupressaoDeDestinatario>
{
    public override void Configure(EntityTypeBuilder<SupressaoDeDestinatario> b)
    {
        base.Configure(b);
        b.ToTable("supressoes_de_destinatario", t =>
        {
            t.HasCheckConstraint("ck_supressoes_de_destinatario_canal", "canal ~ '^[a-z][a-z0-9_-]{1,49}$'");
            // A forma normalizada: sem espaço, sem maiúscula.
            t.HasCheckConstraint("ck_supressoes_de_destinatario_destinatario",
                "length(destinatario) >= 1 AND destinatario !~ '\\s' AND destinatario = lower(destinatario)");
        });
        b.Property(x => x.Canal).HasColumnName("canal").HasMaxLength(ModeloDeMensagem.TamanhoMaximoDoCanal);
        b.Property(x => x.Destinatario).HasColumnName("destinatario").HasMaxLength(DestinatarioDaMensagem.TamanhoMaximo);
        b.Property(x => x.Motivo).HasColumnName("motivo").HasMaxLength(SupressaoDeDestinatario.TamanhoMaximoDoMotivo);
        b.Property(x => x.CanalDoAutor).HasColumnName("canal_do_autor").HasMaxLength(Dante.Domain.Execucoes.Execucao.TamanhoMaximoDoCanal);
        b.Property(x => x.IdDoAutor).HasColumnName("id_do_autor");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.HasIndex(x => new { x.Canal, x.Destinatario }).IsUnique();
    }
}
