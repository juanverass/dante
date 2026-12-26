using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    /// <inheritdoc />
    public partial class MarcosDaEsteira : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "marcos_da_esteira",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tipo = table.Column<int>(type: "integer", nullable: false),
                    quando = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    boot = table.Column<Guid>(type: "uuid", nullable: true),
                    alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    id_autorizacao = table.Column<Guid>(type: "uuid", nullable: true),
                    id_issue_da_esteira = table.Column<Guid>(type: "uuid", nullable: true),
                    issue = table.Column<int>(type: "integer", nullable: true),
                    pull_request = table.Column<int>(type: "integer", nullable: true),
                    provedores = table.Column<int>(type: "integer", nullable: true),
                    motivo = table.Column<int>(type: "integer", nullable: true),
                    com_trabalho = table.Column<bool>(type: "boolean", nullable: true),
                    de = table.Column<int>(type: "integer", nullable: true),
                    para = table.Column<int>(type: "integer", nullable: true),
                    origem = table.Column<int>(type: "integer", nullable: true),
                    valor = table.Column<int>(type: "integer", nullable: true),
                    reserva = table.Column<int>(type: "integer", nullable: true),
                    head = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marcos_da_esteira", x => x.id);
                    table.CheckConstraint("ck_marcos_da_esteira_dono", "(tipo IN (0, 1, 2) AND boot IS NOT NULL) OR (tipo = 3 AND boot IS NOT NULL AND provedores IS NOT NULL AND valor >= 0 AND (reserva IS NULL OR reserva BETWEEN 0 AND valor)) OR (tipo = 4 AND alias IS NOT NULL AND motivo IS NOT NULL) OR (tipo = 5 AND id_issue_da_esteira IS NOT NULL AND motivo IS NOT NULL) OR (tipo = 6 AND id_issue_da_esteira IS NOT NULL AND para IS NOT NULL) OR (tipo = 7 AND id_issue_da_esteira IS NOT NULL AND pull_request > 0 AND head IS NOT NULL)");
                    table.CheckConstraint("ck_marcos_da_esteira_estados", "(de IS NULL OR de BETWEEN 0 AND 3) AND (para IS NULL OR para BETWEEN 0 AND 3) AND (origem IS NULL OR origem BETWEEN 0 AND 2)");
                    table.CheckConstraint("ck_marcos_da_esteira_motivo", "motivo IS NULL OR motivo BETWEEN 0 AND 23");
                    table.CheckConstraint("ck_marcos_da_esteira_tipo", "tipo BETWEEN 0 AND 7");
                });

            migrationBuilder.CreateIndex(
                name: "IX_marcos_da_esteira_quando",
                schema: "orquestracao",
                table: "marcos_da_esteira",
                column: "quando");

            migrationBuilder.CreateIndex(
                name: "IX_marcos_da_esteira_tipo_alias_quando",
                schema: "orquestracao",
                table: "marcos_da_esteira",
                columns: new[] { "tipo", "alias", "quando" });

            migrationBuilder.CreateIndex(
                name: "IX_marcos_da_esteira_tipo_id_issue_da_esteira_quando",
                schema: "orquestracao",
                table: "marcos_da_esteira",
                columns: new[] { "tipo", "id_issue_da_esteira", "quando" });

            migrationBuilder.CreateIndex(
                name: "IX_marcos_da_esteira_tipo_quando",
                schema: "orquestracao",
                table: "marcos_da_esteira",
                columns: new[] { "tipo", "quando" });

            migrationBuilder.CreateIndex(
                name: "ux_marcos_da_esteira_ci_verde",
                schema: "orquestracao",
                table: "marcos_da_esteira",
                columns: new[] { "alias", "pull_request", "head" },
                unique: true,
                filter: "tipo = 7");

            // Só de acréscimo (#478, AD-153), como eventos_da_autorizacao: nada existente é alterado, convertido ou apagado.
            migrationBuilder.Sql("""
                CREATE FUNCTION orquestracao.proteger_marco_da_esteira() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'marcos da esteira só são acrescentados' USING ERRCODE = 'restrict_violation';
                END $$;
                CREATE TRIGGER trg_marcos_da_esteira_protegidos BEFORE UPDATE OR DELETE ON orquestracao.marcos_da_esteira
                    FOR EACH ROW EXECUTE FUNCTION orquestracao.proteger_marco_da_esteira();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Remove só o que esta migration criou: o trigger, a função e a tabela nova com os marcos dela.
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_marcos_da_esteira_protegidos ON orquestracao.marcos_da_esteira;
                DROP FUNCTION IF EXISTS orquestracao.proteger_marco_da_esteira();
                """);

            migrationBuilder.DropTable(
                name: "marcos_da_esteira",
                schema: "orquestracao");
        }
    }
}
