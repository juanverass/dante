using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Execucoes;

// Continuidade por cota de um Roteiro (#344): uma por execução (índice único), xmin como as demais (corrida →
// ConflitoDeConcorrenciaException). As listas de saturações e de quem saiu por cota são text[].
public sealed class ContinuidadeDaExecucaoDbMapping : EntidadeConfiguration<ContinuidadeDaExecucao>
{
    public override void Configure(EntityTypeBuilder<ContinuidadeDaExecucao> b)
    {
        base.Configure(b);
        b.ToTable("continuidades_da_execucao", t =>
        {
            t.HasCheckConstraint("ck_continuidades_da_execucao_trocas", "trocas >= 0");
            t.HasCheckConstraint("ck_continuidades_da_execucao_espera",
                $"(estado = {(int)EstadoDaContinuidade.AguardandoCota}) = (aguardando_ate IS NOT NULL)");
        });
        b.Property(x => x.IdExecucao).HasColumnName("id_execucao");
        b.Property(x => x.PapelAtivo).HasColumnName("papel_ativo").HasMaxLength(ConfiguracaoDoGrupo.TamanhoMaximoDoPapel);
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.TrocaPendente).HasColumnName("troca_pendente");
        b.Property(x => x.Trocas).HasColumnName("trocas");
        b.Property(x => x.AguardandoAte).HasColumnName("aguardando_ate");
        b.Property(x => x.Motivo).HasColumnName("motivo").HasMaxLength(ContinuidadeDaExecucao.TamanhoMaximoDoMotivo);
        b.Property(x => x.AtualizadaEm).HasColumnName("atualizada_em");
        b.Ignore(x => x.Saturacoes);
        b.Ignore(x => x.SairamPorCota);
        b.Property<List<string>>("saturacoes").HasField("saturacoes").HasColumnName("saturacoes").HasColumnType("text[]")
            .UsePropertyAccessMode(PropertyAccessMode.Field);
        b.Property<List<string>>("sairamPorCota").HasField("sairamPorCota").HasColumnName("sairam_por_cota")
            .HasColumnType("text[]").UsePropertyAccessMode(PropertyAccessMode.Field);
        b.HasOne<Execucao>().WithOne().HasForeignKey<ContinuidadeDaExecucao>(x => x.IdExecucao).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.IdExecucao).IsUnique();
    }
}
