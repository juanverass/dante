using Dante.Application.Comum;
using Dante.Application.Execucoes;
using Dante.Domain.Demandas;
using static Dante.Application.Demandas.RegrasDeEntrada;

namespace Dante.Application.Demandas;

// Cadastro de demandas (AD-103) sobre o banco da orquestração (AD-66): cada operação é uma transação. O domínio confere
// estados e dependências; o banco repete as regras (transições, dono, projeto ativo, ciclo e chave de deduplicação única
// por projeto), então uma gravação concorrente que escape da conferência daqui é recusada lá.
// Cancelar uma demanda em execução (#406, AD-108) pede antes o cancelamento da tentativa em curso pelo controle das
// execuções (#305): o pedido grava autor e motivo, e quem tem a posse encerra a sessão e grava Cancelada.
public sealed class DemandasAppService(
    IProjetoOperacionalRepository projetos,
    IDemandaRepository demandas,
    IDependenciaDeDemandaRepository dependencias,
    IUnitOfWorkDaOrquestracao unidade,
    TimeProvider? relogio = null,
    IExecucaoRepository? execucoes = null,
    IControleDeExecucoesAppService? controle = null) : IDemandasAppService
{
    // Passadas de leitura e gravação do cancelamento quando a tentativa da demanda mudou a mesma demanda ao mesmo tempo.
    private const int PassadasDoCancelamento = 5;

    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<CriacaoDeDemandaDto> CriarAsync(ProprietarioDaExecucao dono, NovaDemandaDto nova,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        ArgumentNullException.ThrowIfNull(nova);
        // Uma cópia só das coleções do pedido serve à verificação e à construção: o chamador que trocar um elemento depois
        // (durante as esperas abaixo) não muda o que foi conferido nem grava texto sem verificação.
        nova = Instantaneo(nova);
        // Antes de qualquer leitura ou gravação: credencial no pedido nunca chega ao ledger.
        SemSegredo("na demanda", [nova.Titulo, nova.Objetivo, nova.ReferenciaDaOrigem, nova.ChaveDeDeduplicacao,
            nova.Destinatario, .. nova.CriteriosDeAceite]);
        var projeto = await ProjetosOperacionaisAppService.DoDonoAsync(projetos, dono, nova.ChaveDoProjeto, cancellationToken)
            ?? throw new InvalidOperationException($"O projeto {nova.ChaveDoProjeto?.Trim()} não existe.");
        var chave = nova.ChaveDeDeduplicacao?.Trim() ?? "";
        if (await demandas.ObterPorChaveDeDeduplicacaoAsync(projeto.Id, chave, cancellationToken) is { } existente)
            return new CriacaoDeDemandaDto(await DtoAsync(existente, cancellationToken), Criada: false);
        if (!projeto.AceitaDemandas) throw new InvalidOperationException($"O projeto {projeto.Chave} está arquivado.");
        var resolvidas = new List<Demanda>();
        foreach (var codigo in nova.Dependencias)
            resolvidas.Add(await DoDonoAsync(dono, codigo, cancellationToken)
                ?? throw new InvalidOperationException($"A demanda {codigo?.Trim()} não existe."));
        var agora = relogio.GetUtcNow();
        var numero = await demandas.ReservarNumeroAsync(cancellationToken);
        var demanda = Dominio(() => new Demanda(numero, projeto, nova.Titulo, nova.Objetivo, nova.CriteriosDeAceite,
            nova.TipoDeDestinatario, nova.Destinatario, nova.Prioridade, nova.Prazo, nova.Origem, nova.ReferenciaDaOrigem,
            chave, nova.Pronta, agora));
        var arestas = (await dependencias.ListarDoDonoAsync(projeto.CanalDoDono, projeto.IdDoDono, cancellationToken))
            .Select(aresta => (aresta.IdDemanda, aresta.IdDependeDe)).ToList();
        var novas = new List<DependenciaDeDemanda>();
        if (resolvidas.Count > 0)
        {
            var projetosDasDependencias = await ProjetosAsync(resolvidas, cancellationToken);
            foreach (var dependencia in resolvidas)
            {
                var aresta = DependenciaDeDemanda.Criar(demanda, projeto, dependencia,
                    projetosDasDependencias[dependencia.IdProjeto], arestas, agora);
                arestas.Add((aresta.IdDemanda, aresta.IdDependeDe));
                novas.Add(aresta);
            }
        }
        try
        {
            await AlterarEGravarAsync(unidade, async () =>
            {
                await demandas.AdicionarAsync(demanda, cancellationToken);
                foreach (var aresta in novas) await dependencias.AdicionarAsync(aresta, cancellationToken);
                return demanda;
            }, cancellationToken);
        }
        catch (ConflitoDeConcorrenciaException)
        {
            // Outra gravação da mesma chave venceu (índice único por projeto): devolve aquela. O número reservado vira falta.
            if (await demandas.ObterPorChaveDeDeduplicacaoAsync(projeto.Id, chave, cancellationToken) is { } vencedora)
                return new CriacaoDeDemandaDto(await DtoAsync(vencedora, cancellationToken), Criada: false);
            throw;
        }
        return new CriacaoDeDemandaDto(Dto(demanda, projeto, novas, resolvidas), Criada: true);
    }

    public async Task<DemandaDto?> ObterAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var demanda = await DoDonoAsync(dono, codigo, cancellationToken);
        return demanda is null ? null : await DtoAsync(demanda, cancellationToken);
    }

    public async Task<IReadOnlyList<DemandaDto>> ListarAsync(ProprietarioDaExecucao dono, string? chaveDoProjeto = null,
        EstadoDaDemanda? estado = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        Guid? idProjeto = null;
        if (chaveDoProjeto is not null)
        {
            var projeto = await ProjetosOperacionaisAppService.DoDonoAsync(projetos, dono, chaveDoProjeto, cancellationToken);
            if (projeto is null) return [];
            idProjeto = projeto.Id;
        }
        var lista = new List<Demanda>();
        foreach (var identidade in dono.Identidades)
            lista.AddRange(await demandas.ListarDoDonoAsync(identidade.Canal, identidade.IdDoUsuario, idProjeto, estado,
                cancellationToken));
        var resultado = new List<DemandaDto>();
        foreach (var demanda in lista.DistinctBy(demanda => demanda.Id).OrderBy(demanda => demanda.Prioridade)
                     .ThenBy(demanda => demanda.Numero))
            resultado.Add(await DtoAsync(demanda, cancellationToken));
        return resultado;
    }

    public Task<DemandaDto> MarcarProntaAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default) =>
        AlterarAsync(dono, codigo, (demanda, projeto, quando) => demanda.MarcarPronta(quando, projeto), cancellationToken);

    public Task<DemandaDto> VoltarParaRascunhoAsync(ProprietarioDaExecucao dono, string codigo,
        CancellationToken cancellationToken = default) =>
        AlterarAsync(dono, codigo, (demanda, _, quando) => demanda.VoltarParaRascunho(quando), cancellationToken);

    // A entrada é conferida antes de qualquer efeito (credencial, tamanho do motivo): recusada, nada muda na execução, na
    // sessão ou na demanda. Cada passada lê a demanda e decide sobre essa revisão: em execução, a tentativa aberta dela
    // recebe o pedido de cancelamento (autor e motivo) antes de a demanda mudar; a gravação só vale se a revisão lida ainda
    // for a do banco. Num conflito (a tentativa terminou, outra começou ou substituiu a anterior ao mesmo tempo), tudo é
    // descartado, a demanda é relida e a decisão, refeita, inclusive o pedido para uma tentativa nova.
    public async Task<DemandaDto> CancelarAsync(ProprietarioDaExecucao dono, string codigo, string? motivo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        SemSegredo("no motivo", motivo);
        // Substituto solto de fora vira o caractere de substituição antes de tudo: o motivo vai à demanda e ao pedido de
        // cancelamento, e nenhum dos dois pode chegar inválido ao banco.
        var motivoValido = Dominio(() => Demanda.MotivoDoCancelamento(motivo is null ? null : TextoUnicode.Valido(motivo)));
        var pedidas = new HashSet<Guid>();
        for (var passada = 1; ; passada++)
        {
            var demanda = await CancelavelAsync(dono, codigo, cancellationToken);
            // Sem posse, o pedido cancela a tentativa na hora e o encerramento leva a demanda junto (AguardandoPessoa), noutra
            // gravação deste escopo que relê a demanda: a revisão lida antes do pedido deixa de valer. A decisão é sempre
            // tomada sobre a revisão relida depois do último pedido novo.
            for (var pedido = 1; demanda.Estado == EstadoDaDemanda.EmExecucao &&
                                 await EncerrarTentativaAsync(dono, demanda, motivoValido, pedidas, cancellationToken); pedido++)
            {
                if (pedido >= PassadasDoCancelamento)
                    throw new InvalidOperationException(
                        $"A demanda {demanda.Codigo} recebeu tentativas novas durante o cancelamento; tente de novo.");
                demanda = await CancelavelAsync(dono, codigo, cancellationToken);
            }
            var lida = demanda;
            try
            {
                await AlterarEGravarAsync(unidade, () =>
                {
                    Dominio(() => lida.Cancelar(motivoValido, relogio.GetUtcNow()));
                    demandas.Atualizar(lida);
                }, cancellationToken);
                return await DtoAsync(lida, cancellationToken);
            }
            catch (ConflitoDeConcorrenciaException) when (passada < PassadasDoCancelamento)
            {
                // A revisão lida já não é a do banco: relê e decide de novo.
            }
        }
    }

    private async Task<Demanda> CancelavelAsync(ProprietarioDaExecucao dono, string codigo, CancellationToken cancellationToken)
    {
        var demanda = await DoDonoAsync(dono, codigo, cancellationToken)
            ?? throw new InvalidOperationException($"A demanda {codigo?.Trim()} não existe.");
        demanda.ConferirCancelavel();
        return demanda;
    }

    // A tentativa aberta da revisão lida recebe o pedido de cancelamento (autor e motivo). Sem o controle das execuções, nada
    // é cancelado: a demanda nunca fica cancelada com uma sessão ainda rodando. Uma tentativa já pedida nesta operação não é
    // pedida de novo. Devolve se algum pedido novo foi feito, caso em que a demanda precisa ser relida.
    private async Task<bool> EncerrarTentativaAsync(ProprietarioDaExecucao dono, Demanda demanda, string? motivo,
        ISet<Guid> pedidas, CancellationToken cancellationToken)
    {
        if (execucoes is null || controle is null)
            throw new InvalidOperationException(
                $"A demanda {demanda.Codigo} está em execução e a fila de execuções não está disponível; nada foi cancelado.");
        var abertas = (await execucoes.ListarDaDemandaAsync(demanda.Id, cancellationToken)).Where(e => !e.Terminal);
        var novo = false;
        foreach (var aberta in abertas)
        {
            if (pedidas.Contains(aberta.Id)) continue;
            var pedido = await controle.SolicitarCancelamentoAsync(dono, aberta.Codigo, motivo, cancellationToken);
            if (pedido.Resultado == ResultadoDoCancelamento.NaoEncontrada)
                throw new InvalidOperationException(
                    $"A execução {aberta.Codigo} da demanda {demanda.Codigo} não pôde ser cancelada.");
            pedidas.Add(aberta.Id);
            novo = true;
        }
        return novo;
    }

    public async Task<DemandaDto> AdicionarDependenciaAsync(ProprietarioDaExecucao dono, string codigo,
        string codigoDaDependencia, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var demanda = await DoDonoAsync(dono, codigo, cancellationToken)
            ?? throw new InvalidOperationException($"A demanda {codigo?.Trim()} não existe.");
        // De outro dono é tratada como inexistente; o domínio e o banco também recusam.
        var dependencia = await DoDonoAsync(dono, codigoDaDependencia, cancellationToken)
            ?? throw new InvalidOperationException($"A demanda {codigoDaDependencia?.Trim()} não existe.");
        var projetosEnvolvidos = await ProjetosAsync([demanda, dependencia], cancellationToken);
        var arestas = await dependencias.ListarDoDonoAsync(demanda.CanalDoDono, demanda.IdDoDono, cancellationToken);
        await AlterarEGravarAsync(unidade, async () =>
        {
            var aresta = DependenciaDeDemanda.Criar(demanda, projetosEnvolvidos[demanda.IdProjeto], dependencia,
                projetosEnvolvidos[dependencia.IdProjeto], arestas.Select(item => (item.IdDemanda, item.IdDependeDe)),
                relogio.GetUtcNow());
            await dependencias.AdicionarAsync(aresta, cancellationToken);
            return aresta;
        }, cancellationToken);
        return await DtoAsync(demanda, cancellationToken);
    }

    private async Task<DemandaDto> AlterarAsync(ProprietarioDaExecucao dono, string codigo,
        Action<Demanda, ProjetoOperacional, DateTimeOffset> alteracao, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var demanda = await DoDonoAsync(dono, codigo, cancellationToken)
            ?? throw new InvalidOperationException($"A demanda {codigo?.Trim()} não existe.");
        var projeto = await projetos.ObterPorIdAsync(demanda.IdProjeto, cancellationToken)
            ?? throw new InvalidOperationException($"O projeto da demanda {demanda.Codigo} não pôde ser conferido.");
        await AlterarEGravarAsync(unidade, () =>
        {
            Dominio(() => alteracao(demanda, projeto, relogio.GetUtcNow()));
            demandas.Atualizar(demanda);
        }, cancellationToken);
        return await DtoAsync(demanda, cancellationToken);
    }

    private static NovaDemandaDto Instantaneo(NovaDemandaDto nova) => nova with
    {
        CriteriosDeAceite = Copia(nova.CriteriosDeAceite ?? []),
        Dependencias = Copia(nova.Dependencias ?? [])
    };

    // Demanda de outro dono é tratada como inexistente.
    private async Task<Demanda?> DoDonoAsync(ProprietarioDaExecucao dono, string? codigo, CancellationToken cancellationToken)
    {
        if (!Demanda.TentarInterpretarCodigo(codigo, out var numero)) return null;
        var demanda = await demandas.ObterPorNumeroAsync(numero, cancellationToken);
        return demanda is not null && dono.EDono(demanda.CanalDoDono, demanda.IdDoDono) ? demanda : null;
    }

    private async Task<Dictionary<Guid, ProjetoOperacional>> ProjetosAsync(IEnumerable<Demanda> lista,
        CancellationToken cancellationToken)
    {
        var ids = lista.Select(demanda => demanda.IdProjeto).Distinct().ToArray();
        var encontrados = (await projetos.ListarPorIdsAsync(ids, cancellationToken)).ToDictionary(projeto => projeto.Id);
        if (ids.Any(id => !encontrados.ContainsKey(id)))
            throw new InvalidOperationException("O projeto de uma das demandas não pôde ser conferido.");
        return encontrados;
    }

    private async Task<DemandaDto> DtoAsync(Demanda demanda, CancellationToken cancellationToken)
    {
        var projeto = await projetos.ObterPorIdAsync(demanda.IdProjeto, cancellationToken)
            ?? throw new InvalidOperationException($"O projeto da demanda {demanda.Codigo} não pôde ser conferido.");
        var arestas = await dependencias.ListarDaDemandaAsync(demanda.Id, cancellationToken);
        var alvos = arestas.Count == 0 ? [] : await demandas.ListarPorIdsAsync(
            [.. arestas.Select(aresta => aresta.IdDependeDe)], cancellationToken);
        return Dto(demanda, projeto, arestas, alvos);
    }

    private static DemandaDto Dto(Demanda demanda, ProjetoOperacional projeto, IEnumerable<DependenciaDeDemanda> arestas,
        IEnumerable<Demanda> alvos)
    {
        var ids = arestas.Where(aresta => aresta.IdDemanda == demanda.Id).Select(aresta => aresta.IdDependeDe).ToHashSet();
        return new DemandaDto
        {
            Id = demanda.Id,
            Numero = demanda.Numero,
            Codigo = demanda.Codigo,
            ChaveDoProjeto = projeto.Chave,
            Titulo = demanda.Titulo,
            Objetivo = demanda.Objetivo,
            HashDoObjetivoOriginal = demanda.HashDoObjetivoOriginal,
            CriteriosDeAceite = Copia(demanda.CriteriosDeAceite),
            TipoDeDestinatario = demanda.TipoDeDestinatario,
            Destinatario = demanda.Destinatario,
            Prioridade = demanda.Prioridade,
            Prazo = demanda.Prazo,
            Origem = demanda.Origem,
            ReferenciaDaOrigem = demanda.ReferenciaDaOrigem,
            ChaveDeDeduplicacao = demanda.ChaveDeDeduplicacao,
            Estado = demanda.Estado,
            Motivo = demanda.Motivo,
            Dependencias = Copia(alvos.Where(alvo => ids.Contains(alvo.Id)).OrderBy(alvo => alvo.Numero).Select(alvo => alvo.Codigo)),
            CriadaEm = demanda.CriadaEm,
            AtualizadaEm = demanda.AtualizadaEm
        };
    }
}
