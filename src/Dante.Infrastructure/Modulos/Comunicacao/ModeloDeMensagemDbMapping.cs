using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Comunicacao;

// Modelos de mensagem (#429, AD-127) no schema comunicacao. (projeto, nome) único; triggers da migration recusam trocar projeto,
// nome ou canal, remover o modelo e apontar a versão ativa para outra coisa que a versão gravada com aquele hash.
public sealed class ModeloDeMensagemDbMapping : EntidadeConfiguration<ModeloDeMensagem>
{
    public override void Configure(EntityTypeBuilder<ModeloDeMensagem> b)
    {
        base.Configure(b);
        b.ToTable("modelos_de_mensagem", t =>
        {
            t.HasCheckConstraint("ck_modelos_de_mensagem_nome", $"nome ~ '^[a-z][a-z0-9-]{{1,63}}$' AND nome <> '{ModeloDeMensagem.NomeDoTextoLivre}'");
            t.HasCheckConstraint("ck_modelos_de_mensagem_canal", "canal ~ '^[a-z][a-z0-9_-]{1,49}$'");
            t.HasCheckConstraint("ck_modelos_de_mensagem_estado",
                $"estado BETWEEN {(int)EstadoDoModeloDeMensagem.Inativo} AND {(int)EstadoDoModeloDeMensagem.Desativado}");
            t.HasCheckConstraint("ck_modelos_de_mensagem_versao_atual", "numero_da_versao_atual >= 0");
            t.HasCheckConstraint("ck_modelos_de_mensagem_versao_ativa",
                "(id_versao_ativa IS NULL) = (numero_da_versao_ativa IS NULL) AND (id_versao_ativa IS NULL) = (hash_ativo IS NULL) AND " +
                "(id_versao_ativa IS NULL) = (ativado_em IS NULL) AND (id_versao_ativa IS NULL) = (id_do_ativador IS NULL) AND " +
                "(numero_da_versao_ativa IS NULL OR numero_da_versao_ativa BETWEEN 1 AND numero_da_versao_atual) AND " +
                "(hash_ativo IS NULL OR hash_ativo ~ '^[0-9a-f]{64}$')");
            t.HasCheckConstraint("ck_modelos_de_mensagem_estado_e_versao_ativa",
                $"(estado = {(int)EstadoDoModeloDeMensagem.Inativo}) = (id_versao_ativa IS NULL)");
        });
        b.Property(x => x.IdProjeto).HasColumnName("id_projeto");
        b.Property(x => x.Nome).HasColumnName("nome").HasMaxLength(ModeloDeMensagem.TamanhoMaximoDoNome);
        b.Property(x => x.Canal).HasColumnName("canal").HasMaxLength(ModeloDeMensagem.TamanhoMaximoDoCanal);
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.IdVersaoAtual).HasColumnName("id_versao_atual");
        b.Property(x => x.NumeroDaVersaoAtual).HasColumnName("numero_da_versao_atual");
        b.Property(x => x.IdVersaoAtiva).HasColumnName("id_versao_ativa");
        b.Property(x => x.NumeroDaVersaoAtiva).HasColumnName("numero_da_versao_ativa");
        b.Property(x => x.HashAtivo).HasColumnName("hash_ativo").HasMaxLength(VersaoDoModeloDeMensagem.TamanhoDoHash).IsFixedLength();
        b.Property(x => x.IdDoAtivador).HasColumnName("id_do_ativador");
        b.Property(x => x.AtivadoEm).HasColumnName("ativado_em");
        b.Property(x => x.IdDoCriador).HasColumnName("id_do_criador");
        b.Property(x => x.CriadoEm).HasColumnName("criado_em");
        b.Property(x => x.AtualizadoEm).HasColumnName("atualizado_em");
        b.HasIndex(x => new { x.IdProjeto, x.Nome }).IsUnique();
    }
}
