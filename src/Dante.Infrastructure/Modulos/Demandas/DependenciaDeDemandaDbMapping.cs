using Dante.Domain.Demandas;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Demandas;

// Dependências entre demandas (AD-103): imutáveis e sem remoção. O trigger da migration confere dono, projetos ativos,
// estados e ciclo, sob uma trava por dono que serializa as arestas concorrentes.
public sealed class DependenciaDeDemandaDbMapping : EntidadeConfiguration<DependenciaDeDemanda>
{
    public override void Configure(EntityTypeBuilder<DependenciaDeDemanda> b)
    {
        base.Configure(b);
        b.ToTable("dependencias_de_demanda", t =>
            t.HasCheckConstraint("ck_dependencias_de_demanda_distintas", "id_demanda <> id_depende_de"));
        b.Property(x => x.IdDemanda).HasColumnName("id_demanda");
        b.Property(x => x.IdDependeDe).HasColumnName("id_depende_de");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.HasOne<Demanda>().WithMany().HasForeignKey(x => x.IdDemanda).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Demanda>().WithMany().HasForeignKey(x => x.IdDependeDe).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdDemanda, x.IdDependeDe }).IsUnique();
        b.HasIndex(x => x.IdDependeDe);
    }
}
