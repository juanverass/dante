using Dante.Domain.Artefatos;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Artefatos;

// Versões de artefato (#425, AD-109): imutáveis (o trigger da migration recusa UPDATE), uma por (execução, nome, versão).
// O conteúdo não está aqui: só o SHA-256 e o tamanho, conferidos a cada leitura do diretório privado do host.
public sealed class ArtefatoDbMapping : EntidadeConfiguration<Artefato>
{
    public override void Configure(EntityTypeBuilder<Artefato> b)
    {
        base.Configure(b);
        b.ToTable("artefatos", t =>
        {
            t.HasCheckConstraint("ck_artefatos_versao_positiva", "numero_da_versao > 0");
            t.HasCheckConstraint("ck_artefatos_sessao_positiva", "numero_da_sessao > 0");
            t.HasCheckConstraint("ck_artefatos_hash", "sha256 ~ '^[0-9a-f]{64}$'");
            // A lista fechada de tipos e tamanhos (TiposDeArtefato) repetida no banco.
            t.HasCheckConstraint("ck_artefatos_tipo_e_tamanho", "tamanho > 0 AND (" + string.Join(" OR ",
                TiposDeArtefato.Aceitos.Select(tipo => $"(tipo_de_midia = '{tipo.TipoDeMidia}' AND tamanho <= {tipo.TamanhoMaximo} " +
                    $"AND lower(nome) LIKE '%{tipo.Extensao}')")) + ")");
            t.HasCheckConstraint("ck_artefatos_nome", "nome ~ '^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$' AND position('..' in nome) = 0");
        });
        b.Property(x => x.IdExecucao).HasColumnName("id_execucao");
        b.Property(x => x.IdEtapa).HasColumnName("id_etapa");
        b.Property(x => x.IdDemanda).HasColumnName("id_demanda");
        b.Property(x => x.IdVersaoDoAgente).HasColumnName("id_versao_do_agente");
        b.Property(x => x.NumeroDaSessao).HasColumnName("numero_da_sessao");
        b.Property(x => x.CanalDoDono).HasColumnName("canal_do_dono").HasMaxLength(Execucao.TamanhoMaximoDoCanal);
        b.Property(x => x.IdDoDono).HasColumnName("id_do_dono");
        b.Property(x => x.Nome).HasColumnName("nome").HasMaxLength(Artefato.TamanhoMaximoDoNome);
        b.Property(x => x.NumeroDaVersao).HasColumnName("numero_da_versao");
        b.Property(x => x.TipoDeMidia).HasColumnName("tipo_de_midia").HasMaxLength(64);
        b.Property(x => x.Tamanho).HasColumnName("tamanho");
        b.Property(x => x.Sha256).HasColumnName("sha256").HasColumnType("character(64)").IsFixedLength();
        b.Property(x => x.CriadoEm).HasColumnName("criado_em");
        b.HasOne<Execucao>().WithMany().HasForeignKey(x => x.IdExecucao).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<EtapaDaExecucao>().WithMany().HasForeignKey(x => x.IdEtapa).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Dante.Domain.Demandas.Demanda>().WithMany().HasForeignKey(x => x.IdDemanda).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Dante.Domain.Agentes.VersaoDoAgente>().WithMany().HasForeignKey(x => x.IdVersaoDoAgente)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.IdExecucao, x.Nome, x.NumeroDaVersao }).IsUnique();
        b.HasIndex(x => new { x.CanalDoDono, x.IdDoDono, x.CriadoEm });
        b.HasIndex(x => x.Sha256);
    }
}
