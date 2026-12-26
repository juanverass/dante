using System.Globalization;
using System.Text;
using System.Text.Json;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Planilhas;

// Planilhas em execuções automáticas pelo gateway (#430, AD-130). Reaproveita o PlanilhasAppService sobre o cadastro visto pelo projeto
// (CadastroDoProjeto), o gateway das ações protegidas e a ação planilha.escrever do catálogo. Ver IPlanilhasDaExecucaoAppService.
//
// O pedido fica preso a um instantâneo local (InstantaneoDoPedidoDeEscrita) pelo hash: a planilha pelo ID estável e o estado completo e
// tipado das células lidas no pedido. Tudo o que vem depois (consulta do dono, remontagem, escrita e observação de um incerto) confere
// antes de qualquer leitura o projeto da execução, a concessão da planilha a ele e que o alias ainda é o mesmo ID do pedido.
public sealed class PlanilhasDaExecucaoAppService(
    IPlanilhaService provedor,
    IConexaoDePlanilha conexao,
    ICadastroDePlanilhas cadastro,
    IAuditoriaDePlanilhas auditoria,
    IInstantaneosDePedidosDePlanilha instantaneos,
    IExecucaoRepository execucoes,
    IDemandaRepository demandas,
    IProjetoOperacionalRepository projetos,
    IAprovacaoDeAcaoRepository aprovacoes,
    IAutorizacaoPreviaRepository autorizacoes,
    IAprovacoesDeAcaoAppService gateway) : IPlanilhasDaExecucaoAppService
{
    public const string MotivoSemProjeto = "As planilhas não estão disponíveis nesta execução.";
    public const string AvisoCelulasAlteradas = "As células mudaram desde o pedido; nada foi escrito na planilha.";
    public const string AvisoForaDoProjeto = "A planilha não está mais disponível para o projeto da execução; nada foi escrito.";
    public const string AvisoSemInstantaneo = "O registro local do pedido de escrita não foi encontrado ou não confere; nada foi escrito.";
    public const string AvisoSemLimites =
        "A autorização que aprovou o pedido não limita planilha, intervalo e quantidade de células; nada foi escrito. Peça de novo para o dono decidir.";
    public const string MotivoSemLimites =
        "A autorização do projeto não limita esta escrita por planilha, intervalo e quantidade de células; o pedido fica com o dono.";
    private const int MaximoDoResumo = 900;
    private const int MaximoDoEstado = 900;

    public async Task<string?> ConferirAsync(EscopoDePlanilhasDaExecucao escopo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(escopo);
        return await ProjetoAsync(escopo.IdExecucao, cancellationToken) is null ? MotivoSemProjeto : null;
    }

    public async Task<IReadOnlyList<PlanilhaCadastradaDto>> ListarAsync(EscopoDePlanilhasDaExecucao escopo,
        CancellationToken cancellationToken = default) =>
        await (await VistaAsync(escopo, cancellationToken)).Vista.ListarAsync(cancellationToken);

    public async Task<DescricaoDaPlanilhaDto> DescreverAsync(EscopoDePlanilhasDaExecucao escopo, string planilha,
        CancellationToken cancellationToken = default) =>
        await (await VistaAsync(escopo, cancellationToken)).Vista.DescreverAsync(planilha, cancellationToken);

    public async Task<IntervaloDaPlanilhaDto> LerAsync(EscopoDePlanilhasDaExecucao escopo, string planilha, string intervalo,
        int? limiteDeCelulas = null, CancellationToken cancellationToken = default) =>
        await (await VistaAsync(escopo, cancellationToken)).Vista.LerAsync(planilha, intervalo, limiteDeCelulas, cancellationToken);

    public async Task<ResultadoDaBuscaNaPlanilhaDto> BuscarAsync(EscopoDePlanilhasDaExecucao escopo, string planilha, string termo,
        string? aba = null, string? intervalo = null, int? limite = null, CancellationToken cancellationToken = default) =>
        await (await VistaAsync(escopo, cancellationToken)).Vista.BuscarAsync(planilha, termo, aba, intervalo, limite, cancellationToken);

    public async Task<PedidoDeEscritaNaPlanilhaDto> SolicitarEscritaAsync(EscopoDePlanilhasDaExecucao escopo, string planilha,
        string intervalo, IReadOnlyList<IReadOnlyList<ValorDeCelula>> valores, IReadOnlyList<IReadOnlyList<string?>>? valoresEsperados = null,
        CancellationToken cancellationToken = default)
    {
        var (vista, projeto) = await VistaAsync(escopo, cancellationToken);
        var cadastrada = await vista.ResolverAsync(planilha, cancellationToken);
        var alvo = PlanilhaValidator.ExigirEscrita(new EscritaNaPlanilhaDto
        {
            Planilha = cadastrada.Alias,
            Alteracoes = [new AlteracaoDeIntervaloDto { Intervalo = intervalo, Valores = valores, ValoresEsperados = valoresEsperados }]
        })[0];
        // O estado do pedido: as células e as mesclagens que intersectam o alvo, inclusive com a âncora vazia ou fora dele.
        var instantaneo = await LerEstadoAsync(cadastrada, alvo, cancellationToken);
        var anteriores = instantaneo.Celulas;
        // O que o agente diz ter lido precisa ser o que está lá agora: senão o pedido escreveria por cima de outro valor. Nada é pedido.
        if (valoresEsperados is not null && Divergencias(alvo, anteriores, valoresEsperados) is { Count: > 0 } divergencias)
            throw new FalhaDePlanilhaException(MotivoDaFalhaDePlanilha.Conflito,
                "A planilha não está como esperado; nada foi pedido. " + string.Join("; ", divergencias));
        var formulas = anteriores.SelectMany(linha => linha).Where(c => c?.Formula is not null).Select(c => c!.Endereco).ToArray();
        if (formulas.Length > 0)
            throw new FalhaDePlanilhaException(MotivoDaFalhaDePlanilha.Conflito,
                $"O alvo contém fórmula ({string.Join(", ", formulas)}); a execução automática não sobrescreve fórmulas. Nada foi pedido.");
        // Guardado antes do pedido: um pedido no gateway sempre tem o instantâneo do que viu. Sem onde guardar, nada é pedido.
        await instantaneos.GuardarAsync(instantaneo.Hash, instantaneo.Conteudo, cancellationToken);
        var celulas = Celulas(alvo, anteriores, valores);
        var parametros = Parametros(cadastrada.Alias, alvo.ToString(), ValoresJson(valores), instantaneo.Hash);

        PedidoDeAcaoDto pedido;
        try
        {
            // Sem dono: o solicitante é o agente da etapa, pela versão congelada; o gateway confere a etapa na execução.
            pedido = await gateway.SolicitarAsync(new SolicitacaoDeAcaoDto(CatalogoDeAcoes.EscreverPlanilha.Nome, escopo.IdExecucao,
                escopo.IdEtapa, null, [], parametros, null), cancellationToken);
        }
        catch (Exception recusa) when (recusa is InvalidOperationException or ArgumentException)
        {
            // A mensagem é do gateway ou da montagem do payload (nunca o conteúdo inspecionado).
            throw new FalhaDePlanilhaException(MotivoDaFalhaDePlanilha.Invalida, $"O pedido de escrita foi recusado: {recusa.Message}");
        }
        var aprovacao = pedido.Aprovacao;
        string? motivo = null;
        if (aprovacao.Estado == EstadoDaAprovacaoDeAcao.Pendente)
        {
            // A autorização do projeto só responde no lugar do dono quando limita explicitamente a planilha, o intervalo e a quantidade e
            // a escrita cabe num desses limites. Sem isso, nem é consultada: o pedido fica com ele.
            // A decisão fica presa à autorização conferida aqui: o gateway não consulta de novo a que estiver em vigor, e confere a
            // cobertura com ela travada. Revogada ou trocada entre as duas consultas, o pedido fica com o dono, sem uso contado.
            if (await CobertaPorLimitesAsync(projeto, aprovacao.Id, instantaneo.IdDaPlanilha, cancellationToken) is not { } conferida)
                motivo = MotivoSemLimites;
            else
                try
                {
                    var decisao = await gateway.AprovarEscritaEmPlanilhaPorAutorizacaoAsync(aprovacao.Id, conferida, instantaneo.IdDaPlanilha,
                        cancellationToken);
                    if (decisao.Aprovacao is { } decidida) aprovacao = decidida;
                    if (decisao.Desfecho == DesfechoDaDecisaoDeAcao.ForaDaAutorizacao) motivo = decisao.Motivo;
                }
                catch (InvalidOperationException)
                {
                }
        }
        if (aprovacao.Estado != EstadoDaAprovacaoDeAcao.Aprovada)
            return new(Situacao(aprovacao.Estado), cadastrada.Alias, alvo.ToString(), celulas, aprovacao, aprovacao.Motivo ?? motivo);
        var execucao = await ExecutarAprovadaAsync(new ProprietarioDaExecucao(aprovacao.CanalDoDono, aprovacao.IdDoDono), aprovacao.Id,
            cancellationToken);
        var final = execucao?.Aprovacao ?? aprovacao;
        return new(execucao?.Resultado switch
        {
            ResultadoDaExecucaoDeAcao.Executada => SituacaoDaEscritaPedida.Executada,
            ResultadoDaExecucaoDeAcao.Incerta => SituacaoDaEscritaPedida.Incerta,
            _ => SituacaoDaEscritaPedida.NaoEscrita
        }, cadastrada.Alias, alvo.ToString(), celulas, final, final.Motivo);
    }

    public async Task<PedidoDeEscritaParaODonoDto?> ConsultarPedidoAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default)
    {
        if (await DoDonoAsync(dono, idAprovacao, cancellationToken) is not { } aprovacao) return null;
        var intervalo = PayloadDaAcao.Parametro(aprovacao.Payload, "intervalo") ?? "";
        var alias = PayloadDaAcao.Parametro(aprovacao.Payload, "alias") ?? "";
        AlvoDoPedido alvo;
        try
        {
            alvo = await ConfirmarAlvoAsync(aprovacao, cancellationToken);
        }
        catch (RemontagemRecusadaComAvisoException recusa)
        {
            // Fora do projeto, da concessão ou do ID do pedido, nenhum valor é devolvido: só o motivo.
            return new(aprovacao.Id, aprovacao.Hash, aprovacao.Estado, alias, intervalo, [], recusa.Message);
        }
        return new(aprovacao.Id, aprovacao.Hash, aprovacao.Estado, alvo.Planilha.Alias, alvo.Instantaneo.Intervalo.ToString(),
            Celulas(alvo.Instantaneo.Intervalo, alvo.Instantaneo.Celulas, LerValores(Parametro(aprovacao, "valores"))));
    }

    public async Task<ExecucaoDeAcaoDto?> ExecutarAprovadaAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default)
    {
        if (await DoDonoAsync(dono, idAprovacao, cancellationToken) is not { } aprovacao) return null;

        // O que a remontagem confirmou é o que a execução usa: a mesma planilha (pelo ID), o mesmo retângulo e o estado do pedido.
        AlvoDoPedido? confirmado = null;
        var execucao = new ExecucaoDaAcaoProtegida(CatalogoDeAcoes.EscreverPlanilha,
            async (gravada, token) =>
            {
                var alvo = await ConfirmarAlvoAsync(gravada, token);
                await ExigirDecisaoComLimitesAsync(gravada, alvo, token);
                // Outra pessoa mudou as células depois do pedido (qualquer parte do estado, inclusive só o tipo ou o bruto): o que foi
                // aprovado não é mais o que seria sobrescrito.
                if (!await MesmoEstadoAsync(alvo, token)) throw new RemontagemRecusadaComAvisoException(AvisoCelulasAlteradas);
                confirmado = alvo;
                var solicitante = gravada.IdVersaoDoSolicitante is { } versao
                    ? SolicitanteDaAcao.Agente(versao, gravada.HashDaVersaoDoSolicitante!)
                    : SolicitanteDaAcao.Dono(gravada.CanalDoDono, gravada.IdDoDono);
                return PayloadDaAcao.Montar(CatalogoDeAcoes.EscreverPlanilha, gravada.IdExecucao, gravada.IdEtapa, null, [], solicitante,
                    Parametros(alvo.Planilha.Alias, alvo.Instantaneo.Intervalo.ToString(), Parametro(gravada, "valores"), alvo.Instantaneo.Hash));
            },
            async (gravada, token) =>
            {
                AlvoDoPedido alvo;
                try
                {
                    // A concessão e o ID de novo, no instante da escrita: a planilha escrita é a do pedido, nunca a que ganhou o alias.
                    alvo = await ConfirmarAlvoAsync(gravada, token);
                    if (alvo.Planilha.IdDaPlanilha != confirmado?.Planilha.IdDaPlanilha) throw new RemontagemRecusadaComAvisoException(AvisoForaDoProjeto);
                }
                catch (Exception recusa) when (recusa is not OperationCanceledException)
                {
                    return new DesfechoDaAcaoProtegida.SemEfeito(recusa is RemontagemRecusadaComAvisoException ? recusa.Message
                        : "A escrita foi recusada antes de alterar a planilha; nada foi escrito.");
                }
                var instantaneo = alvo.Instantaneo;
                try
                {
                    // A última leitura antes do efeito, a da própria escrita, precisa dar exatamente o estado do pedido.
                    var resultado = await alvo.Vista.EscreverNoAlvoConferidoAsync(alvo.Planilha, instantaneo.Intervalo,
                        LerValores(Parametro(gravada, "valores")),
                        (intervalo, lido) => intervalo.ToString() == instantaneo.Intervalo.ToString() && InstantaneoDoPedidoDeEscrita.DaLeitura(
                            alvo.Planilha.Alias, alvo.Planilha.IdDaPlanilha, intervalo, lido).Hash ==
                            instantaneo.Hash,
                        new OrigemDaSolicitacao("gateway", $"{gravada.CanalDoDono}:{gravada.IdDoDono}", "execucao"), token);
                    return new DesfechoDaAcaoProtegida.Executada(Resumo(resultado));
                }
                catch (FalhaDePlanilhaException falha) when (falha.Motivo is MotivoDaFalhaDePlanilha.Conflito or MotivoDaFalhaDePlanilha.Invalida
                                                                 or MotivoDaFalhaDePlanilha.NaoSuportada or MotivoDaFalhaDePlanilha.NaoCadastrada
                                                                 or MotivoDaFalhaDePlanilha.NaoEncontrada or MotivoDaFalhaDePlanilha.Ambigua
                                                                 or MotivoDaFalhaDePlanilha.NaoConectada or MotivoDaFalhaDePlanilha.NaoConfigurada)
                {
                    // Recusas da conferência antes de qualquer escrita: comprovadamente sem efeito. As demais ficam incertas no gateway.
                    return new DesfechoDaAcaoProtegida.SemEfeito(falha.Motivo == MotivoDaFalhaDePlanilha.Conflito
                        ? AvisoCelulasAlteradas : "A escrita foi recusada antes de alterar a planilha; nada foi escrito.");
                }
            });
        return await gateway.ExecutarAsync(aprovacao.Id, execucao, cancellationToken);
    }

    public async Task<string?> ObservarAsync(AprovacaoDeAcao aprovacao, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aprovacao);
        if (!ReferenceEquals(CatalogoDeAcoes.Obter(aprovacao.Acao), CatalogoDeAcoes.EscreverPlanilha)) return null;
        AlvoDoPedido alvo;
        try
        {
            // Antes de ler qualquer célula: o projeto, a concessão e o ID do pedido. Fora disso, nenhum estado.
            alvo = await ConfirmarAlvoAsync(aprovacao, cancellationToken);
        }
        catch (RemontagemRecusadaComAvisoException)
        {
            return null;
        }
        var intervalo = alvo.Instantaneo.Intervalo;
        var lido = await provedor.LerAsync(alvo.Planilha.IdDaPlanilha, intervalo, (int)intervalo.QuantidadeDeCelulas, cancellationToken);
        var texto = new StringBuilder("Agora em ").Append(alvo.Planilha.Alias).Append(' ').Append(intervalo).Append(':');
        if (lido.Celulas.Count == 0) texto.Append(" tudo vazio.");
        foreach (var celula in lido.Celulas) texto.Append(' ').Append(celula.Endereco).Append(" \"").Append(celula.ValorExibido).Append("\";");
        return texto.Length <= MaximoDoEstado ? texto.ToString() : texto.ToString(0, MaximoDoEstado) + "…";
    }

    // ---- apoio ----

    private sealed record AlvoDoPedido(PlanilhasAppService Vista, PlanilhaCadastradaDto Planilha, InstantaneoDoPedidoDeEscrita Instantaneo);

    // O pedido de escrita em planilha deste dono; nulo para outro dono, outra ação ou pedido inexistente.
    private async Task<AprovacaoDeAcao?> DoDonoAsync(ProprietarioDaExecucao dono, Guid idAprovacao, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var aprovacao = await aprovacoes.ObterPorIdAsync(idAprovacao, cancellationToken);
        return aprovacao is not null && dono.EDono(aprovacao.CanalDoDono, aprovacao.IdDoDono) &&
               ReferenceEquals(CatalogoDeAcoes.Obter(aprovacao.Acao), CatalogoDeAcoes.EscreverPlanilha)
            ? aprovacao
            : null;
    }

    // Projeto ativo da execução, o instantâneo do pedido (pelo hash dele, com o mesmo alias e o mesmo retângulo) e a planilha concedida
    // ao projeto com esse alias, que precisa ser a mesma do pedido pelo ID. Recusa com o aviso ao dono antes de qualquer leitura.
    private async Task<AlvoDoPedido> ConfirmarAlvoAsync(AprovacaoDeAcao aprovacao, CancellationToken cancellationToken)
    {
        var projeto = await ProjetoAsync(aprovacao.IdExecucao, cancellationToken) ??
            throw new RemontagemRecusadaComAvisoException(AvisoForaDoProjeto);
        if (PayloadDaAcao.Parametro(aprovacao.Payload, "valores_anteriores_hash") is not { } hash ||
            PayloadDaAcao.Parametro(aprovacao.Payload, "alias") is not { } alias ||
            PayloadDaAcao.Parametro(aprovacao.Payload, "intervalo") is not { } intervalo ||
            InstantaneoDoPedidoDeEscrita.Ler(hash, await instantaneos.ObterAsync(hash, cancellationToken)) is not { } instantaneo ||
            !string.Equals(instantaneo.Alias, alias, StringComparison.Ordinal) ||
            !string.Equals(instantaneo.Intervalo.ToString(), intervalo, StringComparison.Ordinal))
            throw new RemontagemRecusadaComAvisoException(AvisoSemInstantaneo);
        var filtrado = new CadastroDoProjeto(cadastro, projeto.Chave);
        if (await filtrado.ObterAsync(alias, cancellationToken) is not { } planilha ||
            !string.Equals(planilha.IdDaPlanilha, instantaneo.IdDaPlanilha, StringComparison.Ordinal))
            throw new RemontagemRecusadaComAvisoException(AvisoForaDoProjeto);
        return new AlvoDoPedido(Vista(filtrado), planilha, instantaneo);
    }

    private async Task<bool> MesmoEstadoAsync(AlvoDoPedido alvo, CancellationToken cancellationToken) =>
        (await LerEstadoAsync(alvo.Planilha, alvo.Instantaneo.Intervalo, cancellationToken)).Hash == alvo.Instantaneo.Hash;

    // Um pedido aprovado por autorização só roda se ela limita explicitamente a escrita e a escrita cabe nos limites; o que o dono aprovou
    // segue. Assim, uma autorização sem limites (válida para a #419) nunca produz efeito numa planilha sem a decisão do dono.
    // O limite é o da planilha pelo ID que o pedido viu (o do instantâneo confirmado), não só o do alias.
    private async Task ExigirDecisaoComLimitesAsync(AprovacaoDeAcao gravada, AlvoDoPedido alvo, CancellationToken cancellationToken)
    {
        if (gravada.IdAutorizacaoPrevia is not { } id) return;
        if (await autorizacoes.ObterPorIdAsync(id, cancellationToken) is not { } autorizacao ||
            !autorizacao.CobreEscritaEmPlanilha(gravada.Payload, alvo.Instantaneo.IdDaPlanilha))
            throw new RemontagemRecusadaComAvisoException(AvisoSemLimites);
    }

    // Antes de a autorização responder: o limite cobre a escrita na planilha do ID que o pedido viu (o do instantâneo).
    // Devolve o ID da autorização conferida, a única que poderá responder pelo pedido.
    private async Task<Guid?> CobertaPorLimitesAsync(Dante.Domain.Demandas.ProjetoOperacional projeto, Guid idAprovacao, string idDaPlanilha,
        CancellationToken cancellationToken) =>
        await autorizacoes.ObterIdEmVigorDoProjetoAsync(projeto.Id, cancellationToken) is { } id &&
        await autorizacoes.ObterPorIdAsync(id, cancellationToken) is { } autorizacao &&
        await aprovacoes.ObterPorIdAsync(idAprovacao, cancellationToken) is { } gravada &&
        autorizacao.CobreEscritaEmPlanilha(gravada.Payload, idDaPlanilha) ? id : null;

    // Cada valor esperado informado é, exatamente, o exibido ou o bruto da célula agora; nulo é sem expectativa para aquela célula.
    private static List<string> Divergencias(IntervaloA1 alvo, CelulaDaPlanilhaDto?[][] lidas, IReadOnlyList<IReadOnlyList<string?>> esperados)
    {
        var divergencias = new List<string>();
        for (var i = 0; i < lidas.Length; i++)
        for (var j = 0; j < lidas[i].Length; j++)
        {
            if (esperados[i][j] is not { } esperado) continue;
            var atual = lidas[i][j];
            var exibido = atual?.ValorExibido ?? string.Empty;
            if (!string.Equals(exibido, esperado, StringComparison.Ordinal) &&
                !(atual?.ValorBruto is { } bruto && string.Equals(bruto.ToString(), esperado, StringComparison.Ordinal)))
                divergencias.Add($"{IntervaloA1.Endereco(alvo.Linha + i, alvo.Coluna + j)}: esperado \"{esperado}\", atual \"{exibido}\"");
        }
        return divergencias;
    }

    private async Task<InstantaneoDoPedidoDeEscrita> LerEstadoAsync(PlanilhaCadastradaDto planilha, IntervaloA1 alvo,
        CancellationToken cancellationToken) =>
        InstantaneoDoPedidoDeEscrita.DaLeitura(planilha.Alias, planilha.IdDaPlanilha, alvo,
            await provedor.LerAsync(planilha.IdDaPlanilha, alvo, (int)alvo.QuantidadeDeCelulas, cancellationToken));

    private static IReadOnlyList<CelulaAlteradaDto> Celulas(IntervaloA1 alvo, CelulaDaPlanilhaDto?[][] anteriores,
        IReadOnlyList<IReadOnlyList<ValorDeCelula>> valores) =>
        anteriores.SelectMany((linha, i) => linha.Select((anterior, j) => new CelulaAlteradaDto
        {
            Aba = alvo.Aba!,
            Endereco = IntervaloA1.Endereco(alvo.Linha + i, alvo.Coluna + j),
            ValorAnterior = anterior?.ValorExibido,
            FormulaAnterior = anterior?.Formula,
            ValorNovo = (valores[i][j] ?? ValorDeCelula.Vazio).ToString()
        })).ToArray();

    private static string Parametros(string alias, string intervalo, string valores, string hash) =>
        JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["alias"] = alias, ["intervalo"] = intervalo, ["valores"] = valores, ["valores_anteriores_hash"] = hash
        });

    private static string Parametro(AprovacaoDeAcao aprovacao, string nome) =>
        PayloadDaAcao.Parametro(aprovacao.Payload, nome) ?? throw new InvalidOperationException($"Pedido sem {nome}.");

    // Os valores novos como JSON: texto, número, booleano ou nulo (célula vazia). Erro de fórmula não é valor que se escreve.
    private static string ValoresJson(IReadOnlyList<IReadOnlyList<ValorDeCelula>> valores)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var linha in valores)
            {
                json.WriteStartArray();
                foreach (var valor in linha.Select(v => v ?? ValorDeCelula.Vazio))
                    switch (valor.Tipo)
                    {
                        case TipoDeValorDaCelula.Vazio: json.WriteNullValue(); break;
                        case TipoDeValorDaCelula.Texto: json.WriteStringValue(valor.Texto); break;
                        case TipoDeValorDaCelula.Numero: json.WriteNumberValue(valor.Numero!.Value); break;
                        case TipoDeValorDaCelula.Booleano: json.WriteBooleanValue(valor.Booleano!.Value); break;
                        default: throw new ArgumentException("Valores devem ser texto, número, booleano ou null.", nameof(valores));
                    }
                json.WriteEndArray();
            }
            json.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static IReadOnlyList<IReadOnlyList<ValorDeCelula>> LerValores(string json)
    {
        using var documento = JsonDocument.Parse(json);
        return documento.RootElement.EnumerateArray().Select(linha => (IReadOnlyList<ValorDeCelula>)linha.EnumerateArray()
            .Select(valor => valor.ValueKind switch
            {
                JsonValueKind.Null => ValorDeCelula.Vazio,
                JsonValueKind.String => ValorDeCelula.DeTexto(valor.GetString()!),
                JsonValueKind.Number => ValorDeCelula.DeNumero(double.Parse(valor.GetRawText(), CultureInfo.InvariantCulture)),
                JsonValueKind.True => ValorDeCelula.DeBooleano(true),
                JsonValueKind.False => ValorDeCelula.DeBooleano(false),
                _ => throw new InvalidOperationException("Valor fora da forma do pedido.")
            }).ToArray()).ToArray();
    }

    private static string Resumo(ResultadoDaEscritaDto escrita)
    {
        var texto = new StringBuilder("Escrita aplicada em ").Append(escrita.Planilha).Append(' ').Append(string.Join(", ", escrita.Intervalos))
            .Append(':');
        foreach (var celula in escrita.Celulas)
            texto.Append(' ').Append(celula.Endereco).Append(" \"").Append(celula.ValorAnterior ?? "").Append("\" → \"")
                .Append(celula.ValorNovo).Append("\";");
        return texto.Length <= MaximoDoResumo ? texto.ToString() : texto.ToString(0, MaximoDoResumo) + "…";
    }

    private static SituacaoDaEscritaPedida Situacao(EstadoDaAprovacaoDeAcao estado) => estado switch
    {
        EstadoDaAprovacaoDeAcao.Pendente => SituacaoDaEscritaPedida.AguardandoDono,
        EstadoDaAprovacaoDeAcao.Executada => SituacaoDaEscritaPedida.Executada,
        EstadoDaAprovacaoDeAcao.Incerto or EstadoDaAprovacaoDeAcao.EmExecucao => SituacaoDaEscritaPedida.Incerta,
        _ => SituacaoDaEscritaPedida.NaoEscrita
    };

    private async Task<(PlanilhasAppService Vista, Dante.Domain.Demandas.ProjetoOperacional Projeto)> VistaAsync(
        EscopoDePlanilhasDaExecucao escopo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(escopo);
        var projeto = await ProjetoAsync(escopo.IdExecucao, cancellationToken) ??
            throw new FalhaDePlanilhaException(MotivoDaFalhaDePlanilha.Indisponivel, MotivoSemProjeto);
        return (Vista(new CadastroDoProjeto(cadastro, projeto.Chave)), projeto);
    }

    private PlanilhasAppService Vista(ICadastroDePlanilhas filtrado) => new(provedor, conexao, filtrado, auditoria);

    // O projeto operacional ativo da demanda da execução (ou da raiz dela), lido do ledger; nulo fora disso.
    private async Task<Dante.Domain.Demandas.ProjetoOperacional?> ProjetoAsync(Guid idExecucao, CancellationToken cancellationToken)
    {
        if (await execucoes.ObterPorIdAsync(idExecucao, cancellationToken) is not { } execucao) return null;
        if (execucao.IdDemanda is null && !execucao.Raiz &&
            await execucoes.ObterPorIdAsync(execucao.IdExecucaoRaiz, cancellationToken) is { } raiz)
            execucao = raiz;
        if (execucao.IdDemanda is not { } idDemanda || await demandas.ObterPorIdAsync(idDemanda, cancellationToken) is not { } demanda ||
            await projetos.ObterPorIdAsync(demanda.IdProjeto, cancellationToken) is not { } projeto || !projeto.AceitaDemandas)
            return null;
        return projeto;
    }
}
