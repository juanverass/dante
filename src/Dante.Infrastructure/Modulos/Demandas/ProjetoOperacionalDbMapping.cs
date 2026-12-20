using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Demandas;

// Projetos operacionais (AD-103) no schema da orquestração. A chave é única entre todos, arquivados inclusive; o trigger
// da migration recusa remover, trocar chave ou dono, mudar um arquivado e arquivar com demanda em aberto.
public sealed class ProjetoOperacionalDbMapping : EntidadeConfiguration<ProjetoOperacional>
{
    public override void Configure(EntityTypeBuilder<ProjetoOperacional> b)
    {
        base.Configure(b);
        b.ToTable("projetos_operacionais", t =>
        {
            t.HasCheckConstraint("ck_projetos_operacionais_chave", "chave ~ '^[a-z][a-z0-9-]{1,30}$'");
            t.HasCheckConstraint("ck_projetos_operacionais_estado", "estado BETWEEN 0 AND 1");
            t.HasCheckConstraint("ck_projetos_operacionais_participantes", "cardinality(grupos) + cardinality(agentes) >= 1");
            t.HasCheckConstraint("ck_projetos_operacionais_brain", "id_projeto_do_brain IS NULL OR id_espaco_do_brain IS NOT NULL");
        });
        b.Property(x => x.Chave).HasColumnName("chave").HasMaxLength(ProjetoOperacional.TamanhoMaximoDaChave);
        b.Property(x => x.Nome).HasColumnName("nome").HasMaxLength(ProjetoOperacional.TamanhoMaximoDoNome);
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.CanalDoDono).HasColumnName("canal_do_dono").HasMaxLength(Execucao.TamanhoMaximoDoCanal);
        b.Property(x => x.IdDoDono).HasColumnName("id_do_dono");
        b.Property(x => x.AliasesDeRepositorio).HasColumnName("aliases_de_repositorio").HasColumnType("text[]");
        b.Property(x => x.Grupos).HasColumnName("grupos").HasColumnType("text[]");
        b.Property(x => x.Agentes).HasColumnName("agentes").HasColumnType("text[]");
        b.Property(x => x.IdEspacoDoBrain).HasColumnName("id_espaco_do_brain");
        b.Property(x => x.IdProjetoDoBrain).HasColumnName("id_projeto_do_brain");
        b.Property(x => x.CriadoEm).HasColumnName("criado_em");
        b.Property(x => x.AtualizadoEm).HasColumnName("atualizado_em");
        b.Ignore(x => x.AceitaDemandas);
        b.HasIndex(x => x.Chave).IsUnique();
        b.HasIndex(x => new { x.CanalDoDono, x.IdDoDono });
    }
}
