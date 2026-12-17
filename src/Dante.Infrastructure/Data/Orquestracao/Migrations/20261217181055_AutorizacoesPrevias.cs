using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    /// <inheritdoc />
    public partial class AutorizacoesPrevias : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "id_autorizacao_previa",
                schema: "orquestracao",
                table: "aprovacoes_de_acao",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "autorizacoes_previas",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    canal_do_dono = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    id_do_dono = table.Column<long>(type: "bigint", nullable: false),
                    hash_da_politica = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    paralelismo = table.Column<int>(type: "integer", nullable: false),
                    maximo_de_issues = table.Column<int>(type: "integer", nullable: false),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    valida_ate = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    conteudo = table.Column<string>(type: "text", nullable: false),
                    hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    confirmada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    encerrada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    motivo = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                    acoes = table.Column<List<string>>(type: "text[]", nullable: false),
                    grupos = table.Column<List<string>>(type: "text[]", nullable: false),
                    issues = table.Column<List<int>>(type: "integer[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_autorizacoes_previas", x => x.id);
                    table.CheckConstraint("ck_autorizacoes_previas_conteudo", "conteudo::jsonb ->> 'alias' = alias AND conteudo::jsonb ->> 'canal' = canal_do_dono AND conteudo::jsonb ->> 'dono' = id_do_dono::text AND conteudo::jsonb ->> 'politica' = hash_da_politica::text AND conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND conteudo::jsonb -> 'issues' = to_jsonb(issues) AND conteudo::jsonb ->> 'paralelismo' = paralelismo::text AND conteudo::jsonb ->> 'maximoDeIssues' = maximo_de_issues::text AND (conteudo::jsonb ->> 'validaAte')::timestamptz = valida_ate");
                    table.CheckConstraint("ck_autorizacoes_previas_estado", "estado BETWEEN 0 AND 3 AND (estado = 3) = (encerrada_em IS NOT NULL) AND (estado NOT IN (1, 2) OR confirmada_em IS NOT NULL)");
                    table.CheckConstraint("ck_autorizacoes_previas_hash", "hash ~ '^[0-9a-f]{64}$' AND hash = encode(sha256(convert_to(conteudo, 'UTF8')), 'hex')");
                    table.CheckConstraint("ck_autorizacoes_previas_limites", "paralelismo BETWEEN 1 AND 16 AND maximo_de_issues BETWEEN 1 AND 100 AND valida_ate > criada_em AND valida_ate <= criada_em + interval '720 hours' AND cardinality(grupos) >= 1 AND cardinality(acoes) >= 1 AND acoes <@ ARRAY['dante.decidir_artefato', 'dante.entregar_artefato_do_roteiro', 'github.abrir_pull_request', 'github.encaminhar_para_revisao', 'github.publicar_branch', 'github.reivindicar_issue']::text[]");
                });

            migrationBuilder.CreateTable(
                name: "issues_da_esteira",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_autorizacao = table.Column<Guid>(type: "uuid", nullable: false),
                    id_execucao = table.Column<Guid>(type: "uuid", nullable: false),
                    alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    issue = table.Column<int>(type: "integer", nullable: false),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    motivo = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    pull_request = table.Column<int>(type: "integer", nullable: true),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    atualizada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_issues_da_esteira", x => x.id);
                    table.CheckConstraint("ck_issues_da_esteira_estado", "issue > 0 AND estado BETWEEN 0 AND 3 AND (pull_request IS NULL OR pull_request > 0)");
                    table.ForeignKey(
                        name: "FK_issues_da_esteira_autorizacoes_previas_id_autorizacao",
                        column: x => x.id_autorizacao,
                        principalSchema: "orquestracao",
                        principalTable: "autorizacoes_previas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_issues_da_esteira_execucoes_id_execucao",
                        column: x => x.id_execucao,
                        principalSchema: "orquestracao",
                        principalTable: "execucoes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_aprovacoes_de_acao_id_autorizacao_previa",
                schema: "orquestracao",
                table: "aprovacoes_de_acao",
                column: "id_autorizacao_previa");

            migrationBuilder.CreateIndex(
                name: "ux_autorizacoes_previas_em_vigor_por_alias",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                column: "alias",
                unique: true,
                filter: "estado IN (1, 2)");

            migrationBuilder.CreateIndex(
                name: "IX_issues_da_esteira_id_autorizacao_issue",
                schema: "orquestracao",
                table: "issues_da_esteira",
                columns: new[] { "id_autorizacao", "issue" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_issues_da_esteira_id_execucao",
                schema: "orquestracao",
                table: "issues_da_esteira",
                column: "id_execucao",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_issues_da_esteira_em_curso",
                schema: "orquestracao",
                table: "issues_da_esteira",
                columns: new[] { "alias", "issue" },
                unique: true,
                filter: "estado IN (0, 2)");

            migrationBuilder.AddForeignKey(
                name: "FK_aprovacoes_de_acao_autorizacoes_previas_id_autorizacao_prev~",
                schema: "orquestracao",
                table: "aprovacoes_de_acao",
                column: "id_autorizacao_previa",
                principalSchema: "orquestracao",
                principalTable: "autorizacoes_previas",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // Autorização prévia (AD-97): Proposta 0, Ativa 1, Pausada 2, Revogada 3. O conteúdo é imutável e todo UPDATE é uma
            // transição. Issue da esteira: o vínculo é conferido com a autorização travada, então o limite e o paralelismo valem
            // também entre processos. Aprovação de ação: só recebe a autorização na própria decisão, e só dentro do que ela
            // concede; a execução confere de novo que ela continua em vigor.
            migrationBuilder.Sql("""
                CREATE FUNCTION orquestracao.proteger_autorizacao_previa() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'autorizações prévias não são removidas' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF TG_OP = 'INSERT' THEN
                        IF NEW.estado <> 0 OR NEW.confirmada_em IS NOT NULL THEN
                            RAISE EXCEPTION 'uma autorização prévia nasce como proposta' USING ERRCODE = 'restrict_violation';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF (NEW.id, NEW.alias, NEW.canal_do_dono, NEW.id_do_dono, NEW.hash_da_politica, NEW.grupos, NEW.acoes, NEW.issues,
                        NEW.paralelismo, NEW.maximo_de_issues, NEW.criada_em, NEW.valida_ate, NEW.conteudo, NEW.hash)
                       IS DISTINCT FROM
                       (OLD.id, OLD.alias, OLD.canal_do_dono, OLD.id_do_dono, OLD.hash_da_politica, OLD.grupos, OLD.acoes, OLD.issues,
                        OLD.paralelismo, OLD.maximo_de_issues, OLD.criada_em, OLD.valida_ate, OLD.conteudo, OLD.hash)
                       OR (OLD.confirmada_em IS NOT NULL AND NEW.confirmada_em IS DISTINCT FROM OLD.confirmada_em) THEN
                        RAISE EXCEPTION 'o conteúdo de uma autorização prévia é imutável' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF (OLD.estado, NEW.estado) NOT IN ((0, 1), (0, 3), (1, 2), (1, 3), (2, 1), (2, 3)) THEN
                        RAISE EXCEPTION 'transição inválida de autorização prévia: % → %', OLD.estado, NEW.estado
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_autorizacoes_previas_protegidas BEFORE INSERT OR UPDATE OR DELETE ON orquestracao.autorizacoes_previas
                    FOR EACH ROW EXECUTE FUNCTION orquestracao.proteger_autorizacao_previa();

                CREATE FUNCTION orquestracao.proteger_issue_da_esteira() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    a orquestracao.autorizacoes_previas%ROWTYPE;
                    assumidas bigint;
                    em_andamento bigint;
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'issues da esteira não são removidas' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF TG_OP = 'UPDATE' THEN
                        IF (NEW.id, NEW.id_autorizacao, NEW.id_execucao, NEW.alias, NEW.issue, NEW.criada_em) IS DISTINCT FROM
                           (OLD.id, OLD.id_autorizacao, OLD.id_execucao, OLD.alias, OLD.issue, OLD.criada_em)
                           OR (OLD.pull_request IS NOT NULL AND NEW.pull_request IS DISTINCT FROM OLD.pull_request)
                           OR OLD.estado IN (1, 3) THEN
                            RAISE EXCEPTION 'o vínculo da issue com a autorização é imutável' USING ERRCODE = 'restrict_violation';
                        END IF;
                        RETURN NEW;
                    END IF;
                    SELECT * INTO a FROM orquestracao.autorizacoes_previas WHERE id = NEW.id_autorizacao FOR UPDATE;
                    IF NOT FOUND OR a.estado <> 1 OR NEW.criada_em >= a.valida_ate OR NEW.alias <> a.alias OR NEW.estado <> 0
                       OR NOT (cardinality(a.issues) = 0 OR NEW.issue = ANY (a.issues))
                       OR NOT EXISTS (SELECT 1 FROM orquestracao.execucoes e WHERE e.id = NEW.id_execucao
                                      AND e.id_execucao_raiz = e.id AND e.canal = a.canal_do_dono
                                      AND e.id_do_usuario_no_canal = a.id_do_dono) THEN
                        RAISE EXCEPTION 'a autorização prévia não cobre esta issue' USING ERRCODE = 'restrict_violation';
                    END IF;
                    SELECT count(*), count(*) FILTER (WHERE estado = 0) INTO assumidas, em_andamento
                    FROM orquestracao.issues_da_esteira WHERE id_autorizacao = a.id;
                    IF assumidas >= a.maximo_de_issues OR em_andamento >= a.paralelismo THEN
                        RAISE EXCEPTION 'limite da autorização prévia atingido' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_issues_da_esteira_protegidas BEFORE INSERT OR UPDATE OR DELETE ON orquestracao.issues_da_esteira
                    FOR EACH ROW EXECUTE FUNCTION orquestracao.proteger_issue_da_esteira();

                CREATE FUNCTION orquestracao.conferir_autorizacao_previa_da_acao() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        IF NEW.id_autorizacao_previa IS NOT NULL THEN
                            RAISE EXCEPTION 'a autorização prévia só entra na decisão da ação' USING ERRCODE = 'restrict_violation';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF NEW.id_autorizacao_previa IS DISTINCT FROM OLD.id_autorizacao_previa
                       AND NOT (OLD.id_autorizacao_previa IS NULL AND OLD.estado = 0 AND NEW.estado = 1) THEN
                        RAISE EXCEPTION 'a autorização prévia só entra na decisão da ação' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.id_autorizacao_previa IS NOT NULL AND NEW.estado IN (1, 5) AND NEW.estado <> OLD.estado THEN
                        -- FOR SHARE: pausar ou revogar espera esta decisão, ou esta decisão vê a revogação.
                        PERFORM 1 FROM orquestracao.autorizacoes_previas a
                        JOIN orquestracao.issues_da_esteira i ON i.id_autorizacao = a.id AND i.id_execucao = NEW.id_execucao
                        WHERE a.id = NEW.id_autorizacao_previa AND a.estado = 1 AND a.alias = NEW.alvo
                          AND a.canal_do_dono = NEW.canal_do_dono AND a.id_do_dono = NEW.id_do_dono
                          AND NEW.acao = ANY (a.acoes) AND NEW.id_versao_do_solicitante IS NULL
                          AND a.valida_ate > CASE WHEN NEW.estado = 1 THEN NEW.decidida_em ELSE NEW.iniciada_em END
                          AND COALESCE(NEW.payload::jsonb -> 'parametros' ->> 'issue', i.issue::text) = i.issue::text
                        FOR SHARE OF a;
                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'a autorização prévia não cobre esta ação' USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_aprovacoes_de_acao_autorizacao_previa BEFORE INSERT OR UPDATE ON orquestracao.aprovacoes_de_acao
                    FOR EACH ROW EXECUTE FUNCTION orquestracao.conferir_autorizacao_previa_da_acao();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_aprovacoes_de_acao_autorizacao_previa ON orquestracao.aprovacoes_de_acao;
                DROP FUNCTION IF EXISTS orquestracao.conferir_autorizacao_previa_da_acao();
                DROP TRIGGER IF EXISTS trg_issues_da_esteira_protegidas ON orquestracao.issues_da_esteira;
                DROP FUNCTION IF EXISTS orquestracao.proteger_issue_da_esteira();
                DROP TRIGGER IF EXISTS trg_autorizacoes_previas_protegidas ON orquestracao.autorizacoes_previas;
                DROP FUNCTION IF EXISTS orquestracao.proteger_autorizacao_previa();
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_aprovacoes_de_acao_autorizacoes_previas_id_autorizacao_prev~",
                schema: "orquestracao",
                table: "aprovacoes_de_acao");

            migrationBuilder.DropTable(
                name: "issues_da_esteira",
                schema: "orquestracao");

            migrationBuilder.DropTable(
                name: "autorizacoes_previas",
                schema: "orquestracao");

            migrationBuilder.DropIndex(
                name: "IX_aprovacoes_de_acao_id_autorizacao_previa",
                schema: "orquestracao",
                table: "aprovacoes_de_acao");

            migrationBuilder.DropColumn(
                name: "id_autorizacao_previa",
                schema: "orquestracao",
                table: "aprovacoes_de_acao");
        }
    }
}
