using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    // #425 (AD-109): versões de artefato das execuções. Só metadados (o conteúdo fica no diretório privado do host, pelo
    // SHA-256). Um trigger recusa UPDATE (a versão é imutável) e confere, no INSERT, que etapa, dono, canal e demanda são os
    // da execução. DELETE fica para a limpeza administrativa explícita.
    /// <inheritdoc />
    public partial class ArtefatosVersionados : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "artefatos",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_execucao = table.Column<Guid>(type: "uuid", nullable: false),
                    id_etapa = table.Column<Guid>(type: "uuid", nullable: false),
                    id_demanda = table.Column<Guid>(type: "uuid", nullable: true),
                    id_versao_do_agente = table.Column<Guid>(type: "uuid", nullable: true),
                    numero_da_sessao = table.Column<long>(type: "bigint", nullable: false),
                    canal_do_dono = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    id_do_dono = table.Column<long>(type: "bigint", nullable: false),
                    nome = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    numero_da_versao = table.Column<int>(type: "integer", nullable: false),
                    tipo_de_midia = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    tamanho = table.Column<long>(type: "bigint", nullable: false),
                    sha256 = table.Column<string>(type: "character(64)", fixedLength: true, nullable: false),
                    criado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_artefatos", x => x.id);
                    table.CheckConstraint("ck_artefatos_hash", "sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_artefatos_nome", "nome ~ '^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$' AND position('..' in nome) = 0");
                    table.CheckConstraint("ck_artefatos_sessao_positiva", "numero_da_sessao > 0");
                    table.CheckConstraint("ck_artefatos_tipo_e_tamanho", "tamanho > 0 AND ((tipo_de_midia = 'text/markdown' AND tamanho <= 1048576 AND lower(nome) LIKE '%.md') OR (tipo_de_midia = 'text/plain' AND tamanho <= 1048576 AND lower(nome) LIKE '%.txt') OR (tipo_de_midia = 'text/csv' AND tamanho <= 4194304 AND lower(nome) LIKE '%.csv') OR (tipo_de_midia = 'text/tab-separated-values' AND tamanho <= 4194304 AND lower(nome) LIKE '%.tsv') OR (tipo_de_midia = 'application/json' AND tamanho <= 2097152 AND lower(nome) LIKE '%.json') OR (tipo_de_midia = 'text/html' AND tamanho <= 2097152 AND lower(nome) LIKE '%.html'))");
                    table.CheckConstraint("ck_artefatos_versao_positiva", "numero_da_versao > 0");
                    table.ForeignKey(
                        name: "FK_artefatos_demandas_id_demanda",
                        column: x => x.id_demanda,
                        principalSchema: "orquestracao",
                        principalTable: "demandas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_artefatos_etapas_da_execucao_id_etapa",
                        column: x => x.id_etapa,
                        principalSchema: "orquestracao",
                        principalTable: "etapas_da_execucao",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_artefatos_execucoes_id_execucao",
                        column: x => x.id_execucao,
                        principalSchema: "orquestracao",
                        principalTable: "execucoes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_artefatos_versoes_de_agente_id_versao_do_agente",
                        column: x => x.id_versao_do_agente,
                        principalSchema: "orquestracao",
                        principalTable: "versoes_de_agente",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_artefatos_canal_do_dono_id_do_dono_criado_em",
                schema: "orquestracao",
                table: "artefatos",
                columns: new[] { "canal_do_dono", "id_do_dono", "criado_em" });

            migrationBuilder.CreateIndex(
                name: "IX_artefatos_id_demanda",
                schema: "orquestracao",
                table: "artefatos",
                column: "id_demanda");

            migrationBuilder.CreateIndex(
                name: "IX_artefatos_id_etapa",
                schema: "orquestracao",
                table: "artefatos",
                column: "id_etapa");

            migrationBuilder.CreateIndex(
                name: "IX_artefatos_id_execucao_nome_numero_da_versao",
                schema: "orquestracao",
                table: "artefatos",
                columns: new[] { "id_execucao", "nome", "numero_da_versao" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_artefatos_id_versao_do_agente",
                schema: "orquestracao",
                table: "artefatos",
                column: "id_versao_do_agente");

            migrationBuilder.CreateIndex(
                name: "IX_artefatos_sha256",
                schema: "orquestracao",
                table: "artefatos",
                column: "sha256");

            migrationBuilder.Sql("""
                CREATE FUNCTION orquestracao.artefatos_conferir() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                    execucao orquestracao.execucoes%ROWTYPE;
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        RAISE EXCEPTION 'versão de artefato é imutável' USING ERRCODE = 'restrict_violation';
                    END IF;
                    SELECT * INTO execucao FROM orquestracao.execucoes WHERE id = NEW.id_execucao;
                    IF NOT FOUND OR execucao.canal <> NEW.canal_do_dono OR execucao.id_do_usuario_no_canal <> NEW.id_do_dono
                       OR execucao.id_demanda IS DISTINCT FROM NEW.id_demanda THEN
                        RAISE EXCEPTION 'o artefato não é da execução informada' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM orquestracao.etapas_da_execucao
                                   WHERE id = NEW.id_etapa AND id_execucao = NEW.id_execucao) THEN
                        RAISE EXCEPTION 'a etapa não é da execução do artefato' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER tg_artefatos_conferir BEFORE INSERT OR UPDATE ON orquestracao.artefatos
                    FOR EACH ROW EXECUTE FUNCTION orquestracao.artefatos_conferir();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS tg_artefatos_conferir ON orquestracao.artefatos;
                DROP FUNCTION IF EXISTS orquestracao.artefatos_conferir();
                """);

            migrationBuilder.DropTable(
                name: "artefatos",
                schema: "orquestracao");
        }
    }
}
