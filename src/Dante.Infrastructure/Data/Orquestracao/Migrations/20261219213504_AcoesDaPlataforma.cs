using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    /// <inheritdoc />
    public partial class AcoesDaPlataforma : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_aprovacoes_de_acao_acao",
                schema: "orquestracao",
                table: "aprovacoes_de_acao");

            migrationBuilder.AddCheckConstraint(
                name: "ck_aprovacoes_de_acao_acao",
                schema: "orquestracao",
                table: "aprovacoes_de_acao",
                sql: "(acao, risco) IN (('dante.entregar_artefato_do_roteiro', 1), ('github.reivindicar_issue', 2), ('github.publicar_branch', 2), ('github.abrir_pull_request', 2), ('github.comentar_revisao', 2), ('github.encaminhar_para_revisao', 2), ('github.disparar_ci', 2), ('github.atualizar_branch', 2), ('mensagem.enviar', 2), ('conector.executar', 2), ('planilha.escrever', 2))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_aprovacoes_de_acao_acao",
                schema: "orquestracao",
                table: "aprovacoes_de_acao");

            migrationBuilder.AddCheckConstraint(
                name: "ck_aprovacoes_de_acao_acao",
                schema: "orquestracao",
                table: "aprovacoes_de_acao",
                sql: "(acao, risco) IN (('dante.entregar_artefato_do_roteiro', 1), ('github.reivindicar_issue', 2), ('github.publicar_branch', 2), ('github.abrir_pull_request', 2), ('github.comentar_revisao', 2), ('github.encaminhar_para_revisao', 2), ('github.disparar_ci', 2), ('github.atualizar_branch', 2))");
        }
    }
}
