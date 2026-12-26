using Dante.Domain.Execucoes;
using Dante.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dante.Infrastructure.Modulos.Execucoes;

// Marcos da operação contínua (#478, AD-153). Tabela nova e só de acréscimo: o trigger (migration MarcosDaEsteira) recusa UPDATE e
// DELETE. Sem chave estrangeira: o marco sobrevive a qualquer limpeza futura do resto e não muda nenhuma tabela existente.
public sealed class MarcoDaEsteiraDbMapping : EntidadeConfiguration<MarcoDaEsteira>
{
    public override void Configure(EntityTypeBuilder<MarcoDaEsteira> b)
    {
        base.Configure(b);
        b.ToTable("marcos_da_esteira", t =>
        {
            t.HasCheckConstraint("ck_marcos_da_esteira_tipo", $"tipo BETWEEN 0 AND {(int)TipoDeMarcoDaEsteira.CiVerde}");
            t.HasCheckConstraint("ck_marcos_da_esteira_motivo",
                // Os motivos só do relatório (outro provedor e os seguintes) nunca são gravados.
                $"motivo IS NULL OR motivo BETWEEN 0 AND {(int)MotivoDaOciosidade.OutroProvedor - 1}");
            t.HasCheckConstraint("ck_marcos_da_esteira_estados", $"(de IS NULL OR de BETWEEN 0 AND {(int)EstadoDaIssueDaEsteira.Encerrada}) AND " +
                $"(para IS NULL OR para BETWEEN 0 AND {(int)EstadoDaIssueDaEsteira.Encerrada}) AND " +
                $"(origem IS NULL OR origem BETWEEN 0 AND {(int)OrigemDaTransicao.TrocaDeAutorizacao})");
            // Cada tipo com o que o identifica: o relatório nunca encontra um marco que não sabe a quem atribuir.
            t.HasCheckConstraint("ck_marcos_da_esteira_dono",
                $"(tipo IN ({(int)TipoDeMarcoDaEsteira.WorkerIniciado}, {(int)TipoDeMarcoDaEsteira.WorkerAtivo}, " +
                $"{(int)TipoDeMarcoDaEsteira.WorkerEncerrado}) AND boot IS NOT NULL) OR " +
                $"(tipo = {(int)TipoDeMarcoDaEsteira.Capacidade} AND boot IS NOT NULL AND provedores IS NOT NULL AND valor >= 0 AND " +
                "(reserva IS NULL OR reserva BETWEEN 0 AND valor)) OR " +
                $"(tipo = {(int)TipoDeMarcoDaEsteira.MotivoDaSelecao} AND alias IS NOT NULL AND motivo IS NOT NULL) OR " +
                $"(tipo = {(int)TipoDeMarcoDaEsteira.EsperaDaIssue} AND id_issue_da_esteira IS NOT NULL AND motivo IS NOT NULL) OR " +
                $"(tipo = {(int)TipoDeMarcoDaEsteira.IssueTransitou} AND id_issue_da_esteira IS NOT NULL AND para IS NOT NULL) OR " +
                $"(tipo = {(int)TipoDeMarcoDaEsteira.CiVerde} AND id_issue_da_esteira IS NOT NULL AND pull_request > 0 AND head IS NOT NULL)");
        });
        b.Property(x => x.Tipo).HasColumnName("tipo");
        b.Property(x => x.Quando).HasColumnName("quando");
        b.Property(x => x.Boot).HasColumnName("boot");
        b.Property(x => x.Alias).HasColumnName("alias").HasMaxLength(MarcoDaEsteira.TamanhoMaximoDoAlias);
        b.Property(x => x.IdAutorizacao).HasColumnName("id_autorizacao");
        b.Property(x => x.IdIssueDaEsteira).HasColumnName("id_issue_da_esteira");
        b.Property(x => x.Issue).HasColumnName("issue");
        b.Property(x => x.PullRequest).HasColumnName("pull_request");
        b.Property(x => x.Provedores).HasColumnName("provedores");
        b.Property(x => x.Motivo).HasColumnName("motivo");
        b.Property(x => x.ComTrabalho).HasColumnName("com_trabalho");
        b.Property(x => x.De).HasColumnName("de");
        b.Property(x => x.Para).HasColumnName("para");
        b.Property(x => x.Origem).HasColumnName("origem");
        b.Property(x => x.Valor).HasColumnName("valor");
        b.Property(x => x.Reserva).HasColumnName("reserva");
        b.Property(x => x.Head).HasColumnName("head").HasMaxLength(64);
        b.HasIndex(x => x.Quando);
        b.HasIndex(x => new { x.Tipo, x.Quando });
        b.HasIndex(x => new { x.Tipo, x.Alias, x.Quando });
        b.HasIndex(x => new { x.Tipo, x.IdIssueDaEsteira, x.Quando });
        b.HasIndex(x => new { x.Alias, x.PullRequest, x.Head })
            .HasFilter($"tipo = {(int)TipoDeMarcoDaEsteira.CiVerde}").IsUnique().HasDatabaseName("ux_marcos_da_esteira_ci_verde");
    }
}
