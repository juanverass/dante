using Dante.Domain.Conversas;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Conversas;

// Mensagens das conversas (AD-122). A sequência é única por conversa; a chave do dono também; a resposta é única por
// mensagem respondida, então reenviar com a mesma chave nunca grava segunda resposta. Excluir a conversa apaga as mensagens
// (FK no mesmo schema, em cascata).
public sealed class MensagemDaConversaDbMapping : EntidadeConfiguration<MensagemDaConversa>
{
    public override void Configure(EntityTypeBuilder<MensagemDaConversa> b)
    {
        base.Configure(b);
        b.ToTable("mensagens_das_conversas", t =>
        {
            t.HasCheckConstraint("ck_mensagens_das_conversas_autor",
                $"autor BETWEEN {(int)AutorDaMensagem.Dono} AND {(int)AutorDaMensagem.Agente}");
            t.HasCheckConstraint("ck_mensagens_das_conversas_sequencia", "sequencia >= 1");
            // Só a mensagem do dono tem chave; só a do agente responde a uma.
            t.HasCheckConstraint("ck_mensagens_das_conversas_autoria",
                $"(autor = {(int)AutorDaMensagem.Dono} AND chave_de_idempotencia IS NOT NULL AND id_respondida IS NULL) OR " +
                $"(autor = {(int)AutorDaMensagem.Agente} AND chave_de_idempotencia IS NULL AND id_respondida IS NOT NULL)");
            t.HasCheckConstraint("ck_mensagens_das_conversas_texto",
                $"length(texto) BETWEEN 1 AND {MensagemDaConversa.TamanhoMaximoDoTexto}");
        });
        b.Property(x => x.IdConversa).HasColumnName("id_conversa");
        b.Property(x => x.Sequencia).HasColumnName("sequencia");
        b.Property(x => x.Autor).HasColumnName("autor");
        b.Property(x => x.Texto).HasColumnName("texto");
        b.Property(x => x.ChaveDeIdempotencia).HasColumnName("chave_de_idempotencia").HasMaxLength(Conversa.TamanhoMaximoDaChave);
        b.Property(x => x.IdRespondida).HasColumnName("id_respondida");
        b.Property(x => x.Instante).HasColumnName("instante");
        b.HasOne<Conversa>().WithMany().HasForeignKey(x => x.IdConversa).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.IdConversa, x.Sequencia }).IsUnique();
        b.HasIndex(x => new { x.IdConversa, x.ChaveDeIdempotencia }).IsUnique()
            .HasFilter("chave_de_idempotencia IS NOT NULL");
        b.HasIndex(x => x.IdRespondida).IsUnique().HasFilter("id_respondida IS NOT NULL");
    }
}
