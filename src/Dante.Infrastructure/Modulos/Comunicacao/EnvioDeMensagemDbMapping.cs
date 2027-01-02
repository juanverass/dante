using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Comunicacao;

// Livro de envios (#429, AD-127): aprovação única e (canal, chave de idempotência) única. Triggers da migration conferem supressão e
// limites ao reservar (com o limite do projeto travado), só deixam a reserva ir para um desfecho, uma vez, e recusam DELETE.
public sealed class EnvioDeMensagemDbMapping : EntidadeConfiguration<EnvioDeMensagem>
{
    public override void Configure(EntityTypeBuilder<EnvioDeMensagem> b)
    {
        base.Configure(b);
        b.ToTable("envios_de_mensagem", t =>
        {
            t.HasCheckConstraint("ck_envios_de_mensagem_estado",
                $"estado BETWEEN {(int)EstadoDoEnvioDeMensagem.Reservado} AND {(int)EstadoDoEnvioDeMensagem.Incerto}");
            t.HasCheckConstraint("ck_envios_de_mensagem_hash", "hash_do_conteudo ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_envios_de_mensagem_desfecho",
                $"(estado = {(int)EstadoDoEnvioDeMensagem.Reservado}) = (encerrado_em IS NULL) AND " +
                $"(estado = {(int)EstadoDoEnvioDeMensagem.Enviado}) = (prova IS NOT NULL) AND " +
                $"(estado IN ({(int)EstadoDoEnvioDeMensagem.NaoEnviado}, {(int)EstadoDoEnvioDeMensagem.Incerto})) = (motivo IS NOT NULL) AND " +
                "(encerrado_em IS NULL OR encerrado_em >= reservado_em)");
        });
        b.Property(x => x.IdAprovacao).HasColumnName("id_aprovacao");
        b.Property(x => x.IdProjeto).HasColumnName("id_projeto");
        b.Property(x => x.Canal).HasColumnName("canal").HasMaxLength(ModeloDeMensagem.TamanhoMaximoDoCanal);
        b.Property(x => x.Destinatario).HasColumnName("destinatario").HasMaxLength(DestinatarioDaMensagem.TamanhoMaximo);
        b.Property(x => x.ChaveDeIdempotencia).HasColumnName("chave_de_idempotencia").HasMaxLength(EnvioDeMensagem.TamanhoMaximoDaChave);
        b.Property(x => x.HashDoConteudo).HasColumnName("hash_do_conteudo").HasMaxLength(64).IsFixedLength();
        b.Property(x => x.Estado).HasColumnName("estado");
        b.Property(x => x.ReservadoEm).HasColumnName("reservado_em");
        b.Property(x => x.EncerradoEm).HasColumnName("encerrado_em");
        b.Property(x => x.Prova).HasColumnName("prova").HasMaxLength(EnvioDeMensagem.TamanhoMaximoDaProva);
        b.Property(x => x.Motivo).HasColumnName("motivo").HasMaxLength(EnvioDeMensagem.TamanhoMaximoDoMotivo);
        b.HasIndex(x => x.IdAprovacao).IsUnique();
        b.HasIndex(x => new { x.Canal, x.ChaveDeIdempotencia }).IsUnique();
        b.HasIndex(x => new { x.IdProjeto, x.ReservadoEm });
        b.HasIndex(x => new { x.IdProjeto, x.Canal, x.Destinatario, x.ReservadoEm });
    }
}
