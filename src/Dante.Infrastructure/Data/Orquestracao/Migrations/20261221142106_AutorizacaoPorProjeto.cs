using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    // #419 (AD-112): autorização por projeto operacional, na mesma tabela. Alias, política e paralelismo ficam nulos só nela, e cada linha
    // cabe numa forma só; nenhuma linha existente muda de conteúdo, hash ou limite. Três triggers ganham a regra dela e um novo impede que
    // ela conduza Issues da esteira.
    /// <inheritdoc />
    public partial class AutorizacaoPorProjeto : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.AlterColumn<int>(
                name: "paralelismo",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "integer",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AlterColumn<string>(
                name: "hash_da_politica",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "character(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character(64)",
                oldFixedLength: true,
                oldMaxLength: 64);

            migrationBuilder.AlterColumn<string>(
                name: "alias",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64);

            migrationBuilder.AddColumn<List<string>>(
                name: "agentes",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'");

            migrationBuilder.AddColumn<Guid>(
                name: "id_projeto",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "maximo_de_usos",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "maximo_de_usos_por_dia",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "modelos",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'");

            migrationBuilder.CreateIndex(
                name: "ux_autorizacoes_previas_em_vigor_por_projeto",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                column: "id_projeto",
                unique: true,
                filter: "estado IN (1, 2)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "COALESCE((id_projeto IS NULL AND alias IS NOT NULL AND hash_da_politica IS NOT NULL AND paralelismo IS NOT NULL AND (conteudo::jsonb ->> 'criadaEm')::timestamptz = criada_em AND cardinality(agentes) = 0 AND cardinality(modelos) = 0 AND maximo_de_usos IS NULL AND maximo_de_usos_por_dia IS NULL AND conteudo::jsonb ->> 'alias' = alias AND conteudo::jsonb ->> 'canal' = canal_do_dono AND conteudo::jsonb ->> 'dono' = id_do_dono::text AND conteudo::jsonb ->> 'politica' = hash_da_politica::text AND conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND conteudo::jsonb -> 'issues' = to_jsonb(issues) AND (valida_ate IS NULL OR conteudo::jsonb ->> 'paralelismo' = paralelismo::text) AND conteudo::jsonb ->> 'maximoDeIssues' IS NOT DISTINCT FROM maximo_de_issues::text AND (conteudo::jsonb ->> 'validaAte')::timestamptz IS NOT DISTINCT FROM valida_ate AND (conteudo::jsonb ->> 'formato' IS NOT DISTINCT FROM '3') = (valida_ate IS NULL) AND conteudo::jsonb ->> 'substitui' IS NOT DISTINCT FROM substitui::text AND COALESCE(conteudo::jsonb -> 'refazer', '[]'::jsonb) = to_jsonb(refazer)), false) OR COALESCE((id_projeto IS NOT NULL AND alias IS NULL AND hash_da_politica IS NULL AND conteudo::jsonb ->> 'formato' = '4' AND conteudo::jsonb ->> 'projeto' = id_projeto::text AND (conteudo::jsonb ->> 'criadaEm')::timestamptz = criada_em AND conteudo::jsonb ->> 'canal' = canal_do_dono AND conteudo::jsonb ->> 'dono' = id_do_dono::text AND conteudo::jsonb -> 'acoes' = to_jsonb(acoes) AND conteudo::jsonb -> 'grupos' = to_jsonb(grupos) AND conteudo::jsonb -> 'agentes' = to_jsonb(agentes) AND conteudo::jsonb -> 'modelos' = to_jsonb(modelos) AND conteudo::jsonb ->> 'maximoDeUsos' = maximo_de_usos::text AND conteudo::jsonb ->> 'maximoDeUsosPorDia' = maximo_de_usos_por_dia::text AND (conteudo::jsonb ->> 'validaAte')::timestamptz = valida_ate), false)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                sql: "COALESCE(id_projeto IS NULL AND paralelismo BETWEEN 1 AND 16 AND ((valida_ate IS NOT NULL AND maximo_de_issues IS NOT NULL AND sessoes IS NULL AND maximo_de_issues BETWEEN 1 AND 100 AND valida_ate > criada_em AND valida_ate <= criada_em + interval '720 hours') OR (valida_ate IS NULL AND maximo_de_issues IS NULL AND sessoes IS NOT NULL AND sessoes BETWEEN 1 AND 16 AND cardinality(issues) = 0 AND cardinality(refazer) = 0)) AND cardinality(grupos) >= 1 AND cardinality(acoes) >= 1 AND acoes <@ ARRAY['dante.decidir_artefato', 'dante.entregar_artefato_do_roteiro', 'github.abrir_pull_request', 'github.atualizar_branch', 'github.disparar_ci', 'github.encaminhar_para_revisao', 'github.publicar_branch', 'github.reivindicar_issue']::text[], false) OR COALESCE(id_projeto IS NOT NULL AND paralelismo IS NULL AND sessoes IS NULL AND maximo_de_issues IS NULL AND substitui IS NULL AND cardinality(issues) = 0 AND cardinality(refazer) = 0 AND valida_ate > criada_em AND valida_ate <= criada_em + interval '720 hours' AND (confirmada_em IS NULL OR (confirmada_em >= criada_em AND confirmada_em < valida_ate)) AND maximo_de_usos BETWEEN 1 AND 10000 AND maximo_de_usos_por_dia BETWEEN 1 AND maximo_de_usos AND cardinality(grupos) <= 4 AND cardinality(agentes) <= 16 AND cardinality(grupos) + cardinality(agentes) >= 1 AND cardinality(modelos) <= 20 AND cardinality(acoes) >= 1 AND acoes <@ ARRAY['conector.executar', 'mensagem.enviar', 'planilha.escrever']::text[] AND array_position(grupos, NULL) IS NULL AND array_position(agentes, NULL) IS NULL AND array_position(acoes, NULL) IS NULL AND array_position(modelos, NULL) IS NULL AND (cardinality(modelos) = 0 OR array_to_string(modelos, ' ') ~ '^[0-9a-f]{64}( [0-9a-f]{64})*$') AND (cardinality(modelos) > 0 OR NOT (acoes && ARRAY['mensagem.enviar']::text[])) AND (cardinality(modelos) = 0 OR acoes && ARRAY['conector.executar', 'mensagem.enviar', 'planilha.escrever']::text[]), false)");

            migrationBuilder.AddForeignKey(
                name: "FK_autorizacoes_previas_projetos_operacionais_id_projeto",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                column: "id_projeto",
                principalSchema: "orquestracao",
                principalTable: "projetos_operacionais",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql("""
                CREATE FUNCTION orquestracao.conferir_projeto_da_autorizacao(nova orquestracao.autorizacoes_previas) RETURNS void
                LANGUAGE plpgsql AS $$
                DECLARE
                    p orquestracao.projetos_operacionais%ROWTYPE;
                BEGIN
                    -- FOR SHARE: arquivar o projeto ou tirar dele um participante espera esta gravação, ou esta vê a mudança.
                    SELECT * INTO p FROM orquestracao.projetos_operacionais WHERE id = nova.id_projeto FOR SHARE;
                    IF NOT FOUND OR p.estado <> 0 OR (p.canal_do_dono, p.id_do_dono) <> (nova.canal_do_dono, nova.id_do_dono)
                       OR EXISTS (SELECT 1 FROM unnest(nova.grupos) g WHERE (split_part(g, ':', 1) = ANY (p.grupos)) IS NOT TRUE)
                       OR EXISTS (SELECT 1 FROM unnest(nova.agentes) g WHERE (split_part(g, ':', 1) = ANY (p.agentes)) IS NOT TRUE) THEN
                        RAISE EXCEPTION 'a autorização não é de um projeto ativo do dono com estes participantes'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                END $$;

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
                        -- Por projeto (AD-112): do mesmo dono, ativo, e só com equipes e agentes que participam dele.
                        IF NEW.id_projeto IS NOT NULL THEN
                            PERFORM orquestracao.conferir_projeto_da_autorizacao(NEW);
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF (NEW.id, NEW.alias, NEW.canal_do_dono, NEW.id_do_dono, NEW.hash_da_politica, NEW.grupos, NEW.acoes, NEW.issues,
                        NEW.maximo_de_issues, NEW.criada_em, NEW.valida_ate, NEW.conteudo, NEW.hash, NEW.substitui, NEW.refazer,
                        NEW.id_projeto, NEW.agentes, NEW.modelos, NEW.maximo_de_usos, NEW.maximo_de_usos_por_dia)
                       IS DISTINCT FROM
                       (OLD.id, OLD.alias, OLD.canal_do_dono, OLD.id_do_dono, OLD.hash_da_politica, OLD.grupos, OLD.acoes, OLD.issues,
                        OLD.maximo_de_issues, OLD.criada_em, OLD.valida_ate, OLD.conteudo, OLD.hash, OLD.substitui, OLD.refazer,
                        OLD.id_projeto, OLD.agentes, OLD.modelos, OLD.maximo_de_usos, OLD.maximo_de_usos_por_dia)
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
                    IF OLD.estado = 0 AND NEW.estado = 1 AND NEW.id_projeto IS NOT NULL THEN
                        PERFORM orquestracao.conferir_projeto_da_autorizacao(NEW);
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

                CREATE OR REPLACE FUNCTION orquestracao.conferir_autorizacao_previa_da_acao() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    aut orquestracao.autorizacoes_previas%ROWTYPE;
                    quando timestamptz;
                    usos bigint;
                    na_janela bigint;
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
                    IF NEW.id_autorizacao_previa IS NOT NULL AND NEW.estado IN (1, 5) AND NEW.estado <> OLD.estado
                       AND EXISTS (SELECT 1 FROM orquestracao.autorizacoes_previas x WHERE x.id = NEW.id_autorizacao_previa
                                   AND x.id_projeto IS NOT NULL) THEN
                        -- Por projeto (AD-112). Aprovar trava a autorização (FOR UPDATE) e conta os usos depois da trava: em READ COMMITTED a
                        -- contagem vê o que outra aprovação gravou antes de soltá-la, então pedidos simultâneos nunca passam do limite. Começar
                        -- a execução trava em FOR SHARE, como no formato da esteira: pausar ou revogar espera, ou esta vê a pausa.
                        quando := CASE WHEN NEW.estado = 1 THEN NEW.decidida_em ELSE NEW.iniciada_em END;
                        IF NEW.estado = 1 THEN
                            IF current_setting('transaction_isolation') <> 'read committed' THEN
                                RAISE EXCEPTION 'a autorização do projeto só aprova em READ COMMITTED (isolamento atual: %)',
                                    current_setting('transaction_isolation') USING ERRCODE = 'restrict_violation';
                            END IF;
                            SELECT * INTO aut FROM orquestracao.autorizacoes_previas WHERE id = NEW.id_autorizacao_previa FOR UPDATE;
                        ELSE
                            SELECT * INTO aut FROM orquestracao.autorizacoes_previas WHERE id = NEW.id_autorizacao_previa FOR SHARE;
                        END IF;
                        IF (aut.estado = 1 AND aut.canal_do_dono = NEW.canal_do_dono AND aut.id_do_dono = NEW.id_do_dono
                            AND NEW.acao = ANY (aut.acoes) AND NEW.alvo IS NULL AND aut.valida_ate > quando
                            -- Criação ≤ confirmação ≤ uso < vencimento: nada é aprovado nem começa antes de a autorização valer.
                            AND aut.criada_em <= aut.confirmada_em AND aut.confirmada_em <= quando
                            AND NEW.id_versao_do_solicitante IS NOT NULL
                            AND EXISTS (SELECT 1 FROM orquestracao.execucoes e JOIN orquestracao.demandas d ON d.id = e.id_demanda
                                        WHERE e.id = NEW.id_execucao AND d.id_projeto = aut.id_projeto)
                            AND (EXISTS (SELECT 1 FROM orquestracao.versoes_de_agente v JOIN orquestracao.agentes g ON g.id = v.id_agente
                                         WHERE v.id = NEW.id_versao_do_solicitante
                                           AND v.hash_da_configuracao = NEW.hash_da_versao_do_solicitante
                                           AND g.handle || ':' || v.hash_da_configuracao = ANY (aut.agentes))
                                 -- A equipe só cobre o agente que participa da versão dela congelada na execução raiz.
                                 OR EXISTS (SELECT 1 FROM orquestracao.execucoes r
                                            JOIN orquestracao.versoes_de_grupo v ON v.id = r.id_versao_do_grupo
                                            JOIN orquestracao.grupos_de_agentes g ON g.id = v.id_grupo
                                            JOIN orquestracao.participantes_de_grupo p ON p.id_versao_do_grupo = v.id
                                            JOIN orquestracao.versoes_de_agente va ON va.id_agente = p.id_agente
                                            WHERE r.id = NEW.id_execucao_raiz AND g.nome || ':' || v.hash_da_configuracao = ANY (aut.grupos)
                                              AND va.id = NEW.id_versao_do_solicitante
                                              AND va.hash_da_configuracao = NEW.hash_da_versao_do_solicitante))
                            -- Texto livre só a partir de um modelo aprovado: o hash declarado está no conteúdo e é o SHA-256 do próprio texto.
                            AND (NEW.acao <> 'mensagem.enviar'
                                 OR ((NEW.payload::jsonb -> 'parametros' ->> 'modelo_hash') = ANY (aut.modelos)
                                     AND encode(sha256(convert_to(NEW.payload::jsonb -> 'parametros' ->> 'conteudo', 'UTF8')), 'hex')
                                         = NEW.payload::jsonb -> 'parametros' ->> 'modelo_hash'))
                            -- Num JSON, cada texto, valor ou chave, isolado ou aninhado, é o de um modelo aprovado; sem modelo, nenhum texto.
                            -- Correspondência positiva (= ANY ... IS NOT TRUE): um NULL na lista nunca vira aprovação silenciosa.
                            AND NOT EXISTS (
                                SELECT 1 FROM (VALUES ('conector.executar', 'argumentos'), ('planilha.escrever', 'valores')) j(acao, parametro)
                                CROSS JOIN LATERAL (SELECT (NEW.payload::jsonb -> 'parametros' ->> j.parametro)::jsonb AS valor) v
                                WHERE j.acao = NEW.acao
                                  AND (v.valor IS NULL
                                       OR EXISTS (SELECT 1 FROM jsonb_path_query(v.valor, 'strict $.** ? (@.type() == "string")') t(texto)
                                                  WHERE (encode(sha256(convert_to(t.texto #>> '{}', 'UTF8')), 'hex') = ANY (aut.modelos)) IS NOT TRUE)
                                       OR EXISTS (SELECT 1 FROM jsonb_path_query(v.valor,
                                                      'strict $.** ? (@.type() == "object").keyvalue().key') c(chave)
                                                  WHERE (encode(sha256(convert_to(c.chave #>> '{}', 'UTF8')), 'hex') = ANY (aut.modelos)) IS NOT TRUE)))) IS NOT TRUE THEN
                            RAISE EXCEPTION 'a autorização do projeto não cobre esta ação' USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF NEW.estado = 1 THEN
                            SELECT count(*), count(*) FILTER (WHERE p.decidida_em > NEW.decidida_em - interval '24 hours')
                            INTO usos, na_janela
                            FROM orquestracao.aprovacoes_de_acao p WHERE p.id_autorizacao_previa = aut.id AND p.id <> NEW.id;
                            IF usos >= aut.maximo_de_usos OR na_janela >= aut.maximo_de_usos_por_dia THEN
                                RAISE EXCEPTION 'limite de uso da autorização do projeto atingido' USING ERRCODE = 'restrict_violation';
                            END IF;
                        END IF;
                        RETURN NEW;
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

                CREATE FUNCTION orquestracao.recusar_issue_da_autorizacao_do_projeto() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM orquestracao.autorizacoes_previas a WHERE a.id = NEW.id_autorizacao AND a.id_projeto IS NOT NULL) THEN
                        RAISE EXCEPTION 'a autorização por projeto não conduz issues da esteira' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER trg_issues_da_esteira_sem_autorizacao_do_projeto BEFORE INSERT OR UPDATE OF id_autorizacao
                    ON orquestracao.issues_da_esteira
                    FOR EACH ROW EXECUTE FUNCTION orquestracao.recusar_issue_da_autorizacao_do_projeto();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Voltar só é possível sem autorização por projeto gravada: o formato anterior não a comporta.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM orquestracao.autorizacoes_previas WHERE id_projeto IS NOT NULL) THEN
                        RAISE EXCEPTION 'há autorização por projeto gravada; restaure o backup anterior à migration' USING ERRCODE = 'restrict_violation';
                    END IF;
                END $$;
                DROP TRIGGER IF EXISTS trg_issues_da_esteira_sem_autorizacao_do_projeto ON orquestracao.issues_da_esteira;
                DROP FUNCTION IF EXISTS orquestracao.recusar_issue_da_autorizacao_do_projeto();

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

                DROP FUNCTION IF EXISTS orquestracao.conferir_projeto_da_autorizacao(orquestracao.autorizacoes_previas);
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_autorizacoes_previas_projetos_operacionais_id_projeto",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropIndex(
                name: "ux_autorizacoes_previas_em_vigor_por_projeto",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_conteudo",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autorizacoes_previas_limites",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropColumn(
                name: "agentes",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropColumn(
                name: "id_projeto",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropColumn(
                name: "maximo_de_usos",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropColumn(
                name: "maximo_de_usos_por_dia",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.DropColumn(
                name: "modelos",
                schema: "orquestracao",
                table: "autorizacoes_previas");

            migrationBuilder.AlterColumn<int>(
                name: "paralelismo",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "integer",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "hash_da_politica",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "character(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "character(64)",
                oldFixedLength: true,
                oldMaxLength: 64,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "alias",
                schema: "orquestracao",
                table: "autorizacoes_previas",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64,
                oldNullable: true);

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
        }
    }
}
