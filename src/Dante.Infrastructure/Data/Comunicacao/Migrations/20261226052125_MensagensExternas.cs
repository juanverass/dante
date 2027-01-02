using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Comunicacao.Migrations
{
    /// <inheritdoc />
    public partial class MensagensExternas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "comunicacao");

            migrationBuilder.CreateTable(
                name: "envios_de_mensagem",
                schema: "comunicacao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_aprovacao = table.Column<Guid>(type: "uuid", nullable: false),
                    id_projeto = table.Column<Guid>(type: "uuid", nullable: false),
                    canal = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    destinatario = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    chave_de_idempotencia = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    hash_do_conteudo = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    reservado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    encerrado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    prova = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    motivo = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_envios_de_mensagem", x => x.id);
                    table.CheckConstraint("ck_envios_de_mensagem_desfecho", "(estado = 0) = (encerrado_em IS NULL) AND (estado = 1) = (prova IS NOT NULL) AND (estado IN (2, 3)) = (motivo IS NOT NULL) AND (encerrado_em IS NULL OR encerrado_em >= reservado_em)");
                    table.CheckConstraint("ck_envios_de_mensagem_estado", "estado BETWEEN 0 AND 3");
                    table.CheckConstraint("ck_envios_de_mensagem_hash", "hash_do_conteudo ~ '^[0-9a-f]{64}$'");
                });

            migrationBuilder.CreateTable(
                name: "limites_de_envio",
                schema: "comunicacao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_projeto = table.Column<Guid>(type: "uuid", nullable: false),
                    maximo_por_dia = table.Column<int>(type: "integer", nullable: false),
                    maximo_por_destinatario_por_dia = table.Column<int>(type: "integer", nullable: false),
                    id_do_autor = table.Column<long>(type: "bigint", nullable: false),
                    atualizado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_limites_de_envio", x => x.id);
                    table.CheckConstraint("ck_limites_de_envio_faixas", "maximo_por_dia BETWEEN 1 AND 10000 AND maximo_por_destinatario_por_dia BETWEEN 1 AND maximo_por_dia");
                });

            migrationBuilder.CreateTable(
                name: "modelos_de_mensagem",
                schema: "comunicacao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_projeto = table.Column<Guid>(type: "uuid", nullable: false),
                    nome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    canal = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    id_versao_atual = table.Column<Guid>(type: "uuid", nullable: true),
                    numero_da_versao_atual = table.Column<int>(type: "integer", nullable: false),
                    id_versao_ativa = table.Column<Guid>(type: "uuid", nullable: true),
                    numero_da_versao_ativa = table.Column<int>(type: "integer", nullable: true),
                    hash_ativo = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true),
                    id_do_ativador = table.Column<long>(type: "bigint", nullable: true),
                    ativado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    id_do_criador = table.Column<long>(type: "bigint", nullable: false),
                    criado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    atualizado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_modelos_de_mensagem", x => x.id);
                    table.CheckConstraint("ck_modelos_de_mensagem_canal", "canal ~ '^[a-z][a-z0-9_-]{1,49}$'");
                    table.CheckConstraint("ck_modelos_de_mensagem_estado", "estado BETWEEN 0 AND 2");
                    table.CheckConstraint("ck_modelos_de_mensagem_estado_e_versao_ativa", "(estado = 0) = (id_versao_ativa IS NULL)");
                    table.CheckConstraint("ck_modelos_de_mensagem_nome", "nome ~ '^[a-z][a-z0-9-]{1,63}$' AND nome <> 'texto-livre'");
                    table.CheckConstraint("ck_modelos_de_mensagem_versao_ativa", "(id_versao_ativa IS NULL) = (numero_da_versao_ativa IS NULL) AND (id_versao_ativa IS NULL) = (hash_ativo IS NULL) AND (id_versao_ativa IS NULL) = (ativado_em IS NULL) AND (id_versao_ativa IS NULL) = (id_do_ativador IS NULL) AND (numero_da_versao_ativa IS NULL OR numero_da_versao_ativa BETWEEN 1 AND numero_da_versao_atual) AND (hash_ativo IS NULL OR hash_ativo ~ '^[0-9a-f]{64}$')");
                    table.CheckConstraint("ck_modelos_de_mensagem_versao_atual", "numero_da_versao_atual >= 0");
                });

            migrationBuilder.CreateTable(
                name: "supressoes_de_destinatario",
                schema: "comunicacao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    canal = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    destinatario = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    motivo = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    canal_do_autor = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    id_do_autor = table.Column<long>(type: "bigint", nullable: false),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_supressoes_de_destinatario", x => x.id);
                    table.CheckConstraint("ck_supressoes_de_destinatario_canal", "canal ~ '^[a-z][a-z0-9_-]{1,49}$'");
                    table.CheckConstraint("ck_supressoes_de_destinatario_destinatario", "length(destinatario) >= 1 AND destinatario !~ '\\s' AND destinatario = lower(destinatario)");
                });

            migrationBuilder.CreateTable(
                name: "versoes_de_modelo_de_mensagem",
                schema: "comunicacao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_modelo = table.Column<Guid>(type: "uuid", nullable: false),
                    numero = table.Column<int>(type: "integer", nullable: false),
                    definicao = table.Column<string>(type: "text", nullable: false),
                    hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    id_do_autor = table.Column<long>(type: "bigint", nullable: false),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_versoes_de_modelo_de_mensagem", x => x.id);
                    table.CheckConstraint("ck_versoes_de_modelo_de_mensagem_hash", "hash ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_versoes_de_modelo_de_mensagem_numero_positivo", "numero > 0");
                    table.ForeignKey(
                        name: "FK_versoes_de_modelo_de_mensagem_modelos_de_mensagem_id_modelo",
                        column: x => x.id_modelo,
                        principalSchema: "comunicacao",
                        principalTable: "modelos_de_mensagem",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_envios_de_mensagem_canal_chave_de_idempotencia",
                schema: "comunicacao",
                table: "envios_de_mensagem",
                columns: new[] { "canal", "chave_de_idempotencia" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_envios_de_mensagem_id_aprovacao",
                schema: "comunicacao",
                table: "envios_de_mensagem",
                column: "id_aprovacao",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_envios_de_mensagem_id_projeto_canal_destinatario_reservado_~",
                schema: "comunicacao",
                table: "envios_de_mensagem",
                columns: new[] { "id_projeto", "canal", "destinatario", "reservado_em" });

            migrationBuilder.CreateIndex(
                name: "IX_envios_de_mensagem_id_projeto_reservado_em",
                schema: "comunicacao",
                table: "envios_de_mensagem",
                columns: new[] { "id_projeto", "reservado_em" });

            migrationBuilder.CreateIndex(
                name: "IX_limites_de_envio_id_projeto",
                schema: "comunicacao",
                table: "limites_de_envio",
                column: "id_projeto",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_modelos_de_mensagem_id_projeto_nome",
                schema: "comunicacao",
                table: "modelos_de_mensagem",
                columns: new[] { "id_projeto", "nome" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_supressoes_de_destinatario_canal_destinatario",
                schema: "comunicacao",
                table: "supressoes_de_destinatario",
                columns: new[] { "canal", "destinatario" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_versoes_de_modelo_de_mensagem_id_modelo_hash",
                schema: "comunicacao",
                table: "versoes_de_modelo_de_mensagem",
                columns: new[] { "id_modelo", "hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_versoes_de_modelo_de_mensagem_id_modelo_numero",
                schema: "comunicacao",
                table: "versoes_de_modelo_de_mensagem",
                columns: new[] { "id_modelo", "numero" },
                unique: true);

            // AD-127: imutabilidade, versão ativa conferida e o livro de envios conferidos no banco, além do domínio.
            migrationBuilder.Sql("""
                CREATE FUNCTION comunicacao.recusar_alteracao_imutavel() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% são imutáveis', TG_ARGV[0] USING ERRCODE = 'restrict_violation';
                END $$;
                CREATE TRIGGER trg_versoes_de_modelo_de_mensagem_imutaveis BEFORE UPDATE OR DELETE ON comunicacao.versoes_de_modelo_de_mensagem
                    FOR EACH ROW EXECUTE FUNCTION comunicacao.recusar_alteracao_imutavel('versões de modelo de mensagem');
                -- Nenhuma autorização passa por cima de uma supressão, e ela não é desfeita por UPDATE nem DELETE.
                CREATE TRIGGER trg_supressoes_de_destinatario_imutaveis BEFORE UPDATE OR DELETE ON comunicacao.supressoes_de_destinatario
                    FOR EACH ROW EXECUTE FUNCTION comunicacao.recusar_alteracao_imutavel('supressões de destinatário');

                -- Projeto, nome e canal do modelo não mudam; ele não é removido; a versão ativa é a versão gravada do mesmo modelo,
                -- com o número e o hash gravados nela.
                CREATE FUNCTION comunicacao.proteger_modelo_de_mensagem() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'modelos de mensagem não são removidos; desative' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF TG_OP = 'UPDATE' AND (NEW.id_projeto <> OLD.id_projeto OR NEW.nome <> OLD.nome OR NEW.canal <> OLD.canal) THEN
                        RAISE EXCEPTION 'projeto, nome e canal de um modelo de mensagem são imutáveis' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.id_versao_ativa IS NOT NULL AND NOT EXISTS (
                        SELECT 1 FROM comunicacao.versoes_de_modelo_de_mensagem v
                        WHERE v.id = NEW.id_versao_ativa AND v.id_modelo = NEW.id AND v.numero = NEW.numero_da_versao_ativa
                          AND v.hash = NEW.hash_ativo) THEN
                        RAISE EXCEPTION 'a versão ativa não confere com a versão gravada' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_modelos_de_mensagem_protegidos BEFORE INSERT OR UPDATE OR DELETE ON comunicacao.modelos_de_mensagem
                    FOR EACH ROW EXECUTE FUNCTION comunicacao.proteger_modelo_de_mensagem();

                -- Reserva: nasce Reservado, com o limite do projeto travado (FOR UPDATE: reservas simultâneas se enfileiram e cada
                -- uma conta as anteriores), sem supressão do destinatário no canal e dentro dos limites das últimas 24 horas. Depois,
                -- só um desfecho, uma vez, sem mudar o que foi reservado; nunca removida.
                CREATE FUNCTION comunicacao.conferir_envio_de_mensagem() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    limite comunicacao.limites_de_envio%ROWTYPE;
                    no_projeto integer;
                    para_o_destinatario integer;
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'envios de mensagem não são removidos' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF TG_OP = 'UPDATE' THEN
                        IF OLD.estado <> 0 OR NEW.estado = 0 OR NEW.id_aprovacao <> OLD.id_aprovacao OR NEW.id_projeto <> OLD.id_projeto
                           OR NEW.canal <> OLD.canal OR NEW.destinatario <> OLD.destinatario
                           OR NEW.chave_de_idempotencia <> OLD.chave_de_idempotencia OR NEW.hash_do_conteudo <> OLD.hash_do_conteudo
                           OR NEW.reservado_em <> OLD.reservado_em THEN
                            RAISE EXCEPTION 'um envio reservado só recebe um desfecho, uma vez' USING ERRCODE = 'restrict_violation';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF NEW.estado <> 0 THEN
                        RAISE EXCEPTION 'um envio nasce reservado' USING ERRCODE = 'restrict_violation';
                    END IF;
                    SELECT * INTO limite FROM comunicacao.limites_de_envio WHERE id_projeto = NEW.id_projeto FOR UPDATE;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'o projeto não tem limites de envio' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF EXISTS (SELECT 1 FROM comunicacao.supressoes_de_destinatario s
                               WHERE s.canal = NEW.canal AND s.destinatario = NEW.destinatario) THEN
                        RAISE EXCEPTION 'destinatário suprimido neste canal' USING ERRCODE = 'restrict_violation';
                    END IF;
                    SELECT count(*), count(*) FILTER (WHERE e.canal = NEW.canal AND e.destinatario = NEW.destinatario)
                    INTO no_projeto, para_o_destinatario
                    FROM comunicacao.envios_de_mensagem e
                    WHERE e.id_projeto = NEW.id_projeto AND e.reservado_em > NEW.reservado_em - interval '24 hours';
                    IF no_projeto >= limite.maximo_por_dia OR para_o_destinatario >= limite.maximo_por_destinatario_por_dia THEN
                        RAISE EXCEPTION 'limite de envio atingido' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_envios_de_mensagem_conferidos BEFORE INSERT OR UPDATE OR DELETE ON comunicacao.envios_de_mensagem
                    FOR EACH ROW EXECUTE FUNCTION comunicacao.conferir_envio_de_mensagem();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Voltar apagaria supressões e o livro de envios: uma supressão perdida deixaria alguém receber de novo, e um envio perdido
            // liberaria a mesma chave. Com qualquer linha gravada, a reversão é recusada; a saída é restaurar o backup.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM comunicacao.supressoes_de_destinatario) OR EXISTS (SELECT 1 FROM comunicacao.envios_de_mensagem) THEN
                        RAISE EXCEPTION 'há supressões ou envios de mensagem gravados; restaure o backup em vez de reverter'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                END $$;
                DROP TRIGGER IF EXISTS trg_envios_de_mensagem_conferidos ON comunicacao.envios_de_mensagem;
                DROP FUNCTION IF EXISTS comunicacao.conferir_envio_de_mensagem();
                DROP TRIGGER IF EXISTS trg_modelos_de_mensagem_protegidos ON comunicacao.modelos_de_mensagem;
                DROP FUNCTION IF EXISTS comunicacao.proteger_modelo_de_mensagem();
                DROP TRIGGER IF EXISTS trg_supressoes_de_destinatario_imutaveis ON comunicacao.supressoes_de_destinatario;
                DROP TRIGGER IF EXISTS trg_versoes_de_modelo_de_mensagem_imutaveis ON comunicacao.versoes_de_modelo_de_mensagem;
                DROP FUNCTION IF EXISTS comunicacao.recusar_alteracao_imutavel();
                """);

            migrationBuilder.DropTable(
                name: "envios_de_mensagem",
                schema: "comunicacao");

            migrationBuilder.DropTable(
                name: "limites_de_envio",
                schema: "comunicacao");

            migrationBuilder.DropTable(
                name: "supressoes_de_destinatario",
                schema: "comunicacao");

            migrationBuilder.DropTable(
                name: "versoes_de_modelo_de_mensagem",
                schema: "comunicacao");

            migrationBuilder.DropTable(
                name: "modelos_de_mensagem",
                schema: "comunicacao");
        }
    }
}
