using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Conversas.Migrations
{
    /// <inheritdoc />
    public partial class SchemaDeConversas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // AD-102: o módulo nasce só com o schema; as tabelas de negócio vêm nas Issues do módulo.
            migrationBuilder.EnsureSchema(
                name: "conversas");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // O schema guarda o próprio histórico de migrations: não é removido por reversão.
        }
    }
}
