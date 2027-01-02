using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Conversas.Migrations
{
    /// <inheritdoc />
    public partial class ConversasIndividuais : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "conversas");

            migrationBuilder.CreateTable(
                name: "conversas",
                schema: "conversas",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    canal_do_dono = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    id_do_dono = table.Column<long>(type: "bigint", nullable: false),
                    id_agente = table.Column<Guid>(type: "uuid", nullable: false),
                    handle_do_agente = table.Column<string>(type: "character varying(31)", maxLength: 31, nullable: false),
                    id_projeto = table.Column<Guid>(type: "uuid", nullable: true),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    ultima_sequencia = table.Column<long>(type: "bigint", nullable: false),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    atualizada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_conversas", x => x.id);
                    table.CheckConstraint("ck_conversas_estado", "estado BETWEEN 1 AND 2");
                    table.CheckConstraint("ck_conversas_ultima_sequencia", "ultima_sequencia >= 0");
                });

            migrationBuilder.CreateTable(
                name: "mensagens_das_conversas",
                schema: "conversas",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_conversa = table.Column<Guid>(type: "uuid", nullable: false),
                    sequencia = table.Column<long>(type: "bigint", nullable: false),
                    autor = table.Column<int>(type: "integer", nullable: false),
                    texto = table.Column<string>(type: "text", nullable: false),
                    chave_de_idempotencia = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    id_respondida = table.Column<Guid>(type: "uuid", nullable: true),
                    instante = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mensagens_das_conversas", x => x.id);
                    table.CheckConstraint("ck_mensagens_das_conversas_autor", "autor BETWEEN 1 AND 2");
                    table.CheckConstraint("ck_mensagens_das_conversas_autoria", "(autor = 1 AND chave_de_idempotencia IS NOT NULL AND id_respondida IS NULL) OR (autor = 2 AND chave_de_idempotencia IS NULL AND id_respondida IS NOT NULL)");
                    table.CheckConstraint("ck_mensagens_das_conversas_sequencia", "sequencia >= 1");
                    table.CheckConstraint("ck_mensagens_das_conversas_texto", "length(texto) BETWEEN 1 AND 20000");
                    table.ForeignKey(
                        name: "FK_mensagens_das_conversas_conversas_id_conversa",
                        column: x => x.id_conversa,
                        principalSchema: "conversas",
                        principalTable: "conversas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_conversas_canal_do_dono_id_do_dono_atualizada_em",
                schema: "conversas",
                table: "conversas",
                columns: new[] { "canal_do_dono", "id_do_dono", "atualizada_em" });

            migrationBuilder.CreateIndex(
                name: "IX_mensagens_das_conversas_id_conversa_chave_de_idempotencia",
                schema: "conversas",
                table: "mensagens_das_conversas",
                columns: new[] { "id_conversa", "chave_de_idempotencia" },
                unique: true,
                filter: "chave_de_idempotencia IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_mensagens_das_conversas_id_conversa_sequencia",
                schema: "conversas",
                table: "mensagens_das_conversas",
                columns: new[] { "id_conversa", "sequencia" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_mensagens_das_conversas_id_respondida",
                schema: "conversas",
                table: "mensagens_das_conversas",
                column: "id_respondida",
                unique: true,
                filter: "id_respondida IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "mensagens_das_conversas",
                schema: "conversas");

            migrationBuilder.DropTable(
                name: "conversas",
                schema: "conversas");
        }
    }
}
