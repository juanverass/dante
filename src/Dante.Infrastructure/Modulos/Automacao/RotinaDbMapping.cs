using Dante.Domain.Automacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Automacao;

// Rotinas (AD-118) no schema automacao. Nome único entre todas, arquivadas inclusive; triggers da migration recusam
// trocá-lo, remover a rotina e apontar a versão ativa para algo sem decisão de ativação gravada para aquela versão.
public sealed class RotinaDbMapping : EntidadeConfiguration<Rotina>
{
    public override void Configure(EntityTypeBuilder<Rotina> b)
    {
        base.Configure(b);
        b.ToTable("rotinas", t =>
        {
            t.HasCheckConstraint("ck_rotinas_nome", "nome ~ '^[a-z][a-z0-9-]{1,30}$'");
            t.HasCheckConstraint("ck_rotinas_estado", $"estado BETWEEN {(int)EstadoDaRotina.Inativa} AND {(int)EstadoDaRotina.Arquivada}");
            t.HasCheckConstraint("ck_rotinas_versao_atual", "numero_da_versao_atual >= 0");
            t.HasCheckConstraint("ck_rotinas_versao_ativa",
                "(id_versao_ativa IS NULL) = (numero_da_versao_ativa IS NULL) AND " +
                "(numero_da_versao_ativa IS NULL OR numero_da_versao_ativa BETWEEN 1 AND numero_da_versao_atual)");
            // Ativa ou pausada só com versão ativada; inativa nunca tem uma.
            t.HasCheckConstraint("ck_rotinas_estado_e_versao_ativa",
                $"(estado = {(int)EstadoDaRotina.Inativa}) = (id_versao_ativa IS NULL) OR estado = {(int)EstadoDaRotina.Arquivada}");
        });
        b.Property(x => x.Nome).HasColumnName("nome").HasMaxLength(Rotina.TamanhoMaximoDoNome);
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.IdVersaoAtual).HasColumnName("id_versao_atual");
        b.Property(x => x.NumeroDaVersaoAtual).HasColumnName("numero_da_versao_atual");
        b.Property(x => x.IdVersaoAtiva).HasColumnName("id_versao_ativa");
        b.Property(x => x.NumeroDaVersaoAtiva).HasColumnName("numero_da_versao_ativa");
        b.Property(x => x.IdDoCriador).HasColumnName("id_do_criador");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.Property(x => x.AtualizadaEm).HasColumnName("atualizada_em");
        b.Ignore(x => x.Disparavel);
        b.HasIndex(x => x.Nome).IsUnique();
        b.HasIndex(x => x.Estado);
    }
}
