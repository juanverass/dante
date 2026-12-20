using Dante.Domain.Automacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Automacao;

// Versões imutáveis de rotina (AD-118): (rotina, número) único e um trigger da migration recusa UPDATE e DELETE. A
// configuração é o JSON canônico em text (jsonb reordenaria as chaves e mudaria o texto do hash); projeto, destinatário
// e tipo do gatilho ficam em colunas só para consulta. Projeto e destinatário são Ids de outros módulos, sem FK (AD-102).
public sealed class VersaoDaRotinaDbMapping : EntidadeConfiguration<VersaoDaRotina>
{
    public override void Configure(EntityTypeBuilder<VersaoDaRotina> b)
    {
        base.Configure(b);
        b.ToTable("versoes_de_rotina", t =>
        {
            t.HasCheckConstraint("ck_versoes_de_rotina_numero_positivo", "numero > 0");
            t.HasCheckConstraint("ck_versoes_de_rotina_hash", "hash_da_configuracao ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_versoes_de_rotina_destinatario",
                $"tipo_do_destinatario BETWEEN {(int)TipoDeDestinatario.Agente} AND {(int)TipoDeDestinatario.Equipe}");
            // O gatilho por evento é reservado (#433).
            t.HasCheckConstraint("ck_versoes_de_rotina_gatilho",
                $"tipo_do_gatilho IN ({(int)TipoDeGatilho.Agenda}, {(int)TipoDeGatilho.Continuo})");
        });
        b.Property(x => x.IdRotina).HasColumnName("id_rotina");
        b.Property(x => x.Numero).HasColumnName("numero");
        b.Property(x => x.Configuracao).HasColumnName("configuracao").HasMaxLength(VersaoDaRotina.TamanhoMaximoDaConfiguracao);
        b.Property(x => x.HashDaConfiguracao).HasColumnName("hash_da_configuracao")
            .HasMaxLength(VersaoDaRotina.TamanhoDoHash).IsFixedLength();
        b.Property(x => x.IdProjetoOperacional).HasColumnName("id_projeto_operacional");
        b.Property(x => x.TipoDoDestinatario).HasColumnName("tipo_do_destinatario");
        b.Property(x => x.IdDestinatario).HasColumnName("id_destinatario");
        b.Property(x => x.TipoDoGatilho).HasColumnName("tipo_do_gatilho");
        b.Property(x => x.IdDoAutor).HasColumnName("id_do_autor");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.Ignore(x => x.Integra);
        b.HasOne<Rotina>().WithMany().HasForeignKey(x => x.IdRotina).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdRotina, x.Numero }).IsUnique();
        b.HasIndex(x => x.IdProjetoOperacional);
        b.HasIndex(x => new { x.TipoDoDestinatario, x.IdDestinatario });
    }
}
