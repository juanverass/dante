using Dante.Domain.Conversas;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Conversas;

// Conversas individuais (AD-122) no schema conversas. Agente e projeto são do ledger: só o Id, sem FK (AD-102).
public sealed class ConversaDbMapping : EntidadeConfiguration<Conversa>
{
    public override void Configure(EntityTypeBuilder<Conversa> b)
    {
        base.Configure(b);
        b.ToTable("conversas", t =>
        {
            t.HasCheckConstraint("ck_conversas_estado",
                $"estado BETWEEN {(int)EstadoDaConversa.Ativa} AND {(int)EstadoDaConversa.Encerrada}");
            t.HasCheckConstraint("ck_conversas_ultima_sequencia", "ultima_sequencia >= 0");
        });
        b.Property(x => x.CanalDoDono).HasColumnName("canal_do_dono").HasMaxLength(Conversa.TamanhoMaximoDoCanal);
        b.Property(x => x.IdDoDono).HasColumnName("id_do_dono");
        b.Property(x => x.IdAgente).HasColumnName("id_agente");
        b.Property(x => x.HandleDoAgente).HasColumnName("handle_do_agente").HasMaxLength(Conversa.TamanhoMaximoDoHandle);
        b.Property(x => x.IdProjeto).HasColumnName("id_projeto");
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.UltimaSequencia).HasColumnName("ultima_sequencia");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.Property(x => x.AtualizadaEm).HasColumnName("atualizada_em");
        b.HasIndex(x => new { x.CanalDoDono, x.IdDoDono, x.AtualizadaEm });
    }
}
