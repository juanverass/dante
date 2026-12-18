using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    // #454 (AD-144): a Issue encerrada por fim de sessão pode voltar ao andamento. Só a função do trigger muda.
    /// <inheritdoc />
    public partial class ReabrirIssueRecuperavel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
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
                """);
        }
    }
}
