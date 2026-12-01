using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    /// <inheritdoc />
    public partial class ContinuidadePorCota : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "continuidade",
                schema: "orquestracao",
                table: "versoes_de_grupo",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "checkpoints_de_continuidade",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_execucao = table.Column<Guid>(type: "uuid", nullable: false),
                    id_etapa = table.Column<Guid>(type: "uuid", nullable: false),
                    id_etapa_de_continuacao = table.Column<Guid>(type: "uuid", nullable: true),
                    numero = table.Column<int>(type: "integer", nullable: false),
                    motivo = table.Column<int>(type: "integer", nullable: false),
                    passo = table.Column<int>(type: "integer", nullable: false),
                    rodada = table.Column<int>(type: "integer", nullable: false),
                    papel_de_origem = table.Column<string>(type: "character varying(31)", maxLength: 31, nullable: true),
                    papel_de_destino = table.Column<string>(type: "character varying(31)", maxLength: 31, nullable: true),
                    id_reserva_de_worktree = table.Column<Guid>(type: "uuid", nullable: true),
                    alias = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    branch = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    sha_base = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    hash_das_alteracoes = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true),
                    arquivos_alterados = table.Column<string[]>(type: "text[]", nullable: false),
                    arquivos_omitidos = table.Column<int>(type: "integer", nullable: false),
                    leituras = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    proxima_acao = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    criado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_checkpoints_de_continuidade", x => x.id);
                    table.CheckConstraint("ck_checkpoints_de_continuidade_arquivos", "cardinality(arquivos_alterados) <= 200 AND arquivos_omitidos >= 0");
                    table.CheckConstraint("ck_checkpoints_de_continuidade_hash", "hash_das_alteracoes IS NULL OR hash_das_alteracoes ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_checkpoints_de_continuidade_numero", "numero > 0 AND rodada >= 0");
                    table.ForeignKey(
                        name: "FK_checkpoints_de_continuidade_etapas_da_execucao_id_etapa_de_~",
                        columns: x => new { x.id_etapa_de_continuacao, x.id_execucao },
                        principalSchema: "orquestracao",
                        principalTable: "etapas_da_execucao",
                        principalColumns: new[] { "id", "id_execucao" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_checkpoints_de_continuidade_etapas_da_execucao_id_etapa_id_~",
                        columns: x => new { x.id_etapa, x.id_execucao },
                        principalSchema: "orquestracao",
                        principalTable: "etapas_da_execucao",
                        principalColumns: new[] { "id", "id_execucao" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_checkpoints_de_continuidade_execucoes_id_execucao",
                        column: x => x.id_execucao,
                        principalSchema: "orquestracao",
                        principalTable: "execucoes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_checkpoints_de_continuidade_reservas_de_worktree_id_reserva~",
                        column: x => x.id_reserva_de_worktree,
                        principalSchema: "orquestracao",
                        principalTable: "reservas_de_worktree",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "continuidades_da_execucao",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_execucao = table.Column<Guid>(type: "uuid", nullable: false),
                    papel_ativo = table.Column<string>(type: "character varying(31)", maxLength: 31, nullable: true),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    troca_pendente = table.Column<bool>(type: "boolean", nullable: false),
                    trocas = table.Column<int>(type: "integer", nullable: false),
                    aguardando_ate = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    motivo = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    atualizada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                    sairam_por_cota = table.Column<List<string>>(type: "text[]", nullable: false),
                    saturacoes = table.Column<List<string>>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_continuidades_da_execucao", x => x.id);
                    table.CheckConstraint("ck_continuidades_da_execucao_espera", "(estado = 1) = (aguardando_ate IS NOT NULL)");
                    table.CheckConstraint("ck_continuidades_da_execucao_trocas", "trocas >= 0");
                    table.ForeignKey(
                        name: "FK_continuidades_da_execucao_execucoes_id_execucao",
                        column: x => x.id_execucao,
                        principalSchema: "orquestracao",
                        principalTable: "execucoes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_versoes_de_grupo_continuidade",
                schema: "orquestracao",
                table: "versoes_de_grupo",
                sql: "continuidade IS NULL OR modo = 0");

            migrationBuilder.CreateIndex(
                name: "IX_checkpoints_de_continuidade_id_etapa_de_continuacao_id_exec~",
                schema: "orquestracao",
                table: "checkpoints_de_continuidade",
                columns: new[] { "id_etapa_de_continuacao", "id_execucao" });

            migrationBuilder.CreateIndex(
                name: "IX_checkpoints_de_continuidade_id_etapa_id_execucao",
                schema: "orquestracao",
                table: "checkpoints_de_continuidade",
                columns: new[] { "id_etapa", "id_execucao" });

            migrationBuilder.CreateIndex(
                name: "IX_checkpoints_de_continuidade_id_execucao_numero",
                schema: "orquestracao",
                table: "checkpoints_de_continuidade",
                columns: new[] { "id_execucao", "numero" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_checkpoints_de_continuidade_id_reserva_de_worktree",
                schema: "orquestracao",
                table: "checkpoints_de_continuidade",
                column: "id_reserva_de_worktree");

            migrationBuilder.CreateIndex(
                name: "IX_continuidades_da_execucao_id_execucao",
                schema: "orquestracao",
                table: "continuidades_da_execucao",
                column: "id_execucao",
                unique: true);

            // Checkpoint de continuidade (#344) é registro de handoff: imutável, como vereditos e participantes.
            migrationBuilder.Sql("""
                CREATE FUNCTION orquestracao.recusar_alteracao_de_checkpoint_de_continuidade() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'checkpoints de continuidade são imutáveis' USING ERRCODE = 'restrict_violation';
                END $$;
                CREATE TRIGGER trg_checkpoints_de_continuidade_imutaveis
                    BEFORE UPDATE OR DELETE ON orquestracao.checkpoints_de_continuidade
                    FOR EACH ROW EXECUTE FUNCTION orquestracao.recusar_alteracao_de_checkpoint_de_continuidade();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_checkpoints_de_continuidade_imutaveis ON orquestracao.checkpoints_de_continuidade;
                DROP FUNCTION IF EXISTS orquestracao.recusar_alteracao_de_checkpoint_de_continuidade();
                """);
            migrationBuilder.DropTable(
                name: "checkpoints_de_continuidade",
                schema: "orquestracao");

            migrationBuilder.DropTable(
                name: "continuidades_da_execucao",
                schema: "orquestracao");

            migrationBuilder.DropCheckConstraint(
                name: "ck_versoes_de_grupo_continuidade",
                schema: "orquestracao",
                table: "versoes_de_grupo");

            migrationBuilder.DropColumn(
                name: "continuidade",
                schema: "orquestracao",
                table: "versoes_de_grupo");
        }
    }
}
