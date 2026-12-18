using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    // #452 (AD-143): uma autorização substitui a outra com a fila andando. As colunas novas entram no conteúdo só quando usadas, então o
    // hash das autorizações existentes não muda; os dois triggers conferem a troca e cada transferência.
    /// <inheritdoc />
    public partial class TrocaDeAutorizacao : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.AddColumn<List<int>>(
                name: "refazer",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "integer[]",
                nullable: false,
                defaultValueSql: "'{}'");

            migrationBuilder.AddColumn<Guid>(
                name: "substitui",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_autorizacoes_previas_substitui",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                column: "substitui");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "conteudo::jsonb ->> 'alias' = alias AND conteudo::jsonb ->> 'canal' = canal_do_dono AND conteudo::jsonb ->> 'dono' = id_do_dono::text AND conteudo::jsonb ->> 'politica' = hash_da_politica::text AND conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND conteudo::jsonb -> 'issues' = to_jsonb(issues) AND conteudo::jsonb ->> 'paralelismo' = paralelismo::text AND conteudo::jsonb ->> 'maximoDeIssues' = maximo_de_issues::text AND (conteudo::jsonb ->> 'validaAte')::timestamptz = valida_ate AND conteudo::jsonb ->> 'substitui' IS NOT DISTINCT FROM substitui::text AND COALESCE(conteudo::jsonb -> 'refazer', '[]'::jsonb) = to_jsonb(refazer)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_substituicao",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "(substitui IS NULL OR substitui <> id) AND (cardinality(refazer) = 0 OR substitui IS NOT NULL) AND (cardinality(issues) = 0 OR refazer <@ issues)");

            migrationBuilder.AddForeignKey(
                name: "FK_autorizacoes_previas_autorizacoes_previas_substitui",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                column: "substitui",
                principalSchema: "orquestracao",
                principalTable: "autorizacoes_previas",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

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
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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

                CREATE OR REPLACE FUNCTION orquestracao.proteger_issue_da_esteira() RETURNS trigger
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
                    SELECT count(*), count(*) FILTER (WHERE estado = 0) INTO assumidas, em_andamento
                    FROM orquestracao.issues_da_esteira WHERE id_autorizacao = a.id;
                    IF assumidas >= a.maximo_de_issues OR em_andamento >= a.paralelismo THEN
                        RAISE EXCEPTION 'limite da autorização prévia atingido' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_autorizacoes_previas_autorizacoes_previas_substitui",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropIndex(
                name: "IX_autorizacoes_previas_substitui",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_substituicao",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropColumn(
                name: "refazer",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropColumn(
                name: "substitui",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "conteudo::jsonb ->> 'alias' = alias AND conteudo::jsonb ->> 'canal' = canal_do_dono AND conteudo::jsonb ->> 'dono' = id_do_dono::text AND conteudo::jsonb ->> 'politica' = hash_da_politica::text AND conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND conteudo::jsonb -> 'issues' = to_jsonb(issues) AND conteudo::jsonb ->> 'paralelismo' = paralelismo::text AND conteudo::jsonb ->> 'maximoDeIssues' = maximo_de_issues::text AND (conteudo::jsonb ->> 'validaAte')::timestamptz = valida_ate");
        }
    }
}
