using Dante.Application.Comum;
using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Contextos;
using Dante.Application.Execucoes;
using Dante.Application.Mapeamento;
using Dante.Domain.Agentes;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using static Dante.Application.Demandas.RegrasDeEntrada;

namespace Dante.Application.Demandas;

// Execução de demanda por um agente (#406, AD-108) sobre o ledger e a fila (AD-66/67): a tentativa é uma execução Tarefa
// ligada à demanda (Execucao.IdDemanda), com a versão do agente congelada e uma etapa de leitura retomável
// automaticamente. Execução, etapa, evento, trabalho e a transição da demanda são gravados juntos. O pedido de cada
// tentativa é montado só do banco, então sobrevive a reinício. O fim da tentativa leva a demanda junto
// (EncerramentoDaDemanda), na transação que grava a etapa sob posse.
public sealed class ExecucaoDeDemandasAppService(
    IDemandaRepository demandas,
    IProjetoOperacionalRepository projetos,
    IDependenciaDeDemandaRepository dependencias,
    ICadastroDeAgentesAppService cadastro,
    IFilaDeTrabalho fila,
    IExecucaoRepository execucoes,
    IEtapaDaExecucaoRepository etapas,
    IEventoDeOrquestracaoRepository eventos,
    IAgenteRepository agentes,
    IVersaoDoAgenteRepository versoes,
    IMapsterTypeAdapter mapper,
    IUnitOfWorkDaOrquestracao unidade,
    // Os desfechos dos pedidos de conector da tentativa (#426, AD-125); sem a porta, nenhum.
    IAprovacaoDeAcaoRepository? aprovacoes = null) : IExecucaoDeDemandasAppService
{
    public const string RecusaDeGrupo =
        "Demanda destinada a grupo ainda não é executada; só demandas para um agente do projeto.";

    public async Task<PreparoDaDemandaDto> PrepararAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var (demanda, projeto) = await DoDonoAsync(dono, codigo, cancellationToken);
        if (demanda.Estado is not (EstadoDaDemanda.Pronta or EstadoDaDemanda.AguardandoPessoa))
            throw new InvalidOperationException(
                $"A demanda {demanda.Codigo} está {demanda.Estado}; só uma demanda pronta ou aguardando pessoa é iniciada.");
        if (demanda.TipoDeDestinatario != TipoDeDestinatario.Agente) throw new InvalidOperationException(RecusaDeGrupo);
        var resolucao = await cadastro.ResolverAsync(demanda.Destinatario, cancellationToken);
        if (!resolucao.Resolvido) throw new InvalidOperationException(resolucao.Erro ?? $"O agente {demanda.Destinatario} não está disponível.");
        if (resolucao.Versao is not { } versao)
            throw new InvalidOperationException($"Demandas usam um agente registrado; {demanda.Destinatario} é embutido.");
        if (Recusa(demanda, projeto, demanda.Destinatario, versao.Configuracao) is { } recusa)
            throw new InvalidOperationException(recusa);
        return new PreparoDaDemandaDto(demanda.Id, demanda.Codigo, demanda.Destinatario, versao, Alias(projeto));
    }

    public async Task<DemandaIniciadaDto> IniciarAsync(ProprietarioDaExecucao dono, string codigo, Guid idVersaoDoPreparo,
        long numero, JobExecutionContext contexto, IdentidadeDoProcessador? origem = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contexto);
        // As mesmas conferências do preparo, de novo: entre as duas leituras o agente pode ter sido desativado ou editado.
        var preparo = await PrepararAsync(dono, codigo, cancellationToken);
        if (preparo.Versao.Id != idVersaoDoPreparo)
            throw new InvalidOperationException($"O agente {preparo.Handle} mudou de versão durante o início; tente de novo.");
        var esperado = preparo.AliasDoRepositorio;
        if (esperado is null ? contexto.Mode != JobExecutionMode.General
                : contexto.Mode != JobExecutionMode.Repository || contexto.RepositoryAlias != esperado)
            throw new InvalidOperationException("O contexto não é o do projeto da demanda; nada foi criado.");
        var configuracao = preparo.Versao.Configuracao;
        if (!MontagemDaTarefa.ReposPermitidos(configuracao, contexto))
            throw new InvalidOperationException(MontagemDaTarefa.RecusaDeRepositorio(preparo.Handle, configuracao, contexto));
        // As dependências são lidas antes, como retrato sem rastreamento: nenhuma leitura depois desta tira do escopo a
        // revisão da demanda que esta operação vai gravar.
        var arestas = await dependencias.ListarDaDemandaAsync(preparo.IdDemanda, cancellationToken);
        var requeridas = arestas.Count == 0 ? []
            : await demandas.ListarPorIdsAsync([.. arestas.Select(aresta => aresta.IdDependeDe)], cancellationToken);
        var demanda = await demandas.ObterPorIdAsync(preparo.IdDemanda, cancellationToken) ??
            throw new InvalidOperationException($"A demanda {preparo.Codigo} não existe.");
        var agora = fila.Agora;
        // Da transição da demanda à gravação, tudo ou nada: uma recusa no meio (número inválido, contexto grande demais,
        // inclusão, enfileiramento ou conflito) não deixa a transição nem inclusões parciais para outra gravação do escopo.
        var execucao = await AlterarEGravarAsync(unidade, async () =>
        {
            if (demanda.Estado == EstadoDaDemanda.AguardandoPessoa) Dominio(() => demanda.Retomar(agora));
            else Dominio(() => demanda.Iniciar(requeridas, agora));
            // Resumo para a execução, cortado sem partir par substituto; o pedido ao agente lê o objetivo integral da demanda.
            var objetivo = TextoUnicode.Cortar(demanda.Objetivo, Execucao.TamanhoMaximoDoObjetivo);
            // O dono da execução é o da demanda (o banco confere); a autoridade é a de quem a criou.
            var nova = new Execucao(numero, TipoDeExecucao.Tarefa, demanda.CanalDoDono, demanda.IdDoDono,
                LedgerDeExecucoesAppService.SerializarContexto(contexto), objetivo, agora, preparo.Versao.Id,
                idDemanda: demanda.Id);
            // Leitura idempotente: a tentativa interrompida (reinício, lease vencido) volta sozinha numa sessão nova.
            var etapa = new EtapaDaExecucao(nova, 1, TipoDeEtapa.TurnoDeAgente, escrita: false, PoliticaDeRetomada.Automatica,
                agora, configuracao.Driver, configuracao.Modelo, configuracao.Esforco);
            var trabalho = TrabalhoDaFila.AvancarExecucao(nova, etapa, $"demanda:{demanda.Id:N}:{numero}", agora,
                origem: origem?.Origem);
            var evento = EventoDeOrquestracao.DaExecucao(nova, TipoDeEventoDeOrquestracao.ExecucaoCriada,
                JsonSerializer.Serialize(new Dictionary<string, string?>
                {
                    ["tipo"] = nova.Tipo.ToString(),
                    ["agente"] = preparo.Handle,
                    ["versao"] = preparo.Versao.Numero.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["demanda"] = demanda.Codigo
                }), agora);
            await execucoes.AdicionarAsync(nova, cancellationToken);
            await etapas.AdicionarAsync(etapa, cancellationToken);
            await eventos.AdicionarAsync(evento, cancellationToken);
            await fila.EnfileirarAsync(trabalho, cancellationToken);
            demandas.Atualizar(demanda);
            return nova;
        }, cancellationToken);
        return new DemandaIniciadaDto(demanda.Id, demanda.Codigo, execucao.Id, execucao.Numero, execucao.Codigo);
    }

    public async Task<PedidoDaDemandaDto> ObterPedidoAsync(Guid idExecucao, CancellationToken cancellationToken = default)
    {
        var execucao = await execucoes.ObterPorIdAsync(idExecucao, cancellationToken);
        if (execucao is not { Tipo: TipoDeExecucao.Tarefa, Raiz: true, IdDemanda: { } idDemanda, IdVersaoDoAgente: { } idVersao })
            return Recusada("a execução não é a tentativa de uma demanda.");
        var demanda = await demandas.ObterPorIdAsync(idDemanda, cancellationToken);
        var projeto = demanda is null ? null : await projetos.ObterPorIdAsync(demanda.IdProjeto, cancellationToken);
        if (demanda is null || projeto is null) return Recusada("a demanda da execução não está registrada.");
        if (demanda.Estado != EstadoDaDemanda.EmExecucao)
            return Recusada($"a demanda {demanda.Codigo} não está em execução ({demanda.Estado}).");
        // A versão congelada é a que roda, em toda tentativa: adulterada, nada é entregue ao agente.
        var versao = await versoes.ObterPorIdAsync(idVersao, cancellationToken);
        if (versao is null || !versao.Integra) return Recusada("a versão congelada do agente não confere com o hash gravado.");
        var agente = await agentes.ObterPorIdAsync(versao.IdAgente, cancellationToken);
        if (agente is null) return Recusada("o agente da execução não está registrado.");
        // Desativado ou arquivado depois do início: a tentativa seguinte não abre processo. Uma versão nova não substitui
        // a congelada.
        var resolucao = await cadastro.ResolverAsync(agente.Handle, cancellationToken);
        if (!resolucao.Resolvido) return Recusada(resolucao.Erro ?? $"o agente {agente.Handle} não está disponível.");
        if (agente.Handle != demanda.Destinatario || demanda.TipoDeDestinatario != TipoDeDestinatario.Agente)
            return Recusada("o agente da execução não é o destinatário da demanda.");
        if (Recusa(demanda, projeto, agente.Handle, versao.Configuracao) is { } recusa) return Recusada(recusa);
        return new PedidoDaDemandaDto
        {
            IdDemanda = demanda.Id,
            CodigoDaDemanda = demanda.Codigo,
            Titulo = demanda.Titulo,
            Objetivo = demanda.Objetivo,
            CriteriosDeAceite = Copia(demanda.CriteriosDeAceite),
            Handle = agente.Handle,
            Versao = mapper.Mapear<VersaoDoAgente, VersaoDoAgenteDto>(versao),
            Contexto = execucao.Contexto,
            IdDoUsuarioNoCanal = execucao.IdDoUsuarioNoCanal,
            SemRepositorio = Alias(projeto) is null,
            DesfechosDosPedidos = await DesfechosDosPedidosAsync(execucao.Id, cancellationToken)
        };
    }

    // Os pedidos conector.executar já terminais da tentativa (#426, AD-125). Motivo e resultado vêm gravados pelo gateway
    // (redigidos); aqui só se garante o texto Unicode válido. O prompt codifica cada campo como literal seguro.
    private async Task<IReadOnlyList<DesfechoDePedidoDeConectorDto>> DesfechosDosPedidosAsync(Guid idExecucao,
        CancellationToken cancellationToken)
    {
        if (aprovacoes is null) return [];
        return (await aprovacoes.ListarDaExecucaoAsync(idExecucao, cancellationToken))
            .Where(a => a.Terminal && a.Acao == CatalogoDeAcoes.ExecutarConector.Nome)
            .OrderBy(a => a.CriadaEm).ThenBy(a => a.Id)
            .Select(a => new DesfechoDePedidoDeConectorDto(Conectores.PedidoDeConectorDto.CodigoDe(a.Id),
                PayloadDaAcao.Parametro(a.Payload, "conector") ?? "?", PayloadDaAcao.Parametro(a.Payload, "ferramenta") ?? "?",
                a.Estado.ToString(), a.Motivo is null ? null : TextoUnicode.Valido(a.Motivo),
                a.Resultado is null ? null : TextoUnicode.Valido(a.Resultado)))
            .ToArray();
    }

    public async Task<ResultadoDaDemandaDto?> ObterResultadoAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var (demanda, _) = await DoDonoAsync(dono, codigo, cancellationToken);
        var tentativas = await execucoes.ListarDaDemandaAsync(demanda.Id, cancellationToken);
        if (tentativas.Count == 0) return null;
        var porId = tentativas.ToDictionary(execucao => execucao.Id);
        var cabecalhos = (await eventos.ConsultarDoTipoAsync(porId.Keys, TipoDeEventoDeOrquestracao.ResultadoDaDemandaRegistrado,
            cancellationToken)).OrderByDescending(evento => evento.Sequencia);
        // O último resultado legível: o cabeçalho com todas as partes da mesma execução, conferidas pelo hash do documento.
        foreach (var cabecalho in cabecalhos)
        {
            var trechos = await eventos.ConsultarDoTipoAsync([cabecalho.IdExecucao!.Value],
                TipoDeEventoDeOrquestracao.TrechoDoResultadoDaDemanda, cancellationToken);
            if (ConclusaoDaDemanda.Ler(cabecalho.Dados, trechos.Select(trecho => trecho.Dados)) is not { } lido) continue;
            return new ResultadoDaDemandaDto(demanda.Codigo, porId[cabecalho.IdExecucao.Value].Codigo, lido.Resultado,
                lido.Conclusoes, lido.TodosAtendidos, cabecalho.OcorridoEm);
        }
        return null;
    }

    // Acesso ao projeto, conferido no início e a cada tentativa, antes de qualquer processo: projeto ativo, agente
    // participante, concessão do repositório do projeto e driver capaz da sessão. Sem repositório, a sessão é a de leitura
    // isolada (AD-105), que o Codex não tem.
    internal static string? Recusa(Demanda demanda, ProjetoOperacional projeto, string handle, ConfiguracaoDoAgente configuracao)
    {
        if (!projeto.AceitaDemandas) return $"O projeto {projeto.Chave} está arquivado.";
        if (!projeto.Participa(TipoDeDestinatario.Agente, handle))
            return $"O agente {handle} não participa do projeto {projeto.Chave}.";
        if (demanda.CriteriosDeAceite.Length == 0) return $"A demanda {demanda.Codigo} não tem critério de aceite.";
        var alias = Alias(projeto);
        if (alias is null && configuracao.Driver != AgentKind.Claude)
            return $"O agente {handle} usa {configuracao.Driver}, que não tem a sessão de leitura isolada exigida por um " +
                   $"projeto sem repositório; use um agente Claude ou vincule um repositório ao projeto {projeto.Chave}.";
        if (alias is not null && !configuracao.PermiteRepositorio(alias))
            return $"O agente {handle} não tem concessão para {alias}, o repositório do projeto {projeto.Chave}.";
        return null;
    }

    // O repositório da demanda: o primeiro alias do projeto, com os vínculos registrados dele (AD-58); nenhum, sem repositório.
    internal static string? Alias(ProjetoOperacional projeto) => projeto.AliasesDeRepositorio.FirstOrDefault();

    private static PedidoDaDemandaDto Recusada(string motivo) => new() { Recusa = motivo };

    // Demanda de outro dono é tratada como inexistente.
    private async Task<(Demanda Demanda, ProjetoOperacional Projeto)> DoDonoAsync(ProprietarioDaExecucao dono, string? codigo,
        CancellationToken cancellationToken)
    {
        Demanda? demanda = null;
        if (Demanda.TentarInterpretarCodigo(codigo, out var numero))
            demanda = await demandas.ObterPorNumeroAsync(numero, cancellationToken);
        if (demanda is null || !dono.EDono(demanda.CanalDoDono, demanda.IdDoDono))
            throw new InvalidOperationException($"A demanda {codigo?.Trim()} não existe.");
        var projeto = await projetos.ObterPorIdAsync(demanda.IdProjeto, cancellationToken) ??
            throw new InvalidOperationException($"O projeto da demanda {demanda.Codigo} não pôde ser conferido.");
        return (demanda, projeto);
    }
}
