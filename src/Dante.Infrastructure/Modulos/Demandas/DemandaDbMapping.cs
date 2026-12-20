using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Demandas;

// Demandas (AD-103). A chave de deduplicação é única por projeto: duas gravações concorrentes da mesma chave deixam uma
// linha só. O trigger da migration repete as transições do domínio, confere projeto ativo e dono na criação, só deixa o
// conteúdo mudar em rascunho e só deixa iniciar com as dependências concluídas.
public sealed class DemandaDbMapping : EntidadeConfiguration<Demanda>
{
    public override void Configure(EntityTypeBuilder<Demanda> b)
    {
        base.Configure(b);
        b.ToTable("demandas", t =>
        {
            t.HasCheckConstraint("ck_demandas_numero_positivo", "numero > 0");
            t.HasCheckConstraint("ck_demandas_enums",
                "estado BETWEEN 0 AND 5 AND prioridade BETWEEN 0 AND 3 AND tipo_de_destinatario BETWEEN 0 AND 1 AND " +
                "origem BETWEEN 0 AND 3");
            t.HasCheckConstraint("ck_demandas_hash_do_objetivo", "hash_do_objetivo_original ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_demandas_prazo", "prazo IS NULL OR prazo > criada_em");
            // Fora de Rascunho (e do cancelamento direto dele), sempre com critério de aceite.
            t.HasCheckConstraint("ck_demandas_criterios",
                "estado IN (0, 5) OR cardinality(criterios_de_aceite) >= 1");
            t.HasCheckConstraint("ck_demandas_destinatario", "destinatario ~ '^[a-z][a-z0-9-]{1,30}$'");
        });
        b.Property(x => x.Numero).HasColumnName("numero");
        b.Property(x => x.IdProjeto).HasColumnName("id_projeto");
        b.Property(x => x.CanalDoDono).HasColumnName("canal_do_dono").HasMaxLength(Execucao.TamanhoMaximoDoCanal);
        b.Property(x => x.IdDoDono).HasColumnName("id_do_dono");
        b.Property(x => x.Titulo).HasColumnName("titulo").HasMaxLength(Demanda.TamanhoMaximoDoTitulo);
        b.Property(x => x.Objetivo).HasColumnName("objetivo").HasMaxLength(Demanda.TamanhoMaximoDoObjetivo);
        b.Property(x => x.HashDoObjetivoOriginal).HasColumnName("hash_do_objetivo_original")
            .HasMaxLength(RoteiroDaExecucao.TamanhoDoHash).IsFixedLength();
        b.Property(x => x.CriteriosDeAceite).HasColumnName("criterios_de_aceite").HasColumnType("text[]");
        b.Property(x => x.TipoDeDestinatario).HasColumnName("tipo_de_destinatario");
        b.Property(x => x.Destinatario).HasColumnName("destinatario").HasMaxLength(31);
        b.Property(x => x.Prioridade).HasColumnName("prioridade");
        b.Property(x => x.Prazo).HasColumnName("prazo");
        b.Property(x => x.Origem).HasColumnName("origem");
        b.Property(x => x.ReferenciaDaOrigem).HasColumnName("referencia_da_origem")
            .HasMaxLength(Demanda.TamanhoMaximoDaReferencia);
        b.Property(x => x.ChaveDeDeduplicacao).HasColumnName("chave_de_deduplicacao")
            .HasMaxLength(Demanda.TamanhoMaximoDaChaveDeDeduplicacao);
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.Motivo).HasColumnName("motivo").HasMaxLength(Demanda.TamanhoMaximoDoMotivo);
        b.Property(x => x.CriadaEm).HasColumnName("criada_em");
        b.Property(x => x.AtualizadaEm).HasColumnName("atualizada_em");
        b.Ignore(x => x.Codigo);
        b.Ignore(x => x.Terminal);
        b.HasOne<ProjetoOperacional>().WithMany().HasForeignKey(x => x.IdProjeto).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.Numero).IsUnique();
        b.HasIndex(x => new { x.IdProjeto, x.ChaveDeDeduplicacao }).IsUnique();
        b.HasIndex(x => new { x.CanalDoDono, x.IdDoDono, x.Estado });
    }
}
