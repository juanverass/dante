using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    /// <inheritdoc />
    public partial class ConcessoesDoAgente : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "conectores",
                schema: "orquestracao",
                table: "versoes_de_agente",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.AddColumn<string>(
                name: "memoria",
                schema: "orquestracao",
                table: "versoes_de_agente",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValueSql: "'Nenhuma'");

            // Backfill e default (AD-116): versões existentes e linhas inseridas sem a coluna não concedem memória.
            // ADD COLUMN não dispara o trigger de imutabilidade.

            migrationBuilder.AddColumn<string>(
                name: "skills",
                schema: "orquestracao",
                table: "versoes_de_agente",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.AddCheckConstraint(
                name: "ck_versoes_de_agente_concessoes_em_lista",
                schema: "orquestracao",
                table: "versoes_de_agente",
                sql: "jsonb_typeof(skills) = 'array' AND jsonb_typeof(conectores) = 'array'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_versoes_de_agente_memoria",
                schema: "orquestracao",
                table: "versoes_de_agente",
                sql: "memoria IN ('Nenhuma', 'Leitura', 'LeituraECaptura')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_versoes_de_agente_memoria_com_brain",
                schema: "orquestracao",
                table: "versoes_de_agente",
                sql: "memoria = 'Nenhuma' OR ('Brain' = ANY (ferramentas)) IS TRUE");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_versoes_de_agente_concessoes_em_lista",
                schema: "orquestracao",
                table: "versoes_de_agente");

            migrationBuilder.DropCheckConstraint(
                name: "ck_versoes_de_agente_memoria",
                schema: "orquestracao",
                table: "versoes_de_agente");

            migrationBuilder.DropCheckConstraint(
                name: "ck_versoes_de_agente_memoria_com_brain",
                schema: "orquestracao",
                table: "versoes_de_agente");

            migrationBuilder.DropColumn(
                name: "conectores",
                schema: "orquestracao",
                table: "versoes_de_agente");

            migrationBuilder.DropColumn(
                name: "memoria",
                schema: "orquestracao",
                table: "versoes_de_agente");

            migrationBuilder.DropColumn(
                name: "skills",
                schema: "orquestracao",
                table: "versoes_de_agente");
        }
    }
}
