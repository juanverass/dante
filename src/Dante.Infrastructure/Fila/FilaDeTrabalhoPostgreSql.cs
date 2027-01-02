using System.Data;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Dante.Infrastructure.Fila;

// Fila durável no PostgreSQL (AD-67). Reivindicação, heartbeat e encerramento são comandos atômicos com CAS por
// geração; o EF fica com o outbox (o trabalho entra na mesma unidade de trabalho da execução). Os instantes vêm do
// relógio injetado, não de now() do banco, para lease e backoff serem controláveis nos testes; com um único Worker por
// host, o relógio do processo é a referência. Nenhum método deixa transação aberta ao retornar.
public sealed class FilaDeTrabalhoPostgreSql(OrquestracaoDbContext context, TimeProvider relogio) : IFilaDeTrabalho
{
    private const string Tabela = OrquestracaoDbContext.Schema + ".trabalhos_da_fila";
    private const int Pendente = (int)EstadoDoTrabalho.Pendente;
    private const int Reivindicado = (int)EstadoDoTrabalho.Reivindicado;
    private static readonly string Pronto = $"(estado = {Pendente} AND disponivel_em <= @agora) OR (estado = {Reivindicado} AND lease_ate < @agora)";
    private const string Retorno = "t.id, t.tipo, t.id_execucao, t.id_etapa, t.dados, t.chave_de_deduplicacao, t.tentativas, " +
        "t.maximo_de_tentativas, t.geracao, t.lease_ate";
    private static readonly string Reivindicar = $"SET estado = {Reivindicado}, trabalhador = @trabalhador, boot_do_trabalhador = @boot, " +
        "lease_ate = @lease, geracao = t.geracao + 1, tentativas = t.tentativas + 1";

    // Posse válida: mesma geração, mesmo dono e boot, ainda reivindicado e com lease não vencido.
    private const string CondicaoDePosse = "id = @id AND geracao = @geracao AND trabalhador = @trabalhador " +
        "AND boot_do_trabalhador = @boot AND estado = 1 AND lease_ate >= @agora";

    public DateTimeOffset Agora => relogio.GetUtcNow();

