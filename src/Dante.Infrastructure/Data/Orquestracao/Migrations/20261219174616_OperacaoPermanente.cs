using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    // #480 (AD-154): operação permanente por projeto, na mesma tabela. Prazo e total passam a ser opcionais, e só os dois juntos; nenhuma
    // linha existente muda de conteúdo, hash ou limite. Quatro triggers: três ganham a regra da operação, e um protege os eventos novos.
    /// <inheritdoc />
    public partial class OperacaoPermanente : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_issues_da_esteira_id_autorizacao_issue",
                schema: "orquestracao",
                table: "issues_da_esteira");

            migrationBuilder.DropCheckConstraint(
                name: "ck_issues_da_esteira_estado",
                schema: "orquestracao",
                table: "issues_da_esteira");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.AddColumn<int>(
                name: "tentativa",
                schema: "orquestracao",
                table: "issues_da_esteira",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "valida_ate",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "timestamp with time zone",
                nullable: true,
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone");

            migrationBuilder.AlterColumn<int>(
                name: "maximo_de_issues",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "integer",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AddColumn<int>(
                name: "sessoes",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "eventos_da_autorizacao",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_autorizacao = table.Column<Guid>(type: "uuid", nullable: false),
                    tipo = table.Column<int>(type: "integer", nullable: false),
                    autor = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    quando = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    detalhe = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_eventos_da_autorizacao", x => x.id);
                    table.CheckConstraint("ck_eventos_da_autorizacao_tipo", "tipo BETWEEN 0 AND 5");
                    table.ForeignKey(
                        name: "FK_eventos_da_autorizacao_autorizacoes_previas_id_autorizacao",
                        column: x => x.id_autorizacao,
                        principalSchema: "orquestracao",
                        principalTable: "autorizacoes_previas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_issues_da_esteira_id_autorizacao_issue_tentativa",
                schema: "orquestracao",
                table: "issues_da_esteira",
                columns: new[] { "id_autorizacao", "issue", "tentativa" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_issues_da_esteira_estado",
                schema: "orquestracao",
                table: "issues_da_esteira",
                sql: "issue > 0 AND estado BETWEEN 0 AND 3 AND (pull_request IS NULL OR pull_request > 0) AND tentativa > 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "conteudo::jsonb ->> 'alias' = alias AND conteudo::jsonb ->> 'canal' = canal_do_dono AND conteudo::jsonb ->> 'dono' = id_do_dono::text AND conteudo::jsonb ->> 'politica' = hash_da_politica::text AND conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND conteudo::jsonb -> 'issues' = to_jsonb(issues) AND (valida_ate IS NULL OR conteudo::jsonb ->> 'paralelismo' = paralelismo::text) AND conteudo::jsonb ->> 'maximoDeIssues' IS NOT DISTINCT FROM maximo_de_issues::text AND (conteudo::jsonb ->> 'validaAte')::timestamptz IS NOT DISTINCT FROM valida_ate AND (conteudo::jsonb ->> 'formato' IS NOT DISTINCT FROM '3') = (valida_ate IS NULL) AND conteudo::jsonb ->> 'substitui' IS NOT DISTINCT FROM substitui::text AND COALESCE(conteudo::jsonb -> 'refazer', '[]'::jsonb) = to_jsonb(refazer)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "paralelismo BETWEEN 1 AND 16 AND ((valida_ate IS NOT NULL AND maximo_de_issues IS NOT NULL AND sessoes IS NULL AND maximo_de_issues BETWEEN 1 AND 100 AND valida_ate > criada_em AND valida_ate <= criada_em + interval '720 hours') OR (valida_ate IS NULL AND maximo_de_issues IS NULL AND sessoes IS NOT NULL AND sessoes BETWEEN 1 AND 16 AND cardinality(issues) = 0 AND cardinality(refazer) = 0)) AND cardinality(grupos) >= 1 AND cardinality(acoes) >= 1 AND acoes <@ ARRAY['dante.decidir_artefato', 'dante.entregar_artefato_do_roteiro', 'github.abrir_pull_request', 'github.atualizar_branch', 'github.disparar_ci', 'github.encaminhar_para_revisao', 'github.publicar_branch', 'github.reivindicar_issue']::text[]");

            migrationBuilder.CreateIndex(
                name: "IX_eventos_da_autorizacao_id_autorizacao_quando",
                schema: "orquestracao",
                table: "eventos_da_autorizacao",
                columns: new[] { "id_autorizacao", "quando" });

            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION orquestracao.proteger_autorizacao_previa() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'autorizações prévias não são removidas' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF TG_OP = 'INSERT' THEN
                        IF NEW.estado <> 0 OR NEW.confirmada_em IS NOT NULL THEN
                            RAISE EXCEPTION 'uma autorização prévia nasce como proposta' USING ERRCODE = 'restrict_violation';
                        END IF;
                        -- Operação permanente (AD-154): a capacidade nasce igual à do conteúdo confirmado pelo hash.
                        IF NEW.valida_ate IS NULL AND (NEW.conteudo::jsonb ->> 'paralelismo', NEW.conteudo::jsonb ->> 'sessoes')
                           IS DISTINCT FROM (NEW.paralelismo::text, NEW.sessoes::text) THEN
                            RAISE EXCEPTION 'a capacidade não é a do conteúdo da operação' USING ERRCODE = 'restrict_violation';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF (NEW.id, NEW.alias, NEW.canal_do_dono, NEW.id_do_dono, NEW.hash_da_politica, NEW.grupos, NEW.acoes, NEW.issues,
                        NEW.maximo_de_issues, NEW.criada_em, NEW.valida_ate, NEW.conteudo, NEW.hash, NEW.substitui, NEW.refazer)
                       IS DISTINCT FROM
                       (OLD.id, OLD.alias, OLD.canal_do_dono, OLD.id_do_dono, OLD.hash_da_politica, OLD.grupos, OLD.acoes, OLD.issues,
                        OLD.maximo_de_issues, OLD.criada_em, OLD.valida_ate, OLD.conteudo, OLD.hash, OLD.substitui, OLD.refazer)
                       OR (OLD.confirmada_em IS NOT NULL AND NEW.confirmada_em IS DISTINCT FROM OLD.confirmada_em) THEN
                        RAISE EXCEPTION 'o conteúdo de uma autorização prévia é imutável' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF (NEW.paralelismo, NEW.sessoes) IS DISTINCT FROM (OLD.paralelismo, OLD.sessoes) THEN
                        -- Só a capacidade, só da operação permanente em vigor, e sem outra mudança na mesma gravação.
                        IF OLD.valida_ate IS NOT NULL OR OLD.estado NOT IN (1, 2)
                           OR (NEW.estado, NEW.confirmada_em, NEW.encerrada_em, NEW.motivo)
                              IS DISTINCT FROM (OLD.estado, OLD.confirmada_em, OLD.encerrada_em, OLD.motivo) THEN
                            RAISE EXCEPTION 'a capacidade desta autorização é imutável' USING ERRCODE = 'restrict_violation';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF (OLD.estado, NEW.estado) NOT IN ((0, 1), (0, 3), (1, 2), (1, 3), (2, 1), (2, 3)) THEN
                        RAISE EXCEPTION 'transição inválida de autorização prévia: % → %', OLD.estado, NEW.estado
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    -- Troca (AD-143): a nova só entra depois de a substituída, do mesmo projeto e dono, encerrar.
                    IF OLD.estado = 0 AND NEW.estado = 1 AND NEW.substitui IS NOT NULL
                       AND NOT EXISTS (SELECT 1 FROM orquestracao.autorizacoes_previas s WHERE s.id = NEW.substitui AND s.estado = 3
                                       AND s.confirmada_em IS NOT NULL AND s.alias = NEW.alias AND s.canal_do_dono = NEW.canal_do_dono
                                       AND s.id_do_dono = NEW.id_do_dono) THEN
                        RAISE EXCEPTION 'a autorização substituída não encerrou' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE OR REPLACE FUNCTION orquestracao.proteger_issue_da_esteira() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    a orquestracao.autorizacoes_previas%ROWTYPE;
                    assumidas bigint;
                    em_andamento bigint;
                    anterior orquestracao.autorizacoes_previas%ROWTYPE;
                    repetidas bigint;
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'issues da esteira não são removidas' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF TG_OP = 'UPDATE' AND NEW.id_autorizacao IS DISTINCT FROM OLD.id_autorizacao THEN
                        -- Troca (AD-143): só o vínculo muda, e só para a autorização em vigor que substituiu a anterior e cobre por
                        -- inteiro a Issue, o grupo na versão da execução, as ações e a política.
                        IF (NEW.id, NEW.id_execucao, NEW.alias, NEW.issue, NEW.tentativa, NEW.estado, NEW.motivo, NEW.pull_request, NEW.criada_em, NEW.atualizada_em)
                           IS DISTINCT FROM
                           (OLD.id, OLD.id_execucao, OLD.alias, OLD.issue, OLD.tentativa, OLD.estado, OLD.motivo, OLD.pull_request, OLD.criada_em, OLD.atualizada_em)
                           OR OLD.estado = 1 THEN
                            RAISE EXCEPTION 'o vínculo da issue com a autorização é imutável' USING ERRCODE = 'restrict_violation';
                        END IF;
                        SELECT * INTO anterior FROM orquestracao.autorizacoes_previas WHERE id = OLD.id_autorizacao;
                        SELECT * INTO a FROM orquestracao.autorizacoes_previas WHERE id = NEW.id_autorizacao FOR UPDATE;
                        IF NOT FOUND OR a.estado <> 1 OR (a.valida_ate IS NOT NULL AND a.substitui IS DISTINCT FROM anterior.id) OR anterior.estado <> 3
                           OR a.alias <> OLD.alias OR (a.canal_do_dono, a.id_do_dono) <> (anterior.canal_do_dono, anterior.id_do_dono)
                           -- A operação permanente leva tudo, também do que parou sob autorização encerrada do projeto: política e grupo novos valem
                           -- para as próximas, e as ações, desde já (AD-154).
                           OR (a.valida_ate IS NOT NULL AND (
                               a.hash_da_politica <> anterior.hash_da_politica OR NOT anterior.acoes <@ a.acoes
                               OR NOT (cardinality(a.issues) = 0 OR OLD.issue = ANY (a.issues)) OR OLD.issue = ANY (a.refazer)
                               OR NOT EXISTS (SELECT 1 FROM orquestracao.roteiros_da_execucao r WHERE r.id_execucao = OLD.id_execucao
                                              AND r.nome_do_grupo || ':' || r.hash_da_versao_do_grupo = ANY (a.grupos))))
                           OR EXISTS (SELECT 1 FROM orquestracao.aprovacoes_de_acao p WHERE p.id_execucao = OLD.id_execucao
                                      AND p.id_autorizacao_previa = OLD.id_autorizacao AND p.estado IN (1, 5)) THEN
                            RAISE EXCEPTION 'a autorização prévia nova não cobre esta issue' USING ERRCODE = 'restrict_violation';
                        END IF;
                        SELECT count(*), count(*) FILTER (WHERE estado = 0) INTO assumidas, em_andamento
                        FROM orquestracao.issues_da_esteira WHERE id_autorizacao = a.id;
                        IF a.valida_ate IS NOT NULL
                           AND (assumidas >= a.maximo_de_issues OR (OLD.estado = 0 AND em_andamento >= a.paralelismo)) THEN
                            RAISE EXCEPTION 'limite da autorização prévia atingido' USING ERRCODE = 'restrict_violation';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF TG_OP = 'UPDATE' THEN
                        IF (NEW.id, NEW.id_autorizacao, NEW.id_execucao, NEW.alias, NEW.issue, NEW.tentativa, NEW.criada_em) IS DISTINCT FROM
                           (OLD.id, OLD.id_autorizacao, OLD.id_execucao, OLD.alias, OLD.issue, OLD.tentativa, OLD.criada_em)
                           OR (OLD.pull_request IS NOT NULL AND NEW.pull_request IS DISTINCT FROM OLD.pull_request)
                           OR OLD.estado = 1 OR (OLD.estado = 3 AND (NEW.estado <> 0 OR NEW.pull_request IS NOT NULL)) THEN
                            RAISE EXCEPTION 'o vínculo da issue com a autorização é imutável' USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF OLD.estado = 3 THEN
                            -- Reabertura (AD-144): roteiro que falhou, autorização em vigor e vaga livre.
                            SELECT * INTO a FROM orquestracao.autorizacoes_previas WHERE id = OLD.id_autorizacao FOR UPDATE;
                            IF a.estado <> 1 OR COALESCE(NEW.atualizada_em >= a.valida_ate, false)
                               OR NOT EXISTS (SELECT 1 FROM orquestracao.execucoes e WHERE e.id = OLD.id_execucao
                                              AND e.tipo = 2 AND e.estado = 8) THEN
                                RAISE EXCEPTION 'a issue encerrada não pode ser reaberta' USING ERRCODE = 'restrict_violation';
                            END IF;
                            SELECT count(*) INTO em_andamento FROM orquestracao.issues_da_esteira
                            WHERE id_autorizacao = a.id AND estado = 0;
                            IF em_andamento >= a.paralelismo THEN
                                RAISE EXCEPTION 'limite da autorização prévia atingido' USING ERRCODE = 'restrict_violation';
                            END IF;
                        END IF;
                        RETURN NEW;
                    END IF;
                    SELECT * INTO a FROM orquestracao.autorizacoes_previas WHERE id = NEW.id_autorizacao FOR UPDATE;
                    IF NOT FOUND OR a.estado <> 1 OR COALESCE(NEW.criada_em >= a.valida_ate, false) OR NEW.alias <> a.alias OR NEW.estado <> 0
                       OR NOT (cardinality(a.issues) = 0 OR NEW.issue = ANY (a.issues))
                       OR NOT EXISTS (SELECT 1 FROM orquestracao.execucoes e WHERE e.id = NEW.id_execucao
                                      AND e.id_execucao_raiz = e.id AND e.canal = a.canal_do_dono
                                      AND e.id_do_usuario_no_canal = a.id_do_dono) THEN
                        RAISE EXCEPTION 'a autorização prévia não cobre esta issue' USING ERRCODE = 'restrict_violation';
                    END IF;
                    -- O que ficou em qualquer autorização da cadeia de trocas já teve a sua vez. Só recomeça o que esta lista em refazer, e
                    -- só sem entrega, com a execução antiga encerrada e nenhuma ação dela ainda por rodar.
                    IF a.valida_ate IS NULL THEN
                        -- Operação permanente (AD-154): a Issue volta quando o GitHub a devolve à fila, uma vez de cada vez. A vez anterior, sob
                        -- qualquer autorização do projeto, terminou, e nenhuma ação dela ainda vai rodar.
                        IF NEW.tentativa <> 1 + (SELECT COALESCE(max(i.tentativa), 0) FROM orquestracao.issues_da_esteira i
                                                 WHERE i.id_autorizacao = a.id AND i.issue = NEW.issue)
                           OR EXISTS (SELECT 1 FROM orquestracao.issues_da_esteira i JOIN orquestracao.execucoes e ON e.id = i.id_execucao
                                      WHERE i.alias = NEW.alias AND i.issue = NEW.issue AND (i.estado IN (0, 2) OR e.estado NOT IN (7, 8, 9)
                                          OR EXISTS (SELECT 1 FROM orquestracao.aprovacoes_de_acao p
                                                     WHERE p.id_execucao = i.id_execucao AND p.estado IN (1, 5)))) THEN
                            RAISE EXCEPTION 'a vez anterior desta issue não terminou' USING ERRCODE = 'restrict_violation';
                        END IF;
                    ELSIF NEW.tentativa <> 1 THEN
                        RAISE EXCEPTION 'a autorização prévia assume a issue uma vez só' USING ERRCODE = 'restrict_violation';
                    ELSIF a.substitui IS NOT NULL THEN
                        WITH RECURSIVE cadeia AS (
                            SELECT s.id, s.substitui FROM orquestracao.autorizacoes_previas s WHERE s.id = a.substitui
                            UNION
                            SELECT s.id, s.substitui FROM orquestracao.autorizacoes_previas s JOIN cadeia c ON s.id = c.substitui)
                        SELECT count(*) INTO repetidas FROM orquestracao.issues_da_esteira i JOIN cadeia c ON c.id = i.id_autorizacao
                        JOIN orquestracao.execucoes e ON e.id = i.id_execucao
                        WHERE i.issue = NEW.issue AND (NOT NEW.issue = ANY (a.refazer) OR i.estado <> 3 OR i.pull_request IS NOT NULL
                            OR e.estado NOT IN (8, 9) OR EXISTS (SELECT 1 FROM orquestracao.aprovacoes_de_acao p
                                WHERE p.id_execucao = i.id_execucao AND p.estado IN (1, 5)));
                        IF repetidas > 0 THEN
                            RAISE EXCEPTION 'a issue já foi assumida sob uma autorização substituída' USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;
                    SELECT count(*), count(*) FILTER (WHERE estado = 0) INTO assumidas, em_andamento
                    FROM orquestracao.issues_da_esteira WHERE id_autorizacao = a.id;
                    IF COALESCE(assumidas >= a.maximo_de_issues, false) OR em_andamento >= a.paralelismo THEN
                        RAISE EXCEPTION 'limite da autorização prévia atingido' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE OR REPLACE FUNCTION orquestracao.conferir_autorizacao_previa_da_acao() RETURNS trigger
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
                          AND (a.valida_ate IS NULL
                               OR a.valida_ate > CASE WHEN NEW.estado = 1 THEN NEW.decidida_em ELSE NEW.iniciada_em END)
                          AND COALESCE(NEW.payload::jsonb -> 'parametros' ->> 'issue', i.issue::text) = i.issue::text
                        FOR SHARE OF a;
                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'a autorização prévia não cobre esta ação' USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE FUNCTION orquestracao.proteger_evento_da_autorizacao() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'eventos da autorização só são acrescentados' USING ERRCODE = 'restrict_violation';
                END $$;
                CREATE TRIGGER trg_eventos_da_autorizacao_protegidos BEFORE UPDATE OR DELETE ON orquestracao.eventos_da_autorizacao
                    FOR EACH ROW EXECUTE FUNCTION orquestracao.proteger_evento_da_autorizacao();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // As autorizações com prazo voltam como eram. Uma operação permanente não cabe no formato anterior: voltar é restaurar o backup.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM orquestracao.autorizacoes_previas WHERE valida_ate IS NULL) THEN
                        RAISE EXCEPTION 'há operação permanente gravada; restaure o backup anterior à migration' USING ERRCODE = 'restrict_violation';
                    END IF;
                END $$;
                DROP TRIGGER IF EXISTS trg_eventos_da_autorizacao_protegidos ON orquestracao.eventos_da_autorizacao;
                DROP FUNCTION IF EXISTS orquestracao.proteger_evento_da_autorizacao();

                CREATE OR REPLACE FUNCTION orquestracao.proteger_autorizacao_previa() RETURNS trigger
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
                        NEW.paralelismo, NEW.maximo_de_issues, NEW.criada_em, NEW.valida_ate, NEW.conteudo, NEW.hash, NEW.substitui, NEW.refazer)
                       IS DISTINCT FROM
                       (OLD.id, OLD.alias, OLD.canal_do_dono, OLD.id_do_dono, OLD.hash_da_politica, OLD.grupos, OLD.acoes, OLD.issues,
                        OLD.paralelismo, OLD.maximo_de_issues, OLD.criada_em, OLD.valida_ate, OLD.conteudo, OLD.hash, OLD.substitui, OLD.refazer)
                       OR (OLD.confirmada_em IS NOT NULL AND NEW.confirmada_em IS DISTINCT FROM OLD.confirmada_em) THEN
                        RAISE EXCEPTION 'o conteúdo de uma autorização prévia é imutável' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF (OLD.estado, NEW.estado) NOT IN ((0, 1), (0, 3), (1, 2), (1, 3), (2, 1), (2, 3)) THEN
                        RAISE EXCEPTION 'transição inválida de autorização prévia: % → %', OLD.estado, NEW.estado
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    -- Troca (AD-143): a nova só entra depois de a substituída, do mesmo projeto e dono, encerrar.
                    IF OLD.estado = 0 AND NEW.estado = 1 AND NEW.substitui IS NOT NULL
                       AND NOT EXISTS (SELECT 1 FROM orquestracao.autorizacoes_previas s WHERE s.id = NEW.substitui AND s.estado = 3
                                       AND s.confirmada_em IS NOT NULL AND s.alias = NEW.alias AND s.canal_do_dono = NEW.canal_do_dono
                                       AND s.id_do_dono = NEW.id_do_dono) THEN
                        RAISE EXCEPTION 'a autorização substituída não encerrou' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE OR REPLACE FUNCTION orquestracao.proteger_issue_da_esteira() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    a orquestracao.autorizacoes_previas%ROWTYPE;
                    assumidas bigint;
                    em_andamento bigint;
                    anterior orquestracao.autorizacoes_previas%ROWTYPE;
                    repetidas bigint;
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'issues da esteira não são removidas' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF TG_OP = 'UPDATE' AND NEW.id_autorizacao IS DISTINCT FROM OLD.id_autorizacao THEN
                        -- Troca (AD-143): só o vínculo muda, e só para a autorização em vigor que substituiu a anterior e cobre por
                        -- inteiro a Issue, o grupo na versão da execução, as ações e a política.
                        IF (NEW.id, NEW.id_execucao, NEW.alias, NEW.issue, NEW.estado, NEW.motivo, NEW.pull_request, NEW.criada_em, NEW.atualizada_em)
                           IS DISTINCT FROM
                           (OLD.id, OLD.id_execucao, OLD.alias, OLD.issue, OLD.estado, OLD.motivo, OLD.pull_request, OLD.criada_em, OLD.atualizada_em)
                           OR OLD.estado = 1 THEN
                            RAISE EXCEPTION 'o vínculo da issue com a autorização é imutável' USING ERRCODE = 'restrict_violation';
                        END IF;
                        SELECT * INTO anterior FROM orquestracao.autorizacoes_previas WHERE id = OLD.id_autorizacao;
                        SELECT * INTO a FROM orquestracao.autorizacoes_previas WHERE id = NEW.id_autorizacao FOR UPDATE;
                        IF NOT FOUND OR a.estado <> 1 OR a.substitui IS DISTINCT FROM anterior.id OR anterior.estado <> 3
                           OR a.alias <> OLD.alias OR a.hash_da_politica <> anterior.hash_da_politica OR NOT anterior.acoes <@ a.acoes
                           OR NOT (cardinality(a.issues) = 0 OR OLD.issue = ANY (a.issues)) OR OLD.issue = ANY (a.refazer)
                           OR NOT EXISTS (SELECT 1 FROM orquestracao.roteiros_da_execucao r WHERE r.id_execucao = OLD.id_execucao
                                          AND r.nome_do_grupo || ':' || r.hash_da_versao_do_grupo = ANY (a.grupos))
                           OR EXISTS (SELECT 1 FROM orquestracao.aprovacoes_de_acao p WHERE p.id_execucao = OLD.id_execucao
                                      AND p.id_autorizacao_previa = OLD.id_autorizacao AND p.estado IN (1, 5)) THEN
                            RAISE EXCEPTION 'a autorização prévia nova não cobre esta issue' USING ERRCODE = 'restrict_violation';
                        END IF;
                        SELECT count(*), count(*) FILTER (WHERE estado = 0) INTO assumidas, em_andamento
                        FROM orquestracao.issues_da_esteira WHERE id_autorizacao = a.id;
                        IF assumidas >= a.maximo_de_issues OR (OLD.estado = 0 AND em_andamento >= a.paralelismo) THEN
                            RAISE EXCEPTION 'limite da autorização prévia atingido' USING ERRCODE = 'restrict_violation';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF TG_OP = 'UPDATE' THEN
                        IF (NEW.id, NEW.id_autorizacao, NEW.id_execucao, NEW.alias, NEW.issue, NEW.criada_em) IS DISTINCT FROM
                           (OLD.id, OLD.id_autorizacao, OLD.id_execucao, OLD.alias, OLD.issue, OLD.criada_em)
                           OR (OLD.pull_request IS NOT NULL AND NEW.pull_request IS DISTINCT FROM OLD.pull_request)
                           OR OLD.estado = 1 OR (OLD.estado = 3 AND (NEW.estado <> 0 OR NEW.pull_request IS NOT NULL)) THEN
                            RAISE EXCEPTION 'o vínculo da issue com a autorização é imutável' USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF OLD.estado = 3 THEN
                            -- Reabertura (AD-144): roteiro que falhou, autorização em vigor e vaga livre.
                            SELECT * INTO a FROM orquestracao.autorizacoes_previas WHERE id = OLD.id_autorizacao FOR UPDATE;
                            IF a.estado <> 1 OR NEW.atualizada_em >= a.valida_ate
                               OR NOT EXISTS (SELECT 1 FROM orquestracao.execucoes e WHERE e.id = OLD.id_execucao
                                              AND e.tipo = 2 AND e.estado = 8) THEN
                                RAISE EXCEPTION 'a issue encerrada não pode ser reaberta' USING ERRCODE = 'restrict_violation';
                            END IF;
                            SELECT count(*) INTO em_andamento FROM orquestracao.issues_da_esteira
                            WHERE id_autorizacao = a.id AND estado = 0;
                            IF em_andamento >= a.paralelismo THEN
                                RAISE EXCEPTION 'limite da autorização prévia atingido' USING ERRCODE = 'restrict_violation';
                            END IF;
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
                    -- O que ficou em qualquer autorização da cadeia de trocas já teve a sua vez. Só recomeça o que esta lista em refazer, e
                    -- só sem entrega, com a execução antiga encerrada e nenhuma ação dela ainda por rodar.
                    IF a.substitui IS NOT NULL THEN
                        WITH RECURSIVE cadeia AS (
                            SELECT s.id, s.substitui FROM orquestracao.autorizacoes_previas s WHERE s.id = a.substitui
                            UNION
                            SELECT s.id, s.substitui FROM orquestracao.autorizacoes_previas s JOIN cadeia c ON s.id = c.substitui)
                        SELECT count(*) INTO repetidas FROM orquestracao.issues_da_esteira i JOIN cadeia c ON c.id = i.id_autorizacao
                        JOIN orquestracao.execucoes e ON e.id = i.id_execucao
                        WHERE i.issue = NEW.issue AND (NOT NEW.issue = ANY (a.refazer) OR i.estado <> 3 OR i.pull_request IS NOT NULL
                            OR e.estado NOT IN (8, 9) OR EXISTS (SELECT 1 FROM orquestracao.aprovacoes_de_acao p
                                WHERE p.id_execucao = i.id_execucao AND p.estado IN (1, 5)));
                        IF repetidas > 0 THEN
                            RAISE EXCEPTION 'a issue já foi assumida sob uma autorização substituída' USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;
                    SELECT count(*), count(*) FILTER (WHERE estado = 0) INTO assumidas, em_andamento
                    FROM orquestracao.issues_da_esteira WHERE id_autorizacao = a.id;
                    IF assumidas >= a.maximo_de_issues OR em_andamento >= a.paralelismo THEN
                        RAISE EXCEPTION 'limite da autorização prévia atingido' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE OR REPLACE FUNCTION orquestracao.conferir_autorizacao_previa_da_acao() RETURNS trigger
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
                """);

            migrationBuilder.DropTable(
                name: "eventos_da_autorizacao",
                schema: "orquestracao");

            migrationBuilder.DropIndex(
                name: "IX_issues_da_esteira_id_autorizacao_issue_tentativa",
                schema: "orquestracao",
                table: "issues_da_esteira");

            migrationBuilder.DropCheckConstraint(
                name: "ck_issues_da_esteira_estado",
                schema: "orquestracao",
                table: "issues_da_esteira");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropColumn(
                name: "tentativa",
                schema: "orquestracao",
                table: "issues_da_esteira");

            migrationBuilder.DropColumn(
                name: "sessoes",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "valida_ate",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "timestamp with time zone",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "maximo_de_issues",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_issues_da_esteira_id_autorizacao_issue",
                schema: "orquestracao",
                table: "issues_da_esteira",
                columns: new[] { "id_autorizacao", "issue" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_issues_da_esteira_estado",
                schema: "orquestracao",
                table: "issues_da_esteira",
                sql: "issue > 0 AND estado BETWEEN 0 AND 3 AND (pull_request IS NULL OR pull_request > 0)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "conteudo::jsonb ->> 'alias' = alias AND conteudo::jsonb ->> 'canal' = canal_do_dono AND conteudo::jsonb ->> 'dono' = id_do_dono::text AND conteudo::jsonb ->> 'politica' = hash_da_politica::text AND conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND conteudo::jsonb -> 'issues' = to_jsonb(issues) AND conteudo::jsonb ->> 'paralelismo' = paralelismo::text AND conteudo::jsonb ->> 'maximoDeIssues' = maximo_de_issues::text AND (conteudo::jsonb ->> 'validaAte')::timestamptz = valida_ate AND conteudo::jsonb ->> 'substitui' IS NOT DISTINCT FROM substitui::text AND COALESCE(conteudo::jsonb -> 'refazer', '[]'::jsonb) = to_jsonb(refazer)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "paralelismo BETWEEN 1 AND 16 AND maximo_de_issues BETWEEN 1 AND 100 AND valida_ate > criada_em AND valida_ate <= criada_em + interval '720 hours' AND cardinality(grupos) >= 1 AND cardinality(acoes) >= 1 AND acoes <@ ARRAY['dante.decidir_artefato', 'dante.entregar_artefato_do_roteiro', 'github.abrir_pull_request', 'github.atualizar_branch', 'github.disparar_ci', 'github.encaminhar_para_revisao', 'github.publicar_branch', 'github.reivindicar_issue']::text[]");
        }
    }
}
