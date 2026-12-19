using Dante.Domain.Execucoes;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Execucoes;

// O que o dono fez com cada autorização (#480, AD-154). O trigger (migration OperacaoPermanente) recusa UPDATE e DELETE.
public sealed class EventoDaAutorizacaoDbMapping : EntidadeConfiguration<EventoDaAutorizacao>
{
    public override void Configure(EntityTypeBuilder<EventoDaAutorizacao> b)
    {
        base.Configure(b);
        b.ToTable("eventos_da_autorizacao", t => t.HasCheckConstraint("ck_eventos_da_autorizacao_tipo",
            $"tipo BETWEEN 0 AND {(int)TipoDeEventoDaAutorizacao.CapacidadeAlterada}"));
        b.Property(x => x.IdAutorizacao).HasColumnName("id_autorizacao");
        b.Property(x => x.Tipo).HasColumnName("tipo");
        b.Property(x => x.Autor).HasColumnName("autor").HasMaxLength(EventoDaAutorizacao.TamanhoMaximoDoAutor);
        b.Property(x => x.Quando).HasColumnName("quando");
        b.Property(x => x.Detalhe).HasColumnName("detalhe").HasMaxLength(Execucao.TamanhoMaximoDoTexto);
        b.HasOne<AutorizacaoPrevia>().WithMany().HasForeignKey(x => x.IdAutorizacao).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdAutorizacao, x.Quando });
    }
}
