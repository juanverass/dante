using Dante.Domain.Catalogo;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Catalogo;

// Skills (AD-115) no schema catalogo. Nome único; triggers da migration recusam trocá-lo, remover a skill e apontar a
// versão ativa para algo sem decisão de ativação gravada para aquela versão.
public sealed class SkillDbMapping : EntidadeConfiguration<Skill>
{
    public override void Configure(EntityTypeBuilder<Skill> b)
    {
        base.Configure(b);
        b.ToTable("skills", t =>
        {
            t.HasCheckConstraint("ck_skills_nome", "nome ~ '^[a-z][a-z0-9-]{1,63}$'");
            t.HasCheckConstraint("ck_skills_estado", $"estado BETWEEN {(int)EstadoDaSkill.Inativa} AND {(int)EstadoDaSkill.Desativada}");
            t.HasCheckConstraint("ck_skills_versao_atual", "numero_da_versao_atual >= 0");
            t.HasCheckConstraint("ck_skills_versao_ativa",
                "(id_versao_ativa IS NULL) = (numero_da_versao_ativa IS NULL) AND " +
                "(numero_da_versao_ativa IS NULL OR numero_da_versao_ativa BETWEEN 1 AND numero_da_versao_atual)");
            // Ativa ou desativada só depois de uma ativação; inativa nunca tem versão ativa.
            t.HasCheckConstraint("ck_skills_estado_e_versao_ativa",
                $"(estado = {(int)EstadoDaSkill.Inativa}) = (id_versao_ativa IS NULL)");
        });
        b.Property(x => x.Nome).HasColumnName("nome").HasMaxLength(Skill.TamanhoMaximoDoNome);
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.IdVersaoAtual).HasColumnName("id_versao_atual");
        b.Property(x => x.NumeroDaVersaoAtual).HasColumnName("numero_da_versao_atual");
        b.Property(x => x.IdVersaoAtiva).HasColumnName("id_versao_ativa");
        b.Property(x => x.NumeroDaVersaoAtiva).HasColumnName("numero_da_versao_ativa");
        b.Property(x => x.IdDoCriador).HasColumnName("id_do_criador");
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.Property(x => x.AtualizadaEm).HasColumnName("atualizada_em");
        b.Ignore(x => x.Disponivel);
        b.HasIndex(x => x.Nome).IsUnique();
    }
}
