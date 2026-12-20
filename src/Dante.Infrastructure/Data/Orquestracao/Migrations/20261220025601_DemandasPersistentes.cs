using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dante.Infrastructure.Data.Orquestracao.Migrations
{
    // #399 (AD-103): projeto operacional e demanda persistente, independentes de repositório Git. Três tabelas novas, a sequência D…,
    // a referência opcional da execução à demanda (execuções existentes ficam sem demanda) e quatro triggers que repetem as regras do domínio.
    /// <inheritdoc />
    public partial class DemandasPersistentes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateSequence(
                name: "seq_numero_da_demanda",
                schema: "orquestracao");

            migrationBuilder.AddColumn<Guid>(
                name: "id_demanda",
                schema: "orquestracao",
                table: "execucoes",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "projetos_operacionais",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    chave = table.Column<string>(type: "character varying(31)", maxLength: 31, nullable: false),
                    nome = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    canal_do_dono = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    id_do_dono = table.Column<long>(type: "bigint", nullable: false),
                    aliases_de_repositorio = table.Column<string[]>(type: "text[]", nullable: false),
                    grupos = table.Column<string[]>(type: "text[]", nullable: false),
                    agentes = table.Column<string[]>(type: "text[]", nullable: false),
                    id_espaco_do_brain = table.Column<Guid>(type: "uuid", nullable: true),
                    id_projeto_do_brain = table.Column<Guid>(type: "uuid", nullable: true),
                    criado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    atualizado_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_projetos_operacionais", x => x.id);
                    table.CheckConstraint("ck_projetos_operacionais_brain", "id_projeto_do_brain IS NULL OR id_espaco_do_brain IS NOT NULL");
                    table.CheckConstraint("ck_projetos_operacionais_chave", "chave ~ '^[a-z][a-z0-9-]{1,30}$'");
                    table.CheckConstraint("ck_projetos_operacionais_estado", "estado BETWEEN 0 AND 1");
                    table.CheckConstraint("ck_projetos_operacionais_participantes", "cardinality(grupos) + cardinality(agentes) >= 1");
                });

            migrationBuilder.CreateTable(
                name: "demandas",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    numero = table.Column<long>(type: "bigint", nullable: false),
                    id_projeto = table.Column<Guid>(type: "uuid", nullable: false),
                    canal_do_dono = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    id_do_dono = table.Column<long>(type: "bigint", nullable: false),
                    titulo = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    objetivo = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: false),
                    hash_do_objetivo_original = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    criterios_de_aceite = table.Column<string[]>(type: "text[]", nullable: false),
                    tipo_de_destinatario = table.Column<int>(type: "integer", nullable: false),
                    destinatario = table.Column<string>(type: "character varying(31)", maxLength: 31, nullable: false),
                    prioridade = table.Column<int>(type: "integer", nullable: false),
                    prazo = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    origem = table.Column<int>(type: "integer", nullable: false),
                    referencia_da_origem = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    chave_de_deduplicacao = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    motivo = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    atualizada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_demandas", x => x.id);
                    table.CheckConstraint("ck_demandas_criterios", "estado IN (0, 5) OR cardinality(criterios_de_aceite) >= 1");
                    table.CheckConstraint("ck_demandas_destinatario", "destinatario ~ '^[a-z][a-z0-9-]{1,30}$'");
                    table.CheckConstraint("ck_demandas_enums", "estado BETWEEN 0 AND 5 AND prioridade BETWEEN 0 AND 3 AND tipo_de_destinatario BETWEEN 0 AND 1 AND origem BETWEEN 0 AND 3");
                    table.CheckConstraint("ck_demandas_hash_do_objetivo", "hash_do_objetivo_original ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_demandas_numero_positivo", "numero > 0");
                    table.CheckConstraint("ck_demandas_prazo", "prazo IS NULL OR prazo > criada_em");
                    table.ForeignKey(
                        name: "FK_demandas_projetos_operacionais_id_projeto",
                        column: x => x.id_projeto,
                        principalSchema: "orquestracao",
                        principalTable: "projetos_operacionais",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dependencias_de_demanda",
                schema: "orquestracao",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    id_demanda = table.Column<Guid>(type: "uuid", nullable: false),
                    id_depende_de = table.Column<Guid>(type: "uuid", nullable: false),
                    criada_em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependencias_de_demanda", x => x.id);
                    table.CheckConstraint("ck_dependencias_de_demanda_distintas", "id_demanda <> id_depende_de");
                    table.ForeignKey(
                        name: "FK_dependencias_de_demanda_demandas_id_demanda",
                        column: x => x.id_demanda,
                        principalSchema: "orquestracao",
                        principalTable: "demandas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_dependencias_de_demanda_demandas_id_depende_de",
                        column: x => x.id_depende_de,
                        principalSchema: "orquestracao",
                        principalTable: "demandas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_execucoes_id_demanda",
                schema: "orquestracao",
                table: "execucoes",
                column: "id_demanda");

            migrationBuilder.CreateIndex(
                name: "IX_demandas_canal_do_dono_id_do_dono_estado",
                schema: "orquestracao",
                table: "demandas",
                columns: new[] { "canal_do_dono", "id_do_dono", "estado" });

            migrationBuilder.CreateIndex(
                name: "IX_demandas_id_projeto_chave_de_deduplicacao",
                schema: "orquestracao",
                table: "demandas",
                columns: new[] { "id_projeto", "chave_de_deduplicacao" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_demandas_numero",
                schema: "orquestracao",
                table: "demandas",
                column: "numero",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_dependencias_de_demanda_id_demanda_id_depende_de",
                schema: "orquestracao",
                table: "dependencias_de_demanda",
                columns: new[] { "id_demanda", "id_depende_de" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_dependencias_de_demanda_id_depende_de",
                schema: "orquestracao",
                table: "dependencias_de_demanda",
                column: "id_depende_de");

            migrationBuilder.CreateIndex(
                name: "IX_projetos_operacionais_canal_do_dono_id_do_dono",
                schema: "orquestracao",
                table: "projetos_operacionais",
                columns: new[] { "canal_do_dono", "id_do_dono" });

            migrationBuilder.CreateIndex(
                name: "IX_projetos_operacionais_chave",
                schema: "orquestracao",
                table: "projetos_operacionais",
                column: "chave",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_execucoes_demandas_id_demanda",
                schema: "orquestracao",
                table: "execucoes",
                column: "id_demanda",
                principalSchema: "orquestracao",
                principalTable: "demandas",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // Regras repetidas no banco (AD-103): nenhuma gravação fora do domínio remove linhas, troca identidade, faz
            // transição ilegal, cria demanda em projeto arquivado ou de outro dono, ou fecha um ciclo de dependências.
            migrationBuilder.Sql("""
                -- As conferências abaixo que leem outras linhas (ciclo, demandas em aberto, dependências concluídas) contam
                -- com o snapshot por comando de READ COMMITTED: depois da trava, cada consulta vê o último commit. Em
                -- REPEATABLE READ ou SERIALIZABLE o snapshot fica fixo no início da transação, e duas transações poderiam
                -- gravar juntas o que cada uma recusaria sozinha (A→B e B→A). Esse isolamento é recusado, sem alternativa.
                CREATE OR REPLACE FUNCTION orquestracao.exigir_read_committed() RETURNS void
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'projetos operacionais e demandas só são gravados em READ COMMITTED (isolamento atual: %)',
                            current_setting('transaction_isolation') USING ERRCODE = 'restrict_violation';
                    END IF;
                END $$;

                -- Grupo ou agente que entra num projeto tem de existir e não estar arquivado no momento da gravação. A trava
                -- FOR SHARE espera o arquivamento concorrente e, em READ COMMITTED, relê a linha já atualizada; o
                -- arquivamento posterior espera o commit desta gravação. Conferir só na aplicação não basta: uma leitura
                -- antiga do mesmo escopo deixaria passar o participante já arquivado.
                CREATE OR REPLACE FUNCTION orquestracao.conferir_participantes_do_projeto(novos_grupos text[], novos_agentes text[])
                RETURNS void LANGUAGE plpgsql AS $$
                DECLARE
                    item text;
                    estado_atual integer;
                BEGIN
                    FOREACH item IN ARRAY coalesce(novos_grupos, '{}') LOOP
                        SELECT g.estado INTO estado_atual FROM orquestracao.grupos_de_agentes g WHERE g.nome = item FOR SHARE;
                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'o grupo % não existe', item USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF estado_atual = 2 THEN
                            RAISE EXCEPTION 'o grupo % está arquivado', item USING ERRCODE = 'restrict_violation';
                        END IF;
                    END LOOP;
                    FOREACH item IN ARRAY coalesce(novos_agentes, '{}') LOOP
                        SELECT a.estado INTO estado_atual FROM orquestracao.agentes a WHERE a.handle = item FOR SHARE;
                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'o agente % não existe', item USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF estado_atual = 2 THEN
                            RAISE EXCEPTION 'o agente % está arquivado', item USING ERRCODE = 'restrict_violation';
                        END IF;
                    END LOOP;
                END $$;

                CREATE OR REPLACE FUNCTION orquestracao.proteger_projeto_operacional() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    sem_participante text;
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'projetos operacionais não são removidos' USING ERRCODE = 'restrict_violation';
                    END IF;
                    PERFORM orquestracao.exigir_read_committed();
                    IF TG_OP = 'INSERT' THEN
                        IF NEW.estado <> 0 THEN
                            RAISE EXCEPTION 'um projeto operacional nasce ativo' USING ERRCODE = 'restrict_violation';
                        END IF;
                        PERFORM orquestracao.conferir_participantes_do_projeto(NEW.grupos, NEW.agentes);
                        RETURN NEW;
                    END IF;
                    IF (NEW.id, NEW.chave, NEW.canal_do_dono, NEW.id_do_dono, NEW.criado_em)
                       IS DISTINCT FROM (OLD.id, OLD.chave, OLD.canal_do_dono, OLD.id_do_dono, OLD.criado_em) THEN
                        RAISE EXCEPTION 'chave e dono do projeto operacional são imutáveis' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF OLD.estado = 1 THEN
                        RAISE EXCEPTION 'projeto operacional arquivado não muda' USING ERRCODE = 'restrict_violation';
                    END IF;
                    -- Quem entra é conferido (existe e não está arquivado). Quem sai não pode ser o destinatário de demanda em
                    -- aberto do projeto: removido ou substituído, deixaria a demanda sem destinatário participante. A demanda
                    -- nova trava o projeto (FOR SHARE) até o commit; esta alteração espera e então a vê, e vice-versa.
                    IF (NEW.grupos, NEW.agentes) IS DISTINCT FROM (OLD.grupos, OLD.agentes) THEN
                        PERFORM orquestracao.conferir_participantes_do_projeto(
                            ARRAY(SELECT unnest(NEW.grupos) EXCEPT SELECT unnest(OLD.grupos)),
                            ARRAY(SELECT unnest(NEW.agentes) EXCEPT SELECT unnest(OLD.agentes)));
                        SELECT d.destinatario INTO sem_participante FROM orquestracao.demandas d
                        WHERE d.id_projeto = NEW.id AND d.estado NOT IN (4, 5)
                          AND ((d.tipo_de_destinatario = 0 AND NOT (d.destinatario = ANY (coalesce(NEW.agentes, '{}'))))
                               OR (d.tipo_de_destinatario = 1 AND NOT (d.destinatario = ANY (coalesce(NEW.grupos, '{}')))))
                        ORDER BY d.numero LIMIT 1;
                        IF FOUND THEN
                            RAISE EXCEPTION 'o participante % tem demanda em aberto e não sai do projeto', sem_participante
                                USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;
                    -- A demanda nova trava o projeto (FOR SHARE) até o commit: arquivar espera e então vê a demanda.
                    IF NEW.estado = 1 AND EXISTS (SELECT 1 FROM orquestracao.demandas d
                                                  WHERE d.id_projeto = NEW.id AND d.estado NOT IN (4, 5)) THEN
                        RAISE EXCEPTION 'projeto operacional com demanda em aberto não é arquivado'
                            USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE TRIGGER trg_projetos_operacionais_protegidos BEFORE INSERT OR UPDATE OR DELETE ON orquestracao.projetos_operacionais
                FOR EACH ROW EXECUTE FUNCTION orquestracao.proteger_projeto_operacional();

                CREATE OR REPLACE FUNCTION orquestracao.proteger_demanda() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    p orquestracao.projetos_operacionais%ROWTYPE;
                    conteudo_mudou boolean;
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'demandas não são removidas' USING ERRCODE = 'restrict_violation';
                    END IF;
                    PERFORM orquestracao.exigir_read_committed();
                    IF TG_OP = 'INSERT' THEN
                        IF NEW.estado NOT IN (0, 1) THEN
                            RAISE EXCEPTION 'uma demanda nasce em rascunho ou pronta' USING ERRCODE = 'restrict_violation';
                        END IF;
                        conteudo_mudou := true;
                    ELSE
                        IF (NEW.id, NEW.numero, NEW.id_projeto, NEW.canal_do_dono, NEW.id_do_dono, NEW.origem, NEW.referencia_da_origem,
                            NEW.chave_de_deduplicacao, NEW.criada_em)
                           IS DISTINCT FROM
                           (OLD.id, OLD.numero, OLD.id_projeto, OLD.canal_do_dono, OLD.id_do_dono, OLD.origem, OLD.referencia_da_origem,
                            OLD.chave_de_deduplicacao, OLD.criada_em) THEN
                            RAISE EXCEPTION 'a identidade da demanda é imutável' USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF OLD.estado IN (4, 5) THEN
                            RAISE EXCEPTION 'demanda encerrada não muda' USING ERRCODE = 'restrict_violation';
                        END IF;
                        conteudo_mudou := (NEW.titulo, NEW.objetivo, NEW.hash_do_objetivo_original, NEW.criterios_de_aceite,
                                           NEW.tipo_de_destinatario, NEW.destinatario, NEW.prioridade, NEW.prazo)
                                          IS DISTINCT FROM
                                          (OLD.titulo, OLD.objetivo, OLD.hash_do_objetivo_original, OLD.criterios_de_aceite,
                                           OLD.tipo_de_destinatario, OLD.destinatario, OLD.prioridade, OLD.prazo);
                        IF conteudo_mudou AND OLD.estado <> 0 THEN
                            RAISE EXCEPTION 'o conteúdo da demanda só muda em rascunho' USING ERRCODE = 'restrict_violation';
                        END IF;
                        -- As mesmas transições de Demanda.Transicoes.
                        IF NEW.estado <> OLD.estado AND (OLD.estado, NEW.estado) NOT IN
                           ((0, 1), (0, 5), (1, 0), (1, 2), (1, 5), (2, 1), (2, 3), (2, 4), (2, 5), (3, 2), (3, 5)) THEN
                            RAISE EXCEPTION 'transição inválida de demanda: % → %', OLD.estado, NEW.estado
                                USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF NEW.estado = 2 AND OLD.estado <> 2 AND EXISTS (
                               SELECT 1 FROM orquestracao.dependencias_de_demanda d
                               JOIN orquestracao.demandas x ON x.id = d.id_depende_de
                               WHERE d.id_demanda = NEW.id AND x.estado <> 4) THEN
                            RAISE EXCEPTION 'a demanda tem dependência não concluída' USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;
                    IF conteudo_mudou OR (NEW.estado IN (1, 2) AND (TG_OP = 'INSERT' OR NEW.estado <> OLD.estado)) THEN
                        SELECT * INTO p FROM orquestracao.projetos_operacionais WHERE id = NEW.id_projeto FOR SHARE;
                        IF NOT FOUND OR p.estado <> 0 THEN
                            RAISE EXCEPTION 'o projeto operacional da demanda está arquivado' USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF (p.canal_do_dono, p.id_do_dono) IS DISTINCT FROM (NEW.canal_do_dono, NEW.id_do_dono) THEN
                            RAISE EXCEPTION 'a demanda é de outro dono que o do projeto' USING ERRCODE = 'restrict_violation';
                        END IF;
                        IF NOT ((NEW.tipo_de_destinatario = 0 AND NEW.destinatario = ANY (p.agentes))
                                OR (NEW.tipo_de_destinatario = 1 AND NEW.destinatario = ANY (p.grupos))) THEN
                            RAISE EXCEPTION 'o destinatário não participa do projeto' USING ERRCODE = 'restrict_violation';
                        END IF;
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE TRIGGER trg_demandas_protegidas BEFORE INSERT OR UPDATE OR DELETE ON orquestracao.demandas
                FOR EACH ROW EXECUTE FUNCTION orquestracao.proteger_demanda();

                CREATE OR REPLACE FUNCTION orquestracao.proteger_dependencia_de_demanda() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    dependente orquestracao.demandas%ROWTYPE;
                    dependencia orquestracao.demandas%ROWTYPE;
                BEGIN
                    IF TG_OP <> 'INSERT' THEN
                        RAISE EXCEPTION 'dependências de demanda são imutáveis' USING ERRCODE = 'restrict_violation';
                    END IF;
                    PERFORM orquestracao.exigir_read_committed();
                    SELECT * INTO dependente FROM orquestracao.demandas WHERE id = NEW.id_demanda;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'a demanda dependente não existe' USING ERRCODE = 'restrict_violation';
                    END IF;
                    -- Uma trava por dono: duas arestas concorrentes não fecham juntas um ciclo que nenhuma das duas viu. Cada
                    -- consulta abaixo, numa função volátil, enxerga o que foi confirmado antes de a trava ser obtida.
                    PERFORM pg_advisory_xact_lock(hashtext('orquestracao.dependencias_de_demanda:' || dependente.canal_do_dono
                        || ':' || dependente.id_do_dono::text));
                    SELECT * INTO dependente FROM orquestracao.demandas WHERE id = NEW.id_demanda FOR SHARE;
                    SELECT * INTO dependencia FROM orquestracao.demandas WHERE id = NEW.id_depende_de FOR SHARE;
                    IF NOT FOUND OR (dependencia.canal_do_dono, dependencia.id_do_dono)
                                    IS DISTINCT FROM (dependente.canal_do_dono, dependente.id_do_dono) THEN
                        RAISE EXCEPTION 'a dependência é de outro dono' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF dependente.estado NOT IN (0, 1) OR dependencia.estado = 5 THEN
                        RAISE EXCEPTION 'o estado das demandas não admite a dependência' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF EXISTS (SELECT 1 FROM orquestracao.projetos_operacionais p
                               WHERE p.id IN (dependente.id_projeto, dependencia.id_projeto) AND p.estado <> 0) THEN
                        RAISE EXCEPTION 'dependência envolve projeto operacional arquivado' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF EXISTS (WITH RECURSIVE alcancaveis(id) AS (
                                   SELECT NEW.id_depende_de
                                   UNION
                                   SELECT d.id_depende_de FROM orquestracao.dependencias_de_demanda d
                                   JOIN alcancaveis a ON d.id_demanda = a.id)
                               SELECT 1 FROM alcancaveis WHERE id = NEW.id_demanda) THEN
                        RAISE EXCEPTION 'a dependência fecharia um ciclo' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE TRIGGER trg_dependencias_de_demanda_protegidas BEFORE INSERT OR UPDATE OR DELETE
                ON orquestracao.dependencias_de_demanda
                FOR EACH ROW EXECUTE FUNCTION orquestracao.proteger_dependencia_de_demanda();

                CREATE OR REPLACE FUNCTION orquestracao.conferir_demanda_da_execucao() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF NEW.id_demanda IS DISTINCT FROM OLD.id_demanda THEN
                            RAISE EXCEPTION 'a demanda da execução é imutável' USING ERRCODE = 'restrict_violation';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF NEW.id_execucao_pai IS NOT NULL AND NEW.id_demanda IS DISTINCT FROM
                       (SELECT e.id_demanda FROM orquestracao.execucoes e WHERE e.id = NEW.id_execucao_pai) THEN
                        RAISE EXCEPTION 'a execução delegada herda a demanda da origem' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.id_demanda IS NOT NULL AND NOT EXISTS (
                           SELECT 1 FROM orquestracao.demandas d WHERE d.id = NEW.id_demanda
                           AND d.canal_do_dono = NEW.canal AND d.id_do_dono = NEW.id_do_usuario_no_canal) THEN
                        RAISE EXCEPTION 'a demanda é de outro dono que o da execução' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE TRIGGER trg_execucoes_demanda BEFORE INSERT OR UPDATE OF id_demanda ON orquestracao.execucoes
                FOR EACH ROW EXECUTE FUNCTION orquestracao.conferir_demanda_da_execucao();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_execucoes_demanda ON orquestracao.execucoes;
                DROP FUNCTION IF EXISTS orquestracao.conferir_demanda_da_execucao();
                DROP TRIGGER IF EXISTS trg_dependencias_de_demanda_protegidas ON orquestracao.dependencias_de_demanda;
                DROP FUNCTION IF EXISTS orquestracao.proteger_dependencia_de_demanda();
                DROP TRIGGER IF EXISTS trg_demandas_protegidas ON orquestracao.demandas;
                DROP FUNCTION IF EXISTS orquestracao.proteger_demanda();
                DROP TRIGGER IF EXISTS trg_projetos_operacionais_protegidos ON orquestracao.projetos_operacionais;
                DROP FUNCTION IF EXISTS orquestracao.proteger_projeto_operacional();
                DROP FUNCTION IF EXISTS orquestracao.conferir_participantes_do_projeto(text[], text[]);
                DROP FUNCTION IF EXISTS orquestracao.exigir_read_committed();
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_execucoes_demandas_id_demanda",
                schema: "orquestracao",
                table: "execucoes");

            migrationBuilder.DropTable(
                name: "dependencias_de_demanda",
                schema: "orquestracao");

            migrationBuilder.DropTable(
                name: "demandas",
                schema: "orquestracao");

            migrationBuilder.DropTable(
                name: "projetos_operacionais",
                schema: "orquestracao");

            migrationBuilder.DropIndex(
                name: "IX_execucoes_id_demanda",
                schema: "orquestracao",
                table: "execucoes");

            migrationBuilder.DropColumn(
                name: "id_demanda",
                schema: "orquestracao",
                table: "execucoes");

            migrationBuilder.DropSequence(
                name: "seq_numero_da_demanda",
                schema: "orquestracao");
        }
    }
}
