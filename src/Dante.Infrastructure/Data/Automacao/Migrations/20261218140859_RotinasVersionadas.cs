using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Automacao.Migrations
{
    /// <inheritdoc />
    public partial class RotinasVersionadas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "automacao");

            migrationBuilder.CreateTable(
                name: "rotinas",
                schema: "automacao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    nome = table.Column<string>(type: "character varying(31)", maxLength: 31, nullable: false),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    id_versao_atual = table.Column<Guid>(type: "uuid", nullable: true),
                    numero_da_versao_atual = table.Column<int>(type: "integer", nullable: false),
                    id_versao_ativa = table.Column<Guid>(type: "uuid", nullable: true),
                    numero_da_versao_ativa = table.Column<int>(type: "integer", nullable: true),
                    id_do_criador = table.Column<long>(type: "bigint", nullable: false),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    atualizada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_rotinas", x => x.id);
                    table.CheckConstraint("ck_rotinas_estado", "estado BETWEEN 0 AND 3");
                    table.CheckConstraint("ck_rotinas_estado_e_versao_ativa", "(estado = 0) = (id_versao_ativa IS NULL) OR estado = 3");
                    table.CheckConstraint("ck_rotinas_nome", "nome ~ '^[a-z][a-z0-9-]{1,30}$'");
                    table.CheckConstraint("ck_rotinas_versao_ativa", "(id_versao_ativa IS NULL) = (numero_da_versao_ativa IS NULL) AND (numero_da_versao_ativa IS NULL OR numero_da_versao_ativa BETWEEN 1 AND numero_da_versao_atual)");
                    table.CheckConstraint("ck_rotinas_versao_atual", "numero_da_versao_atual >= 0");
                });

            migrationBuilder.CreateTable(
                name: "versoes_de_rotina",
                schema: "automacao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_rotina = table.Column<Guid>(type: "uuid", nullable: false),
                    numero = table.Column<int>(type: "integer", nullable: false),
                    configuracao = table.Column<string>(type: "character varying(16000)", maxLength: 16000, nullable: false),
                    hash_da_configuracao = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    id_projeto_operacional = table.Column<Guid>(type: "uuid", nullable: false),
                    tipo_do_destinatario = table.Column<int>(type: "integer", nullable: false),
                    id_destinatario = table.Column<Guid>(type: "uuid", nullable: false),
                    tipo_do_gatilho = table.Column<int>(type: "integer", nullable: false),
                    id_do_autor = table.Column<long>(type: "bigint", nullable: false),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_versoes_de_rotina", x => x.id);
                    table.CheckConstraint("ck_versoes_de_rotina_destinatario", "tipo_do_destinatario BETWEEN 0 AND 1");
                    table.CheckConstraint("ck_versoes_de_rotina_gatilho", "tipo_do_gatilho IN (0, 1)");
                    table.CheckConstraint("ck_versoes_de_rotina_hash", "hash_da_configuracao ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_versoes_de_rotina_numero_positivo", "numero > 0");
                    table.ForeignKey(
                        name: "FK_versoes_de_rotina_rotinas_id_rotina",
                        column: x => x.id_rotina,
                        principalSchema: "automacao",
                        principalTable: "rotinas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ativacoes_de_rotina",
                schema: "automacao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_rotina = table.Column<Guid>(type: "uuid", nullable: false),
                    id_versao_da_rotina = table.Column<Guid>(type: "uuid", nullable: false),
                    numero_da_versao = table.Column<int>(type: "integer", nullable: false),
                    hash_aprovado = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    id_do_autor = table.Column<long>(type: "bigint", nullable: false),
                    em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ativacoes_de_rotina", x => x.id);
                    table.CheckConstraint("ck_ativacoes_de_rotina_hash", "hash_aprovado ~ '^[0-9a-f]{64}$'");
                    table.ForeignKey(
                        name: "FK_ativacoes_de_rotina_rotinas_id_rotina",
                        column: x => x.id_rotina,
                        principalSchema: "automacao",
                        principalTable: "rotinas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ativacoes_de_rotina_versoes_de_rotina_id_versao_da_rotina",
                        column: x => x.id_versao_da_rotina,
                        principalSchema: "automacao",
                        principalTable: "versoes_de_rotina",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ativacoes_de_rotina_id_rotina_em",
                schema: "automacao",
                table: "ativacoes_de_rotina",
                columns: new[] { "id_rotina", "em" });

            migrationBuilder.CreateIndex(
                name: "IX_ativacoes_de_rotina_id_versao_da_rotina",
                schema: "automacao",
                table: "ativacoes_de_rotina",
                column: "id_versao_da_rotina");

            migrationBuilder.CreateIndex(
                name: "IX_rotinas_estado",
                schema: "automacao",
                table: "rotinas",
                column: "estado");

            migrationBuilder.CreateIndex(
                name: "IX_rotinas_nome",
                schema: "automacao",
                table: "rotinas",
                column: "nome",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_versoes_de_rotina_id_projeto_operacional",
                schema: "automacao",
                table: "versoes_de_rotina",
                column: "id_projeto_operacional");

            migrationBuilder.CreateIndex(
                name: "IX_versoes_de_rotina_id_rotina_numero",
                schema: "automacao",
                table: "versoes_de_rotina",
                columns: new[] { "id_rotina", "numero" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_versoes_de_rotina_tipo_do_destinatario_id_destinatario",
                schema: "automacao",
                table: "versoes_de_rotina",
                columns: new[] { "tipo_do_destinatario", "id_destinatario" });

            // Imutabilidade e integridade da ativação ficam no banco, além do domínio, como nos grupos (AD-69, AD-118).
            migrationBuilder.Sql("""
                CREATE FUNCTION automacao.recusar_alteracao_de_rotina_versionada() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% são imutáveis', TG_ARGV[0] USING ERRCODE = 'restrict_violation';
                END $$;
                CREATE TRIGGER trg_versoes_de_rotina_imutaveis BEFORE UPDATE OR DELETE ON automacao.versoes_de_rotina
                    FOR EACH ROW EXECUTE FUNCTION automacao.recusar_alteracao_de_rotina_versionada('versões de rotina');
                CREATE TRIGGER trg_ativacoes_de_rotina_imutaveis BEFORE UPDATE OR DELETE ON automacao.ativacoes_de_rotina
                    FOR EACH ROW EXECUTE FUNCTION automacao.recusar_alteracao_de_rotina_versionada('decisões de ativação de rotina');

                -- A decisão grava exatamente a versão, o número e o hash gravados daquela versão da mesma rotina.
                CREATE FUNCTION automacao.conferir_ativacao_de_rotina() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM automacao.versoes_de_rotina v
                                   WHERE v.id = NEW.id_versao_da_rotina AND v.id_rotina = NEW.id_rotina
                                     AND v.numero = NEW.numero_da_versao AND v.hash_da_configuracao = NEW.hash_aprovado) THEN
                        RAISE EXCEPTION 'a ativação não confere com a versão gravada' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_ativacoes_de_rotina_conferidas BEFORE INSERT ON automacao.ativacoes_de_rotina
                    FOR EACH ROW EXECUTE FUNCTION automacao.conferir_ativacao_de_rotina();

                CREATE FUNCTION automacao.proteger_identidade_da_rotina() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'rotinas não são removidas; arquive' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.nome <> OLD.nome THEN
                        RAISE EXCEPTION 'o nome de uma rotina é imutável' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF OLD.estado = 3 AND NEW.estado <> 3 THEN -- 3 = Arquivada: terminal
                        RAISE EXCEPTION 'rotina arquivada não volta' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_rotinas_identidade BEFORE UPDATE OR DELETE ON automacao.rotinas
                    FOR EACH ROW EXECUTE FUNCTION automacao.proteger_identidade_da_rotina();

                -- Versão ativa só com decisão humana gravada para ela. Conferido no commit (constraint trigger adiada):
                -- a ordem entre o UPDATE da rotina e o INSERT da decisão, na mesma transação, não importa.
                CREATE FUNCTION automacao.conferir_versao_ativa_da_rotina() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    atual automacao.rotinas%ROWTYPE;
                BEGIN
                    SELECT * INTO atual FROM automacao.rotinas WHERE id = NEW.id;
                    IF NOT FOUND OR atual.id_versao_ativa IS NULL THEN
                        RETURN NULL;
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM automacao.ativacoes_de_rotina a
                                   JOIN automacao.versoes_de_rotina v ON v.id = a.id_versao_da_rotina
                                   WHERE a.id_rotina = atual.id AND a.id_versao_da_rotina = atual.id_versao_ativa
                                     AND v.numero = atual.numero_da_versao_ativa) THEN
                        RAISE EXCEPTION 'versão ativa sem decisão de ativação' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NULL;
                END $$;
                CREATE CONSTRAINT TRIGGER trg_rotinas_versao_ativa
                    AFTER INSERT OR UPDATE OF id_versao_ativa, numero_da_versao_ativa ON automacao.rotinas
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION automacao.conferir_versao_ativa_da_rotina();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_rotinas_versao_ativa ON automacao.rotinas;
                DROP FUNCTION IF EXISTS automacao.conferir_versao_ativa_da_rotina();
                DROP TRIGGER IF EXISTS trg_rotinas_identidade ON automacao.rotinas;
                DROP FUNCTION IF EXISTS automacao.proteger_identidade_da_rotina();
                DROP TRIGGER IF EXISTS trg_ativacoes_de_rotina_conferidas ON automacao.ativacoes_de_rotina;
                DROP FUNCTION IF EXISTS automacao.conferir_ativacao_de_rotina();
                DROP TRIGGER IF EXISTS trg_ativacoes_de_rotina_imutaveis ON automacao.ativacoes_de_rotina;
                DROP TRIGGER IF EXISTS trg_versoes_de_rotina_imutaveis ON automacao.versoes_de_rotina;
                DROP FUNCTION IF EXISTS automacao.recusar_alteracao_de_rotina_versionada();
                """);

            migrationBuilder.DropTable(
                name: "ativacoes_de_rotina",
                schema: "automacao");

            migrationBuilder.DropTable(
                name: "versoes_de_rotina",
                schema: "automacao");

            migrationBuilder.DropTable(
                name: "rotinas",
                schema: "automacao");
        }
    }
}
