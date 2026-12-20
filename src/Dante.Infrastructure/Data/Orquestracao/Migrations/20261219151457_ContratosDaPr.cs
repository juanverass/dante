using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    /// <inheritdoc />
    public partial class ContratosDaPr : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropCheckConstraint(
                name: "ck_aprovacoes_de_acao_acao",
                schema: "orquestracao",
                table: "aprovacoes_de_acao");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "paralelismo BETWEEN 1 AND 16 AND maximo_de_issues BETWEEN 1 AND 100 AND valida_ate > criada_em AND valida_ate <= criada_em + interval '720 hours' AND cardinality(grupos) >= 1 AND cardinality(acoes) >= 1 AND acoes <@ ARRAY['dante.decidir_artefato', 'dante.entregar_artefato_do_roteiro', 'github.abrir_pull_request', 'github.atualizar_branch', 'github.disparar_ci', 'github.encaminhar_para_revisao', 'github.publicar_branch', 'github.reivindicar_issue']::text[]");

            migrationBuilder.AddCheckConstraint(
                name: "ck_aprovacoes_de_acao_acao",
                schema: "orquestracao",
                table: "aprovacoes_de_acao",
                sql: "(acao, risco) IN (('dante.entregar_artefato_do_roteiro', 1), ('github.reivindicar_issue', 2), ('github.publicar_branch', 2), ('github.abrir_pull_request', 2), ('github.comentar_revisao', 2), ('github.encaminhar_para_revisao', 2), ('github.disparar_ci', 2), ('github.atualizar_branch', 2))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropCheckConstraint(
                name: "ck_aprovacoes_de_acao_acao",
                schema: "orquestracao",
                table: "aprovacoes_de_acao");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "paralelismo BETWEEN 1 AND 16 AND maximo_de_issues BETWEEN 1 AND 100 AND valida_ate > criada_em AND valida_ate <= criada_em + interval '720 hours' AND cardinality(grupos) >= 1 AND cardinality(acoes) >= 1 AND acoes <@ ARRAY['dante.decidir_artefato', 'dante.entregar_artefato_do_roteiro', 'github.abrir_pull_request', 'github.encaminhar_para_revisao', 'github.publicar_branch', 'github.reivindicar_issue']::text[]");

            migrationBuilder.AddCheckConstraint(
                name: "ck_aprovacoes_de_acao_acao",
                schema: "orquestracao",
                table: "aprovacoes_de_acao",
                sql: "(acao, risco) IN (('dante.entregar_artefato_do_roteiro', 1), ('github.reivindicar_issue', 2), ('github.publicar_branch', 2), ('github.abrir_pull_request', 2), ('github.comentar_revisao', 2), ('github.encaminhar_para_revisao', 2))");
        }
    }
}
