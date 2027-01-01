using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Comunicacao;

// Limites de envio (#429, AD-127): um por projeto, travado (FOR UPDATE) a cada reserva.
public sealed class LimiteDeEnvioDbMapping : EntidadeConfiguration<LimiteDeEnvio>
{
    public override void Configure(EntityTypeBuilder<LimiteDeEnvio> b)
    {
        base.Configure(b);
        b.ToTable("limites_de_envio", t => t.HasCheckConstraint("ck_limites_de_envio_faixas",
            $"maximo_por_dia BETWEEN 1 AND {LimiteDeEnvio.MaximoPorDiaPermitido} AND " +
            "maximo_por_destinatario_por_dia BETWEEN 1 AND maximo_por_dia"));
        b.Property(x => x.IdProjeto).HasColumnName("id_projeto");
        b.Property(x => x.MaximoPorDia).HasColumnName("maximo_por_dia");
        b.Property(x => x.MaximoPorDestinatarioPorDia).HasColumnName("maximo_por_destinatario_por_dia");
        b.Property(x => x.IdDoAutor).HasColumnName("id_do_autor");
        b.Property(x => x.AtualizadoEm).HasColumnName("atualizado_em");
        b.HasIndex(x => x.IdProjeto).IsUnique();
    }
}
