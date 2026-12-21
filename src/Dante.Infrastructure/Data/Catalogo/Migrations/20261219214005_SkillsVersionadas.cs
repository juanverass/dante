using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Catalogo.Migrations
{
    /// <inheritdoc />
    public partial class SkillsVersionadas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "catalogo");

            migrationBuilder.CreateTable(
                name: "skills",
                schema: "catalogo",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    nome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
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
                    table.PrimaryKey("PK_skills", x => x.id);
                    table.CheckConstraint("ck_skills_estado", "estado BETWEEN 0 AND 2");
                    table.CheckConstraint("ck_skills_estado_e_versao_ativa", "(estado = 0) = (id_versao_ativa IS NULL)");
                    table.CheckConstraint("ck_skills_nome", "nome ~ '^[a-z][a-z0-9-]{1,63}$'");
                    table.CheckConstraint("ck_skills_versao_ativa", "(id_versao_ativa IS NULL) = (numero_da_versao_ativa IS NULL) AND (numero_da_versao_ativa IS NULL OR numero_da_versao_ativa BETWEEN 1 AND numero_da_versao_atual)");
                    table.CheckConstraint("ck_skills_versao_atual", "numero_da_versao_atual >= 0");
                });

            migrationBuilder.CreateTable(
                name: "versoes_de_skill",
                schema: "catalogo",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_skill = table.Column<Guid>(type: "uuid", nullable: false),
                    numero = table.Column<int>(type: "integer", nullable: false),
                    descricao = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    conteudo = table.Column<string>(type: "text", nullable: false),
                    hash_do_conteudo = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    id_do_autor = table.Column<long>(type: "bigint", nullable: false),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_versoes_de_skill", x => x.id);
                    table.CheckConstraint("ck_versoes_de_skill_hash", "hash_do_conteudo ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_versoes_de_skill_numero_positivo", "numero > 0");
                    table.ForeignKey(
                        name: "FK_versoes_de_skill_skills_id_skill",
                        column: x => x.id_skill,
                        principalSchema: "catalogo",
                        principalTable: "skills",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ativacoes_de_skill",
                schema: "catalogo",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_skill = table.Column<Guid>(type: "uuid", nullable: false),
                    id_versao_da_skill = table.Column<Guid>(type: "uuid", nullable: false),
                    numero_da_versao = table.Column<int>(type: "integer", nullable: false),
                    hash_aprovado = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    id_do_autor = table.Column<long>(type: "bigint", nullable: false),
                    em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ativacoes_de_skill", x => x.id);
                    table.CheckConstraint("ck_ativacoes_de_skill_hash", "hash_aprovado ~ '^[0-9a-f]{64}$'");
                    table.ForeignKey(
                        name: "FK_ativacoes_de_skill_skills_id_skill",
                        column: x => x.id_skill,
                        principalSchema: "catalogo",
                        principalTable: "skills",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ativacoes_de_skill_versoes_de_skill_id_versao_da_skill",
                        column: x => x.id_versao_da_skill,
                        principalSchema: "catalogo",
                        principalTable: "versoes_de_skill",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ativacoes_de_skill_id_skill_em",
                schema: "catalogo",
                table: "ativacoes_de_skill",
                columns: new[] { "id_skill", "em" });

            migrationBuilder.CreateIndex(
                name: "IX_ativacoes_de_skill_id_versao_da_skill",
                schema: "catalogo",
                table: "ativacoes_de_skill",
                column: "id_versao_da_skill");

            migrationBuilder.CreateIndex(
                name: "IX_skills_nome",
                schema: "catalogo",
                table: "skills",
                column: "nome",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_versoes_de_skill_id_skill_hash_do_conteudo",
                schema: "catalogo",
                table: "versoes_de_skill",
                columns: new[] { "id_skill", "hash_do_conteudo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_versoes_de_skill_id_skill_numero",
                schema: "catalogo",
                table: "versoes_de_skill",
                columns: new[] { "id_skill", "numero" },
                unique: true);

            // Imutabilidade e integridade da ativação ficam no banco, além do domínio, como nos grupos (AD-69, AD-115).
            migrationBuilder.Sql("""
                CREATE FUNCTION catalogo.recusar_alteracao_de_skill_versionada() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% são imutáveis', TG_ARGV[0] USING ERRCODE = 'restrict_violation';
                END $$;
                CREATE TRIGGER trg_versoes_de_skill_imutaveis BEFORE UPDATE OR DELETE ON catalogo.versoes_de_skill
                    FOR EACH ROW EXECUTE FUNCTION catalogo.recusar_alteracao_de_skill_versionada('versões de skill');
                CREATE TRIGGER trg_ativacoes_de_skill_imutaveis BEFORE UPDATE OR DELETE ON catalogo.ativacoes_de_skill
                    FOR EACH ROW EXECUTE FUNCTION catalogo.recusar_alteracao_de_skill_versionada('decisões de ativação de skill');

                -- A decisão grava exatamente a versão, o número e o hash gravados daquela versão da mesma skill.
                CREATE FUNCTION catalogo.conferir_ativacao_de_skill() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM catalogo.versoes_de_skill v
                                   WHERE v.id = NEW.id_versao_da_skill AND v.id_skill = NEW.id_skill
                                     AND v.numero = NEW.numero_da_versao AND v.hash_do_conteudo = NEW.hash_aprovado) THEN
                        RAISE EXCEPTION 'a ativação não confere com a versão gravada' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_ativacoes_de_skill_conferidas BEFORE INSERT ON catalogo.ativacoes_de_skill
                    FOR EACH ROW EXECUTE FUNCTION catalogo.conferir_ativacao_de_skill();

                CREATE FUNCTION catalogo.proteger_identidade_da_skill() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'skills não são removidas; desative' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.nome <> OLD.nome THEN
                        RAISE EXCEPTION 'o nome de uma skill é imutável' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_skills_identidade BEFORE UPDATE OR DELETE ON catalogo.skills
                    FOR EACH ROW EXECUTE FUNCTION catalogo.proteger_identidade_da_skill();

                -- Versão ativa só com decisão humana gravada para ela. Conferido no commit (constraint trigger adiada):
                -- a ordem entre o UPDATE da skill e o INSERT da decisão, na mesma transação, não importa.
                CREATE FUNCTION catalogo.conferir_versao_ativa_da_skill() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    atual catalogo.skills%ROWTYPE;
                BEGIN
                    SELECT * INTO atual FROM catalogo.skills WHERE id = NEW.id;
                    IF NOT FOUND OR atual.id_versao_ativa IS NULL THEN
                        RETURN NULL;
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM catalogo.ativacoes_de_skill a
                                   JOIN catalogo.versoes_de_skill v ON v.id = a.id_versao_da_skill
                                   WHERE a.id_skill = atual.id AND a.id_versao_da_skill = atual.id_versao_ativa
                                     AND v.numero = atual.numero_da_versao_ativa) THEN
                        RAISE EXCEPTION 'versão ativa sem decisão de ativação' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NULL;
                END $$;
                CREATE CONSTRAINT TRIGGER trg_skills_versao_ativa
                    AFTER INSERT OR UPDATE OF id_versao_ativa, numero_da_versao_ativa ON catalogo.skills
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION catalogo.conferir_versao_ativa_da_skill();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_skills_versao_ativa ON catalogo.skills;
                DROP FUNCTION IF EXISTS catalogo.conferir_versao_ativa_da_skill();
                DROP TRIGGER IF EXISTS trg_skills_identidade ON catalogo.skills;
                DROP FUNCTION IF EXISTS catalogo.proteger_identidade_da_skill();
                DROP TRIGGER IF EXISTS trg_ativacoes_de_skill_conferidas ON catalogo.ativacoes_de_skill;
                DROP FUNCTION IF EXISTS catalogo.conferir_ativacao_de_skill();
                DROP TRIGGER IF EXISTS trg_ativacoes_de_skill_imutaveis ON catalogo.ativacoes_de_skill;
                DROP TRIGGER IF EXISTS trg_versoes_de_skill_imutaveis ON catalogo.versoes_de_skill;
                DROP FUNCTION IF EXISTS catalogo.recusar_alteracao_de_skill_versionada();
                """);

            migrationBuilder.DropTable(
                name: "ativacoes_de_skill",
                schema: "catalogo");

            migrationBuilder.DropTable(
                name: "versoes_de_skill",
                schema: "catalogo");

            migrationBuilder.DropTable(
                name: "skills",
                schema: "catalogo");
        }
    }
}