    public async Task EnfileirarAsync(TrabalhoDaFila trabalho, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trabalho);
        if (trabalho.Estado != EstadoDoTrabalho.Pendente) throw new InvalidOperationException("Só trabalho pendente entra na fila.");
        // Prioridade da Issue (#500, AD-166): cada passo de uma execução da esteira é um trabalho novo e herda a da raiz, que está no
        // ledger. Sem ela (pedido de pessoa, execução sem Issue), fica a que veio.
        if (trabalho is { Tipo: TipoDeTrabalho.AvancarExecucao, Prioridade: 0, IdExecucao: { } idExecucao } &&
            await PrioridadeDaIssueAsync(idExecucao, cancellationToken) is { } prioridade)
            trabalho.AdotarPrioridadeDaIssue(prioridade);
        await context.Set<TrabalhoDaFila>().AddAsync(trabalho, cancellationToken);
    }

    // Lê da raiz da execução, primeiro o que já está na unidade de trabalho (a execução e o evento que nascem com o trabalho), depois
    // o banco.
    private async Task<int?> PrioridadeDaIssueAsync(Guid idExecucao, CancellationToken cancellationToken)
    {
        var raiz = context.Set<Execucao>().Local.FirstOrDefault(x => x.Id == idExecucao)?.IdExecucaoRaiz ??
            await context.Set<Execucao>().AsNoTracking().Where(x => x.Id == idExecucao).Select(x => (Guid?)x.IdExecucaoRaiz)
                .SingleOrDefaultAsync(cancellationToken);
        if (raiz is not { } id) return null;
        var dados = context.Set<EventoDeOrquestracao>().Local
                .Where(e => e.IdExecucao == id && e.Tipo == TipoDeEventoDeOrquestracao.ExecucaoCriada).Select(e => e.Dados).FirstOrDefault() ??
            await context.Set<EventoDeOrquestracao>().AsNoTracking()
                .Where(e => e.IdExecucao == id && e.Tipo == TipoDeEventoDeOrquestracao.ExecucaoCriada)
                .OrderBy(e => e.Sequencia).Select(e => e.Dados).FirstOrDefaultAsync(cancellationToken);
        return PrioridadeDaIssue.Ler(dados);
    }

    public Task<TrabalhoDaFila?> ObterPorChaveAsync(string chaveDeDeduplicacao, CancellationToken cancellationToken = default) =>
        context.Set<TrabalhoDaFila>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ChaveDeDeduplicacao == chaveDeDeduplicacao, cancellationToken);

    public Task<TrabalhoDaFila?> ObterPorIdAsync(Guid idTrabalho, CancellationToken cancellationToken = default) =>
        context.Set<TrabalhoDaFila>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == idTrabalho, cancellationToken);

    public async Task ExecutarEmTransacaoAsync(Func<CancellationToken, Task> gravacao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gravacao);
        if (context.Database.CurrentTransaction is not null)
        {
            await gravacao(cancellationToken);
            return;
        }
        await using var transacao = await context.Database.BeginTransactionAsync(cancellationToken);
        await gravacao(cancellationToken);
        await transacao.CommitAsync(cancellationToken);
    }

    public async Task<TrabalhoReivindicado?> ReivindicarAsync(IdentidadeDoProcessador processador, TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processador);
        ValidarLease(lease);
        var agora = Agora;
        // Um único comando: a linha escolhida fica travada até o UPDATE, e SKIP LOCKED faz outro processador seguir
        // para a próxima em vez de esperar ou pegar a mesma.
        var sql = $"""
            WITH proximo AS (
              SELECT id FROM {Tabela}
              WHERE {Pronto}
              ORDER BY prioridade, disponivel_em, criado_em
              FOR UPDATE SKIP LOCKED
              LIMIT 1)
            UPDATE {Tabela} t
            {Reivindicar}
            FROM proximo WHERE t.id = proximo.id
            RETURNING {Retorno}
            """;
        return await ComConexaoAsync(async conexao =>
        {
            await using var comando = Comando(conexao, sql);
            ParametrosDaReivindicacao(comando, processador, agora, lease);
            return await LerReivindicadoAsync(comando, processador, cancellationToken);
        }, cancellationToken);
    }

    // Reivindicação justa (#490, AD-157). Lê os prontos com conta, projeto e classe (sem migration: conta pelo driver da versão do
    // agente da etapa (roteiro, coordenação), senão da versão da execução (tarefa avulsa e delegação, cuja etapa não guarda versão),
    // senão pelo agente gravado na etapa, só quando o trabalho abre sessão (AbreSessao); projeto pelo alias do contexto da execução;
    // contínuo quando a raiz tem Issue da esteira; prioridade da Issue pelo evento de criação da raiz e, só com ela, antiguidade pela
    // criação da raiz, #500, AD-166), escolhe pela DistribuicaoDaFila e reivindica o primeiro que ainda estiver pronto
    // e livre: o UPDATE confere de novo e SKIP LOCKED pula a linha travada por outra transação, como na reivindicação de sempre. Quem
    // espera vaga recebe o motivo sem ser reivindicado (RegistrarEsperaAsync).
    public async Task<TrabalhoReivindicado?> ReivindicarAsync(IdentidadeDoProcessador processador, TimeSpan lease,
        RetratoDasContas retrato, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processador);
        ArgumentNullException.ThrowIfNull(retrato);
        ValidarLease(lease);
        var agora = Agora;
        return await ComConexaoAsync(async conexao =>
        {
            var elegiveis = await OrdenarEsperandoAsync(conexao, retrato, agora, cancellationToken);
            foreach (var candidato in elegiveis)
            {
                await using var comando = Comando(conexao, $"""
                    WITH alvo AS (SELECT id FROM {Tabela} WHERE id = @id AND ({Pronto}) FOR UPDATE SKIP LOCKED)
                    UPDATE {Tabela} t
                    {Reivindicar}
                    FROM alvo WHERE t.id = alvo.id
                    RETURNING {Retorno}
                    """);
                ParametrosDaReivindicacao(comando, processador, agora, lease);
                comando.Parameters.AddWithValue("id", candidato.Id);
                if (await LerReivindicadoAsync(comando, processador, cancellationToken) is { } trabalho)
                    return trabalho with { Conta = candidato.Conta, Projeto = candidato.Projeto, Classe = candidato.Classe };
            }
            return null;
        }, cancellationToken);
    }

    public async Task RegistrarEsperaAsync(RetratoDasContas retrato, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(retrato);
        var agora = Agora;
        await ComConexaoAsync(async conexao => await OrdenarEsperandoAsync(conexao, retrato, agora, cancellationToken),
            cancellationToken);
    }

    // Etapa encerrada (EtapaDaExecucao.Terminal).
    private static readonly string EtapaTerminal = string.Join(", ", new[]
    {
        EstadoDaEtapa.Concluida, EstadoDaEtapa.Falhou, EstadoDaEtapa.Cancelada, EstadoDaEtapa.Ignorada
    }.Select(estado => ((int)estado).ToString(System.Globalization.CultureInfo.InvariantCulture)));

    // O trabalho só abre sessão de agente quando o processador vai executar a etapa (FilaDeExecucoesAppService.AvaliarAsync) e ela é um
    // turno de agente com sessão. Todo o resto é decidido sem sessão e nunca espera vaga (#490, AD-157): sem execução ou etapa, execução
    // encerrada ou fora de Pendente/EmExecucao e etapa fora de Pendente/Pronta (descarte; EmExecucao com o lease perdido é interrompida),
    // pedido de cancelamento do dono, tentativas esgotadas (a reivindicação conta mais uma: ProcessadorDaFila.Esgotado), o avanço da
    // coordenação (turno sem agente numa Coordenada, CoordenacoesAppService.EhAvanco, embora a execução guarde a versão do
    // coordenador) e as etapas que não são turno de agente (aprovação humana, unidade do plano).
    private static readonly string AbreSessao = $"""
        (t.tipo = {(int)TipoDeTrabalho.AvancarExecucao}
         AND x.estado IN ({(int)EstadoDaExecucao.Pendente}, {(int)EstadoDaExecucao.EmExecucao})
         AND e.estado IN ({(int)EstadoDaEtapa.Pendente}, {(int)EstadoDaEtapa.Pronta})
         AND e.tipo = {(int)TipoDeEtapa.TurnoDeAgente}
         AND NOT (x.tipo = {(int)TipoDeExecucao.Coordenada} AND e.agente IS NULL)
         AND t.tentativas < t.maximo_de_tentativas
         AND NOT EXISTS (SELECT 1 FROM {OrquestracaoDbContext.Schema}.eventos ev
                         WHERE ev.id_execucao = x.id AND ev.tipo = {(int)TipoDeEventoDeOrquestracao.CancelamentoSolicitado}))
        """;

    // Lê os prontos, ordena pelo retrato e grava o motivo de quem espera vaga. Pendente recebe o motivo, só quando muda; reivindicado
    // com lease vencido (o dono já perdeu a posse) volta a pendente com o motivo, como a devolução faz, e fica visível na espera da
    // esteira sem ser reivindicado. SKIP LOCKED: a linha travada por outra transação fica para a próxima volta, sem bloquear a
    // reivindicação do trabalho livre.
    private async Task<IReadOnlyList<CandidatoDaFila>> OrdenarEsperandoAsync(NpgsqlConnection conexao, RetratoDasContas retrato,
        DateTimeOffset agora, CancellationToken cancellationToken)
    {
        var candidatos = new List<CandidatoDaFila>();
        await using (var leitura = Comando(conexao, $"""
            SELECT t.id,
                   CASE WHEN {AbreSessao} THEN COALESCE(v.driver, vx.driver, e.agente) END,
                   COALESCE(x.contexto ->> 'alias', ''),
                   EXISTS (SELECT 1 FROM {OrquestracaoDbContext.Schema}.issues_da_esteira i WHERE i.id_execucao = x.id_execucao_raiz),
                   t.criado_em,
                   p.prioridade,
                   CASE WHEN p.prioridade IS NOT NULL THEN r.criada_em END,
                   CASE WHEN {AbreSessao} AND e.passo = {(int)Dante.Domain.Grupos.TipoDePassoDoRoteiro.Revisar} THEN ARRAY(
                     SELECT va.driver FROM {OrquestracaoDbContext.Schema}.roteiros_da_execucao ro
                     JOIN {OrquestracaoDbContext.Schema}.versoes_de_grupo vg ON vg.id = ro.id_versao_do_grupo
                     CROSS JOIN LATERAL jsonb_array_elements_text(vg.continuidade::jsonb -> 'revisores') WITH ORDINALITY AS rv(papel, ordem)
                     JOIN {OrquestracaoDbContext.Schema}.participantes_da_execucao pa
                       ON pa.id_execucao = ro.id_execucao AND pa.papel = rv.papel
                     JOIN {OrquestracaoDbContext.Schema}.versoes_de_agente va ON va.id = pa.id_versao_do_agente
                     WHERE ro.id_execucao = t.id_execucao AND rv.papel <> e.papel
                     ORDER BY rv.ordem) END
            FROM {Tabela} t
            LEFT JOIN {OrquestracaoDbContext.Schema}.execucoes x ON x.id = t.id_execucao
            LEFT JOIN {OrquestracaoDbContext.Schema}.execucoes r ON r.id = x.id_execucao_raiz
            LEFT JOIN LATERAL (
              SELECT CASE WHEN ev.dados ->> '{PrioridadeDaIssue.Chave}' ~ '^[0-9]+$'
                               AND length(ev.dados ->> '{PrioridadeDaIssue.Chave}') <= 6
                          THEN (ev.dados ->> '{PrioridadeDaIssue.Chave}')::int END AS prioridade
              FROM {OrquestracaoDbContext.Schema}.eventos ev
              WHERE ev.id_execucao = r.id AND ev.tipo = {(int)TipoDeEventoDeOrquestracao.ExecucaoCriada}
              ORDER BY ev.sequencia
              LIMIT 1) p ON true
            LEFT JOIN LATERAL (
              SELECT e0.* FROM {OrquestracaoDbContext.Schema}.etapas_da_execucao e0
              WHERE e0.id_execucao = t.id_execucao
                AND CASE WHEN t.id_etapa IS NULL THEN e0.estado NOT IN ({EtapaTerminal}) ELSE e0.id = t.id_etapa END
              ORDER BY e0.numero
              LIMIT 1) e ON true
            LEFT JOIN {OrquestracaoDbContext.Schema}.versoes_de_agente v ON v.id = e.id_versao_do_agente
            LEFT JOIN {OrquestracaoDbContext.Schema}.versoes_de_agente vx ON vx.id = x.id_versao_do_agente
            WHERE (t.estado = {Pendente} AND t.disponivel_em <= @agora) OR (t.estado = {Reivindicado} AND t.lease_ate < @agora)
            """))
        {
            leitura.Parameters.AddWithValue("agora", agora);
            await using var leitor = await leitura.ExecuteReaderAsync(cancellationToken);
            while (await leitor.ReadAsync(cancellationToken))
                candidatos.Add(new CandidatoDaFila(leitor.GetGuid(0), leitor.IsDBNull(1) ? null : (AgentKind)leitor.GetInt32(1),
                    leitor.GetString(2), leitor.GetBoolean(3) ? ClasseDoTrabalho.Continuo : ClasseDoTrabalho.PedidoDePessoa,
                    leitor.GetFieldValue<DateTimeOffset>(4), leitor.IsDBNull(5) ? null : leitor.GetInt32(5),
                    leitor.IsDBNull(6) ? null : leitor.GetFieldValue<DateTimeOffset>(6),
                    leitor.IsDBNull(7) ? null : Array.ConvertAll(leitor.GetFieldValue<int[]>(7), driver => (AgentKind)driver)));
        }
        var (elegiveis, esperando) = DistribuicaoDaFila.Ordenar(candidatos, retrato);
        if (esperando.Count > 0)
        {
            await using var motivo = Comando(conexao, $"""
                WITH alvo AS (
                  SELECT t.id, m.motivo FROM {Tabela} t
                  JOIN unnest(@ids, @motivos) AS m(id, motivo) ON m.id = t.id
                  WHERE (t.estado = {Pendente} AND t.disponivel_em <= @agora AND t.ultimo_erro IS DISTINCT FROM m.motivo)
                     OR (t.estado = {Reivindicado} AND t.lease_ate < @agora)
                  FOR UPDATE OF t SKIP LOCKED)
                UPDATE {Tabela} t
                SET ultimo_erro = alvo.motivo, estado = {Pendente}, trabalhador = NULL, boot_do_trabalhador = NULL, lease_ate = NULL,
                    disponivel_em = CASE WHEN t.estado = {Reivindicado} THEN LEAST(t.disponivel_em, @agora) ELSE t.disponivel_em END
                FROM alvo WHERE t.id = alvo.id
                """);
            motivo.Parameters.AddWithValue("ids", esperando.Select(e => e.Id).ToArray());
            motivo.Parameters.AddWithValue("motivos", esperando.Select(e => Corte(e.Motivo)!).ToArray());
            motivo.Parameters.AddWithValue("agora", agora);
            await motivo.ExecuteNonQueryAsync(cancellationToken);
        }
        return elegiveis;
    }

    private static void ParametrosDaReivindicacao(NpgsqlCommand comando, IdentidadeDoProcessador processador, DateTimeOffset agora,
        TimeSpan lease)
    {
        comando.Parameters.AddWithValue("agora", agora);
        comando.Parameters.AddWithValue("lease", agora + lease);
        comando.Parameters.AddWithValue("trabalhador", processador.Trabalhador);
        comando.Parameters.AddWithValue("boot", processador.Boot);
    }

    private static async Task<TrabalhoReivindicado?> LerReivindicadoAsync(NpgsqlCommand comando, IdentidadeDoProcessador processador,
        CancellationToken cancellationToken)
    {
        await using var leitor = await comando.ExecuteReaderAsync(cancellationToken);
        if (!await leitor.ReadAsync(cancellationToken)) return null;
        return new TrabalhoReivindicado(leitor.GetGuid(0), (TipoDeTrabalho)leitor.GetInt32(1),
            leitor.IsDBNull(2) ? null : leitor.GetGuid(2), leitor.IsDBNull(3) ? null : leitor.GetGuid(3),
            leitor.IsDBNull(4) ? null : leitor.GetString(4), leitor.GetString(5), leitor.GetInt32(6),
            leitor.GetInt32(7), leitor.GetInt64(8), leitor.GetFieldValue<DateTimeOffset>(9),
            processador.Trabalhador, processador.Boot);
    }

    public async Task<bool> RenovarAsync(PosseDoTrabalho posse, TimeSpan lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(posse);
        ValidarLease(lease);
        var agora = Agora;
        return await ComConexaoAsync(async conexao =>
        {
            await using var comando = Comando(conexao, $"UPDATE {Tabela} SET lease_ate = @lease WHERE {CondicaoDePosse}");
            Posse(comando, posse, agora);
            comando.Parameters.AddWithValue("lease", agora + lease);
            return await comando.ExecuteNonQueryAsync(cancellationToken) == 1;
        }, cancellationToken);
    }

    public async Task GravarComPosseAsync(PosseDoTrabalho posse, Func<CancellationToken, Task>? gravacao,
        EstadoDoTrabalho? encerrarComo, string? motivo = null, DateTimeOffset? disponivelEm = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(posse);
        if (encerrarComo == EstadoDoTrabalho.Reivindicado)
            throw new ArgumentException("Encerrar como reivindicado não existe.", nameof(encerrarComo));
        if (context.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("A gravação sob posse precisa da sua própria transação.");
        await using var transacao = await context.Database.BeginTransactionAsync(cancellationToken);
        var conexao = (NpgsqlConnection)context.Database.GetDbConnection();
        var agora = Agora;
        // A linha fica travada até o commit: nenhuma reivindicação nem heartbeat a altera no meio da gravação.
        await using (var trava = Comando(conexao, $"SELECT 1 FROM {Tabela} WHERE {CondicaoDePosse} FOR UPDATE"))
        {
            Posse(trava, posse, agora);
            if (await trava.ExecuteScalarAsync(cancellationToken) is null) throw new PosseDoTrabalhoPerdidaException();
        }
        if (gravacao is not null) await gravacao(cancellationToken);
        if (encerrarComo is { } estado)
        {
            var sql = estado == EstadoDoTrabalho.Pendente
                ? $"UPDATE {Tabela} SET estado = {Pendente}, disponivel_em = @disponivel, trabalhador = NULL, " +
                  "boot_do_trabalhador = NULL, lease_ate = NULL, ultimo_erro = @motivo WHERE id = @id AND geracao = @geracao"
                : $"UPDATE {Tabela} SET estado = @estado, encerrado_em = @agora, lease_ate = NULL, ultimo_erro = @motivo " +
                  "WHERE id = @id AND geracao = @geracao";
            await using var fim = Comando(conexao, sql);
            fim.Parameters.AddWithValue("id", posse.IdTrabalho);
            fim.Parameters.AddWithValue("geracao", posse.Geracao);
            fim.Parameters.AddWithValue("estado", (int)estado);
            fim.Parameters.AddWithValue("agora", agora);
            fim.Parameters.AddWithValue("disponivel", disponivelEm ?? agora);
            fim.Parameters.AddWithValue("motivo", (object?)Corte(motivo) ?? DBNull.Value);
            if (await fim.ExecuteNonQueryAsync(cancellationToken) != 1) throw new PosseDoTrabalhoPerdidaException();
        }
        await transacao.CommitAsync(cancellationToken);
    }

    public async Task<bool> DevolverAsync(PosseDoTrabalho posse, DateTimeOffset disponivelEm, string? erro,
        bool contarTentativa, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(posse);
        var agora = Agora;
        return await ComConexaoAsync(async conexao =>
        {
            await using var comando = Comando(conexao, $"""
                UPDATE {Tabela} SET estado = {Pendente}, disponivel_em = @disponivel, trabalhador = NULL,
                    boot_do_trabalhador = NULL, lease_ate = NULL, ultimo_erro = @erro,
                    tentativas = CASE WHEN @contar THEN tentativas ELSE GREATEST(tentativas - 1, 0) END
                WHERE {CondicaoDePosse}
                """);
            Posse(comando, posse, agora);
            comando.Parameters.AddWithValue("disponivel", disponivelEm);
            comando.Parameters.AddWithValue("erro", (object?)Corte(erro) ?? DBNull.Value);
            comando.Parameters.AddWithValue("contar", contarTentativa);
            return await comando.ExecuteNonQueryAsync(cancellationToken) == 1;
        }, cancellationToken);
    }

    public async Task<DateTimeOffset?> ProximaDisponibilidadeAsync(CancellationToken cancellationToken = default) =>
        await ComConexaoAsync(async conexao =>
        {
            await using var comando = Comando(conexao, $"""
                SELECT LEAST(
                  (SELECT min(disponivel_em) FROM {Tabela} WHERE estado = {Pendente}),
                  (SELECT min(lease_ate) FROM {Tabela} WHERE estado = {Reivindicado}))
                """);
            var valor = await comando.ExecuteScalarAsync(cancellationToken);
            return valor is DateTime instante ? new DateTimeOffset(DateTime.SpecifyKind(instante, DateTimeKind.Utc))
                : valor as DateTimeOffset?;
        }, cancellationToken);

    public async Task<DateTimeOffset?> ProximaDisponibilidadeFuturaAsync(CancellationToken cancellationToken = default)
    {
        var agora = Agora;
        return await ComConexaoAsync(async conexao =>
        {
            await using var comando = Comando(conexao, $"""
                SELECT LEAST(
                  (SELECT min(disponivel_em) FROM {Tabela} WHERE estado = {Pendente} AND disponivel_em > @agora),
                  (SELECT min(lease_ate) FROM {Tabela} WHERE estado = {Reivindicado} AND lease_ate >= @agora))
                """);
            comando.Parameters.AddWithValue("agora", agora);
            var valor = await comando.ExecuteScalarAsync(cancellationToken);
            return valor is DateTime instante ? new DateTimeOffset(DateTime.SpecifyKind(instante, DateTimeKind.Utc))
                : valor as DateTimeOffset?;
        }, cancellationToken);
    }

    public async Task<int> DevolverDeBootsAnterioresAsync(IdentidadeDoProcessador atual,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(atual);
        var agora = Agora;
        return await ComConexaoAsync(async conexao =>
        {
            await using var comando = Comando(conexao, $"""
                UPDATE {Tabela} SET estado = {Pendente}, disponivel_em = @agora, trabalhador = NULL,
                    boot_do_trabalhador = NULL, lease_ate = NULL, ultimo_erro = 'boot anterior'
                WHERE estado = {Reivindicado} AND split_part(trabalhador, ':', 1) = @host AND boot_do_trabalhador <> @boot
                """);
            comando.Parameters.AddWithValue("agora", agora);
            comando.Parameters.AddWithValue("host", atual.Host);
            comando.Parameters.AddWithValue("boot", atual.Boot);
            return await comando.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<TrabalhoDaFila>> TravarAtivosDaExecucaoAsync(Guid idExecucao,
        CancellationToken cancellationToken = default)
    {
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Travar os trabalhos da execução exige uma transação.");
        return await context.Set<TrabalhoDaFila>().FromSql(
                $"SELECT *, xmin FROM orquestracao.trabalhos_da_fila WHERE id_execucao = {idExecucao} AND estado IN (0, 1) ORDER BY id FOR UPDATE")
            .AsNoTracking().ToListAsync(cancellationToken);
    }

    public async Task<bool> DescartarPendenteAsync(Guid idTrabalho, string motivo,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(motivo);
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Descartar o trabalho travado exige a transação que o travou.");
        var conexao = (NpgsqlConnection)context.Database.GetDbConnection();
        await using var comando = Comando(conexao, $"UPDATE {Tabela} SET estado = {(int)EstadoDoTrabalho.Descartado}, " +
            $"encerrado_em = @agora, ultimo_erro = @motivo WHERE id = @id AND estado = {Pendente}");
        comando.Parameters.AddWithValue("id", idTrabalho);
        comando.Parameters.AddWithValue("agora", Agora);
        comando.Parameters.AddWithValue("motivo", Corte(motivo)!);
        return await comando.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> LiberarAguardandoClaimAsync(Guid idTrabalho, CancellationToken cancellationToken = default)
    {
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Liberar o trabalho exige a transação que o travou.");
        var agora = Agora;
        return await context.Set<TrabalhoDaFila>()
            .Where(x => x.Id == idTrabalho && x.Estado == EstadoDoTrabalho.Pendente &&
                        x.DisponivelEm == DateTimeOffset.MaxValue)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.DisponivelEm, agora), cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<TrabalhoDaFila>> ListarAtivosAsync(IReadOnlyCollection<Guid> idsExecucao,
        CancellationToken cancellationToken = default) =>
        idsExecucao.Count == 0 ? [] : await context.Set<TrabalhoDaFila>().AsNoTracking()
            .Where(x => x.IdExecucao != null && idsExecucao.Contains(x.IdExecucao.Value) &&
                        (x.Estado == EstadoDoTrabalho.Pendente || x.Estado == EstadoDoTrabalho.Reivindicado))
            .ToListAsync(cancellationToken);

    // Comandos fora de transação usam a conexão do contexto e a devolvem ao pool em seguida.
    private async Task<T> ComConexaoAsync<T>(Func<NpgsqlConnection, Task<T>> acao, CancellationToken cancellationToken)
    {
        var conexao = (NpgsqlConnection)context.Database.GetDbConnection();
        var abriu = conexao.State != ConnectionState.Open;
        if (abriu) await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            return await acao(conexao);
        }
        finally
        {
            if (abriu && context.Database.CurrentTransaction is null) await context.Database.CloseConnectionAsync();
        }
    }

    private NpgsqlCommand Comando(NpgsqlConnection conexao, string sql) => new(sql, conexao)
    {
        Transaction = context.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction
    };

    private static void Posse(NpgsqlCommand comando, PosseDoTrabalho posse, DateTimeOffset agora)
    {
        comando.Parameters.AddWithValue("id", posse.IdTrabalho);
        comando.Parameters.AddWithValue("geracao", posse.Geracao);
        comando.Parameters.AddWithValue("trabalhador", posse.Trabalhador);
        comando.Parameters.AddWithValue("boot", posse.Boot);
        comando.Parameters.AddWithValue("agora", agora);
    }

    private static string? Corte(string? texto) => string.IsNullOrWhiteSpace(texto) ? null
        : texto.Length <= TrabalhoDaFila.TamanhoMaximoDoErro ? texto : texto[..TrabalhoDaFila.TamanhoMaximoDoErro];

    private static void ValidarLease(TimeSpan lease)
    {
        if (lease <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lease), "Lease precisa ser positivo.");
    }
}
