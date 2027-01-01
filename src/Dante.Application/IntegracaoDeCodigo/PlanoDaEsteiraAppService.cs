using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;
using Dante.Application.IntegracaoDeCi;
using Dante.Application.Uso;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Application.IntegracaoDeCodigo;

// Plano Sombra da esteira (#359). Só compõe o que já existe, sem regra paralela:
// * Issue, política e base: ISelecaoDeCandidatasAppService (AD-80) — seleção inteira ou reavaliação de uma Issue;
// * grupo e agentes: ICadastroDeGruposAppService.ResolverParaExecucaoAsync (AD-69), que confere cada participante com
//   a versão atual do agente e a capacidade de escrita do host (ConfinamentoDeEscrita, AD-79);
// * quem implementaria: DecisaoDeContinuidade.Decidir (AD-84) sobre as cotas lidas por LeituraDeCotaDoAgente, como na
//   primeira fronteira de um roteiro (nenhum ativo, nenhuma troca); sem política de continuidade, o papel do passo
//   implementar. A cota (que lança a CLI do driver, como o codex app-server) só é lida quando (a) e (b) não bloqueiam:
//   Issue que não pode ser executada não inicia processo de agente; (c) e (d) ficam Indeterminado (#369);
// * CI: IRepositoriosDeCi (AD-77), sem rede; mutações: o catálogo da AD-72 (CatalogoDeAcoes).
// Toda falha de leitura vira gate não configurado ou indeterminado. Nada é gravado, pedido ou iniciado.
public sealed class PlanoDaEsteiraAppService(
    ISelecaoDeCandidatasAppService selecao,
    ConfinamentoDeEscrita confinamento,
    ICadastroDeGruposAppService? grupos = null,
    IUsageQuotaReader? cotas = null,
    IRepositoriosDeCi? ci = null,
    TimeProvider? relogio = null) : IPlanoDaEsteiraAppService
{
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    private static readonly PassoDoRoteiro[] RoteiroPadrao =
    [
        new(TipoDePassoDoRoteiro.Implementar), new(TipoDePassoDoRoteiro.Revisar), new(TipoDePassoDoRoteiro.Corrigir),
        new(TipoDePassoDoRoteiro.AprovacaoHumana)
    ];

    public async Task<PlanoDaEsteiraDto> PlanejarAsync(PedidoDoPlanoDaEsteiraDto pedido,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pedido);
        var lida = pedido.Numero is { } numero
            ? await selecao.ReavaliarAsync(pedido.Alias, numero, cancellationToken)
            : await selecao.SelecionarAsync(pedido.Alias, cancellationToken);
        var candidata = lida.Situacao != SituacaoDaSelecao.Concluida ? null
            : pedido.Numero is { } pedida ? lida.Candidatas.SingleOrDefault(c => c.Identidade.Numero == pedida)
            : lida.Proxima;
        var issue = candidata is null ? null : new IssueDoPlanoDto(candidata.Identidade, candidata.Titulo,
            candidata.UrlOficial, candidata.Labels, candidata.Dependencias, candidata.AutorizadaPor);

        var gateDaApp = GateDaApp(lida);
        var gateDaIssue = GateDaIssue(pedido, lida, candidata);
        // #369: com a Issue já inelegível em (a) ou (b), nenhuma leitura de cota inicia a CLI de um agente.
        var bloqueioAnterior = new[] { gateDaApp, gateDaIssue }.FirstOrDefault(g => g.Bloqueia);
        var agentes = await AgentesAsync(pedido, lida.Alias, bloqueioAnterior, cancellationToken);
        var gates = new List<GateDaEsteiraDto>
        {
            gateDaApp,
            gateDaIssue,
            agentes.Escritor,
            agentes.Revisao,
            GateDoCi(lida.Alias, issue),
            GateDasMutacoes(),
            new(GateDaEsteira.ProtecaoDaCredencialDoPush, SituacaoDoGateDaEsteira.Pendente,
                "Sem evidência registrada. Durante o git push do host, o token de instalação (minutos, uma operação, um " +
                "repositório) pode ser lido em /proc/<pid>/environ por outro processo do mesmo UID fora de namespace de " +
                "PID próprio (AD-82). A mitigação precisa ser comprovada antes do primeiro push."),
            new(GateDaEsteira.AutorizacaoOperacional, SituacaoDoGateDaEsteira.Pendente,
                "Migrations canônicas, serviço, runner, sandbox do host e Orquestracao:Habilitada só mudam com " +
                "autorização operacional separada; o plano não altera nada disso.")
        };

        return new PlanoDaEsteiraDto
        {
            Pedido = pedido,
            ObtidoEm = relogio.GetUtcNow(),
            Situacao = gates.Any(g => g.Bloqueia) ? SituacaoDoPlanoDaEsteira.Bloqueado
                : SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana,
            Selecao = lida,
            Issue = issue,
            Grupo = agentes.Resolucao?.Nome,
            VersaoDoGrupo = agentes.Resolucao?.Versao?.Numero,
            HashDoGrupo = agentes.Resolucao?.Versao?.HashDaConfiguracao,
            Agentes = agentes.Lista,
            Implementador = agentes.Implementador,
            Revisor = agentes.Revisor,
            Etapas = Etapas(agentes),
            Gates = gates,
            Riscos = Riscos(agentes),
            HashDaIdentidade = HashDaIdentidade(lida, issue, agentes)
        };
    }

    // O plano da correção de uma PR devolvida pela revisão humana (#240, AD-165): os mesmos gates de agentes da escrita (grupo no modo
    // Roteiro e no repositório, implementador com escrita confinada e cota, revisor independente confinado, mutações só com aprovação),
    // sem a seleção da Issue nova (a devolvida está em revisão, não pronta, e a PR já existe). Pela diretriz do dono, quem corrige é
    // Claude e quem revisa é Codex, e o roteiro termina na aprovação do resultado: sem isso, o grupo não corrige.
    public async Task<PlanoDaEsteiraDto> PlanejarCorrecaoAsync(PedidoDoPlanoDaEsteiraDto pedido,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pedido);
        var agentes = await AgentesAsync(pedido, pedido.Alias, null, cancellationToken);
        // Todo papel que pode escrever na correção: o de cada passo que escreve (implementar e corrigir) e cada implementador da
        // continuidade por cota, que pode receber a escrita no meio do passo (#344). Nenhum deles pode ser outro agente que não o Claude,
        // para a escrita nunca passar a outro driver; e todo passo de revisão é do Codex.
        var configuracao = agentes.Configuracao;
        var escrevem = (configuracao?.Roteiro.Where(p => p.Escreve).Select(p => p.Papel) ?? [])
            .Concat(configuracao?.Continuidade?.Implementadores ?? []).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var revisam = (configuracao?.Roteiro.Where(p => p.Tipo == TipoDePassoDoRoteiro.Revisar).Select(p => p.Papel) ?? [])
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var escritor = agentes.Escritor;
        if (!escritor.Bloqueia && agentes.Lista.FirstOrDefault(a => escrevem.Contains(a.Papel) && a.Driver != AgentKind.Claude) is { } outro)
            escritor = new(GateDaEsteira.AgenteEscritor, SituacaoDoGateDaEsteira.Bloqueado,
                $"A correção devolvida pela revisão é do Claude; o papel {outro.Papel} ({outro.Handle}, {outro.Driver}) escreveria nela.");
        var revisao = agentes.Revisao;
        if (!revisao.Bloqueia && agentes.Lista.FirstOrDefault(a => revisam.Contains(a.Papel) && a.Driver != AgentKind.Codex) is { } revisor)
            revisao = new(GateDaEsteira.RevisorIndependente, SituacaoDoGateDaEsteira.Bloqueado,
                $"A correção devolvida pela revisão é revisada pelo Codex; o revisor seria {revisor.Papel} ({revisor.Handle}, {revisor.Driver}).");
        if (!revisao.Bloqueia && agentes.Configuracao?.Roteiro.Any(p => p.Tipo == TipoDePassoDoRoteiro.AprovacaoHumana) != true)
            revisao = new(GateDaEsteira.RevisorIndependente, SituacaoDoGateDaEsteira.Bloqueado,
                $"O roteiro do grupo {agentes.Resolucao?.Nome} não termina na aprovação do resultado; a correção não seria publicada.");
        var lida = new SelecaoDeCandidatasDto { Alias = pedido.Alias, Situacao = SituacaoDaSelecao.Concluida, ObtidaEm = relogio.GetUtcNow() };
        var gates = new List<GateDaEsteiraDto> { escritor, revisao, GateDasMutacoes() };
        return new PlanoDaEsteiraDto
        {
            Pedido = pedido,
            ObtidoEm = relogio.GetUtcNow(),
            Situacao = gates.Any(g => g.Bloqueia) ? SituacaoDoPlanoDaEsteira.Bloqueado : SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana,
            Selecao = lida,
            Grupo = agentes.Resolucao?.Nome,
            VersaoDoGrupo = agentes.Resolucao?.Versao?.Numero,
            HashDoGrupo = agentes.Resolucao?.Versao?.HashDaConfiguracao,
            Agentes = agentes.Lista,
            Implementador = escritor.Bloqueia ? null : agentes.Implementador,
            Revisor = revisao.Bloqueia ? null : agentes.Revisor,
            Etapas = Etapas(agentes),
            Gates = gates,
            Riscos = Riscos(agentes),
            HashDaIdentidade = HashDaIdentidade(lida, null, agentes)
        };
    }

    // ---- (a) e (b): seleção da AD-80 ----

    // A seleção lê, nesta ordem, alias e política, a conexão e o repositório no provedor. Sem versão da política, a
    // falha foi antes da App; com a política e sem a base, foi na App (conexão, credencial, permissão ou rede).
    private static GateDaEsteiraDto GateDaApp(SelecaoDeCandidatasDto lida)
    {
        const GateDaEsteira gate = GateDaEsteira.GitHubAppDeLeitura;
        if (lida.Base is { } baseLida)
            return new(gate, SituacaoDoGateDaEsteira.Satisfeito,
                $"Repositório {baseLida.Repositorio.NomeCompleto} (ID {baseLida.Repositorio.IdNoProvedor}) lido pela " +
                $"conexão {baseLida.Repositorio.Conexao.Id}: {baseLida.BranchPadrao} em {baseLida.ShaDaBranchPadrao}.");
        if (lida.VersaoDaPolitica is null)
            return new(gate, SituacaoDoGateDaEsteira.Indeterminado,
                "Não avaliada: o alias ou a política falharam antes da leitura pela App.");
        return Falha(gate, lida);
    }

    private static GateDaEsteiraDto GateDaIssue(PedidoDoPlanoDaEsteiraDto pedido, SelecaoDeCandidatasDto lida,
        CandidataDaEsteiraDto? candidata)
    {
        const GateDaEsteira gate = GateDaEsteira.PoliticaEIssueAutorizada;
        if (lida.VersaoDaPolitica is null) return Falha(gate, lida);
        var politica = $"Política v{lida.VersaoDaPolitica} ({Curto(lida.HashDaPolitica)})";
        if (lida.Base is null)
            return new(gate, SituacaoDoGateDaEsteira.Indeterminado,
                $"{politica} lida; nenhuma Issue avaliada, porque o repositório não foi lido" +
                (lida.Mensagem is { } mensagem ? $" ({mensagem})" : "") + ".");
        if (lida.Situacao == SituacaoDaSelecao.Falhou) return Falha(gate, lida);
        if (lida.Situacao == SituacaoDaSelecao.Incompleta)
            return new(gate, SituacaoDoGateDaEsteira.Indeterminado,
                $"{politica}: {lida.Mensagem ?? "seleção incompleta"} Nenhuma Issue é a próxima.");
        if (candidata is null)
        {
            var exclusao = pedido.Numero is { } numero ? lida.Excluidas.FirstOrDefault(e => e.Numero == numero) : null;
            return new(gate, SituacaoDoGateDaEsteira.Bloqueado, exclusao is not null
                ? $"{politica}: a Issue #{exclusao.Numero} não é candidata ({Exclusao(exclusao)})."
                : $"{politica}: nenhuma Issue candidata ({lida.Excluidas.Count} excluída(s) pelos gates).");
        }
        var identidade = candidata.Identidade;
        if (pedido.ShaBaseEsperado is { } esperado &&
            !string.Equals(esperado.Trim(), identidade.ShaDaBase, StringComparison.OrdinalIgnoreCase))
            return new(gate, SituacaoDoGateDaEsteira.Bloqueado,
                $"O SHA base mudou: o plano anterior viu {Curto(esperado.Trim())}, o GitHub mostra agora " +
                $"{identidade.ShaDaBase} em {identidade.BranchDaBase}. Refaça o plano sobre a base nova.");
        var autores = string.Join(", ", candidata.AutorizadaPor.Select(u => $"{u.Login} ({u.Id})"));
        // #371 (AD-91): a label só seleciona. O texto diz o que ela prova e o que não prova.
        return new(gate, SituacaoDoGateDaEsteira.Satisfeito,
            $"{politica}: Issue #{identidade.Numero} (ID {identidade.IdDaIssue}) com as labels de autorização aplicadas " +
            $"por {autores}, sem GitHub App delegada, sobre {identidade.BranchDaBase} em {identidade.ShaDaBase}. A label " +
            "não prova ação manual (interface, CLI gh, OAuth ou token pessoal da mesma conta chegam iguais): a " +
            "autorização humana verificável da execução é a aprovação do claim pelo dono no gateway (AD-72).");
    }

    private static GateDaEsteiraDto Falha(GateDaEsteira gate, SelecaoDeCandidatasDto lida)
    {
        var situacao = lida.MotivoDaFalha switch
        {
            MotivoDaFalhaDeCodigo.NaoConfigurado => SituacaoDoGateDaEsteira.NaoConfigurado,
            MotivoDaFalhaDeCodigo.LimiteDeTaxa or MotivoDaFalhaDeCodigo.Indisponivel or MotivoDaFalhaDeCodigo.Incompleto =>
                SituacaoDoGateDaEsteira.Indeterminado,
            null => SituacaoDoGateDaEsteira.Indeterminado,
            _ => SituacaoDoGateDaEsteira.Bloqueado
        };
        var motivo = lida.MotivoDaFalha is { } m ? $"{m}: " : "";
        return new(gate, situacao, $"{motivo}{lida.Mensagem ?? "a seleção não leu o repositório."}");
    }

    private static string Exclusao(ExclusaoDaCandidataDto exclusao) =>
        exclusao.Referencia is { } referencia ? $"{exclusao.Motivo}, #{referencia}" : exclusao.Motivo.ToString();

    // ---- (c) e (d): grupo, capacidade do host e cotas ----

    private sealed record Agentes(ResolucaoDeGrupoDto? Resolucao, ConfiguracaoDoGrupo? Configuracao,
        IReadOnlyList<AgenteDoPlanoDto> Lista, string? Implementador, string? Revisor, GateDaEsteiraDto Escritor,
        GateDaEsteiraDto Revisao);

    private async Task<Agentes> AgentesAsync(PedidoDoPlanoDaEsteiraDto pedido, string alias,
        GateDaEsteiraDto? bloqueioAnterior, CancellationToken cancellationToken)
    {
        Agentes Sem(SituacaoDoGateDaEsteira situacao, string motivo, ResolucaoDeGrupoDto? resolucao = null) =>
            new(resolucao, null, [], null, null, new(GateDaEsteira.AgenteEscritor, situacao, motivo),
                new(GateDaEsteira.RevisorIndependente, situacao, motivo));

        if (string.IsNullOrWhiteSpace(pedido.Grupo))
            return Sem(SituacaoDoGateDaEsteira.NaoConfigurado, "Nenhum grupo Roteiro informado para executar a Issue.");
        if (grupos is null)
            return Sem(SituacaoDoGateDaEsteira.NaoConfigurado, "O cadastro de grupos não está disponível neste host (sem banco).");
        ResolucaoDeGrupoDto resolucao;
        try
        {
            resolucao = await grupos.ResolverParaExecucaoAsync(pedido.Grupo, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Sem(SituacaoDoGateDaEsteira.Indeterminado, $"O grupo não pôde ser lido ({exception.GetType().Name}).");
        }
        if (!resolucao.Resolvido || resolucao.Versao?.Configuracao is not { } configuracao)
            return Sem(resolucao.Falha switch
            {
                FalhaNaResolucaoDeGrupo.NomeInvalido or FalhaNaResolucaoDeGrupo.Inexistente
                    or FalhaNaResolucaoDeGrupo.SemVersaoAtiva => SituacaoDoGateDaEsteira.NaoConfigurado,
                FalhaNaResolucaoDeGrupo.Indisponivel => SituacaoDoGateDaEsteira.Indeterminado,
                _ => SituacaoDoGateDaEsteira.Bloqueado
            }, resolucao.Erro ?? "O grupo não pôde ser resolvido para uma execução.", resolucao.Resolvido ? null : resolucao);
        if (configuracao.Modo != ModoDeCoordenacao.Roteiro)
            return Sem(SituacaoDoGateDaEsteira.Bloqueado,
                $"O grupo {resolucao.Nome} é do modo Coordenador; a esteira executa por roteiro (AD-69).", resolucao);
        if (Repositorio(resolucao, configuracao, alias) is { } foraDoRepositorio)
            return Sem(SituacaoDoGateDaEsteira.Bloqueado, foraDoRepositorio, resolucao);

        var continuidade = configuracao.Continuidade;
        var limiar = continuidade?.LimiarPercentual ?? PoliticaDeContinuidade.LimiarPadrao;
        var implementar = configuracao.Passo(TipoDePassoDoRoteiro.Implementar).Papel!;
        var revisar = configuracao.Roteiro.FirstOrDefault(p => p.Tipo == TipoDePassoDoRoteiro.Revisar)?.Papel;
        var implementadores = continuidade?.Implementadores ?? [implementar];

        // Uma leitura por driver, como na fronteira da continuidade; só de quem implementaria ou revisaria. Com (a) ou
        // (b) bloqueando, nenhuma: a cota fica Indeterminada (fail-closed) e as recusas de estrutura do grupo continuam
        // avaliadas, porque não dependem de processo.
        var leituras = new Dictionary<AgentKind, LeituraDeCota>();
        // As reservas da revisão (#518, AD-173) também revisariam: sem cota no preferido, a Issue segue com a reserva.
        var revisores = continuidade?.Revisores ?? (revisar is null ? [] : [revisar]);
        foreach (var papel in implementadores.Concat(revisores))
        {
            var driver = Participante(resolucao, papel).VersaoDoAgente.Configuracao.Driver;
            if (!leituras.ContainsKey(driver))
                leituras[driver] = bloqueioAnterior is null
                    ? await LerCotaAsync(driver, limiar, cancellationToken)
                    : CotaNaoLida(bloqueioAnterior.Gate);
        }

        var lista = resolucao.Participantes.Select(p =>
        {
            var agente = p.VersaoDoAgente.Configuracao;
            var implementa = implementadores.Contains(p.Papel);
            var precisaDeCota = implementa || revisores.Contains(p.Papel);
            return new AgenteDoPlanoDto(p.Papel, p.Handle, agente.Driver, p.VersaoDoAgente.Numero,
                p.VersaoDoAgente.HashDaConfiguracao, p.PodeEscrever,
                configuracao.Roteiro.Where(passo => passo.Papel == p.Papel).Select(passo => passo.Tipo.ToString()).ToArray(),
                continuidade?.Implementa(p.Papel) == true, p.PodeEscrever ? confinamento.Origem(agente.Driver) : null,
                implementa ? RecusaDoImplementador(resolucao, configuracao, p.Papel) : null,
                precisaDeCota ? leituras[agente.Driver] : null);
        }).ToArray();

        var (escritor, implementador) = Escritor(resolucao, configuracao, implementar, lista);
        var (revisao, revisor) = Revisao(resolucao, revisores, implementadores, lista);
        return new(resolucao, configuracao, lista, implementador, revisor, escritor, revisao);
    }

    // As mesmas fronteiras do pedido de roteiro (RoteirosAppService): um repositório só, dentro da política do grupo e
    // das concessões de cada participante.
    private static string? Repositorio(ResolucaoDeGrupoDto resolucao, ConfiguracaoDoGrupo configuracao, string alias)
    {
        var permitidos = configuracao.Politica.RepositoriosPermitidos ?? [];
        if (permitidos.Count > 0 && !permitidos.Contains(alias))
            return $"O grupo {resolucao.Nome} não trabalha em {alias}. Repositórios do grupo: {string.Join(", ", permitidos)}.";
        return resolucao.Participantes.FirstOrDefault(p => !p.VersaoDoAgente.Configuracao.PermiteRepositorio(alias)) is { } fora
            ? $"O agente {fora.Handle} (papel {fora.Papel}) não tem acesso a {alias}."
            : null;
    }

    private static ParticipanteResolvidoDto Participante(ResolucaoDeGrupoDto resolucao, string papel) =>
        resolucao.Participantes.Single(p => p.Papel == papel);

    // O que a fronteira da continuidade confere de cada implementador (AD-84): participação no roteiro, escrita no grupo
    // e confinamento autorizado pelo host para o driver, sempre contra a versão atual do agente.
    private string? RecusaDoImplementador(ResolucaoDeGrupoDto resolucao, ConfiguracaoDoGrupo configuracao, string papel)
    {
        var resolvido = Participante(resolucao, papel);
        var agente = resolvido.VersaoDoAgente.Configuracao;
        var participante = configuracao.Participante(papel);
        return ParticipacaoNoRoteiro.Recusa(participante, resolvido.Handle, agente, configuracao.Roteiro, confinamento,
                   configuracao.Continuidade)
               ?? (participante.PodeEscrever ? null : $"o papel {papel} não escreve no grupo")
               ?? (confinamento.Recusa(agente.Driver) is { } recusa ? $"{resolvido.Handle}: {recusa}" : null);
    }

    private (GateDaEsteiraDto Gate, string? Papel) Escritor(ResolucaoDeGrupoDto resolucao,
        ConfiguracaoDoGrupo configuracao, string implementar, IReadOnlyList<AgenteDoPlanoDto> lista)
    {
        const GateDaEsteira gate = GateDaEsteira.AgenteEscritor;
        AgenteDoPlanoDto Do(string papel) => lista.Single(a => a.Papel == papel);
        string Descrever(AgenteDoPlanoDto a) =>
            $"{a.Papel} ({a.Handle}, {a.Driver}, confinamento {a.Confinamento}): {a.Cota!.Motivo}";

        if (configuracao.Continuidade is not { } politica)
        {
            var agente = Do(implementar);
            if (agente.Recusa is { } recusa) return (new(gate, SituacaoDoGateDaEsteira.Bloqueado, recusa), null);
            return agente.Cota!.Situacao switch
            {
                SituacaoDaCota.Disponivel => (new(gate, SituacaoDoGateDaEsteira.Satisfeito,
                    $"{Descrever(agente)}. Grupo sem continuidade por cota."), implementar),
                SituacaoDaCota.Saturada => (new(gate, SituacaoDoGateDaEsteira.Bloqueado,
                    $"{Descrever(agente)}; sem continuidade por cota, ninguém assume."), null),
                _ => (new(gate, SituacaoDoGateDaEsteira.Indeterminado, $"{Descrever(agente)}; cota desconhecida não autoriza escrita."), null)
            };
        }

        // A primeira fronteira de um roteiro novo: nenhum ativo, nenhuma troca, nenhuma saturação registrada.
        var candidatos = politica.Implementadores.Select(papel => new CandidatoDaContinuidade(papel, Do(papel).Recusa,
            Do(papel).Cota!)).ToArray();
        var decisao = DecisaoDeContinuidade.Decidir(politica, null, 0, candidatos, relogio.GetUtcNow());
        var ordem = string.Join(" → ", politica.Implementadores);
        switch (decisao.Tipo)
        {
            case TipoDeDecisaoDeContinuidade.Executar:
                return (new(gate, SituacaoDoGateDaEsteira.Satisfeito,
                    $"{Descrever(Do(decisao.Papel!))}. Continuidade por cota {ordem} (AD-84): {decisao.Motivo}."), decisao.Papel);
            case TipoDeDecisaoDeContinuidade.Aguardar:
                // Leitura indeterminada de alguém capaz pode virar disponível numa nova leitura; só saturação é recusa.
                var indeterminado = candidatos.Any(c => c.RecusaDeCapacidade is null &&
                    c.Leitura.Situacao == SituacaoDaCota.Indeterminada);
                var ate = decisao.AguardarAte is { } instante ? $" até {instante.ToString("u", CultureInfo.InvariantCulture)}" : "";
                return (new(gate, indeterminado ? SituacaoDoGateDaEsteira.Indeterminado : SituacaoDoGateDaEsteira.Bloqueado,
                    $"Nenhum implementador elegível por cota ({ordem}){ate}: {decisao.Motivo}."), null);
            default:
                return (new(gate, SituacaoDoGateDaEsteira.Bloqueado,
                    $"Nenhum implementador pode escrever neste host ({ordem}): {decisao.Motivo}."), null);
        }
    }

    // O revisor do passo ou, só na falta de cota dele, a reserva (#518, AD-173), pela mesma decisão de cada revisão. Todos, reservas
    // inclusive, são independentes de quem implementa e têm a revisão confinada autorizada: o grupo com um que não cumpra isso é recusado.
    private (GateDaEsteiraDto Gate, string? Papel) Revisao(ResolucaoDeGrupoDto resolucao, IReadOnlyList<string> revisores,
        IReadOnlyList<string> implementadores, IReadOnlyList<AgenteDoPlanoDto> lista)
    {
        const GateDaEsteira gate = GateDaEsteira.RevisorIndependente;
        if (revisores.Count == 0)
            return (new(gate, SituacaoDoGateDaEsteira.Bloqueado, $"O roteiro do grupo {resolucao.Nome} não tem revisão."), null);
        var escritores = lista.Where(a => implementadores.Contains(a.Papel)).Select(a => a.Handle).ToHashSet();
        foreach (var papel in revisores)
        {
            var candidato = Do(papel);
            if (candidato.Escreve || implementadores.Contains(papel) || escritores.Contains(candidato.Handle))
                return (new(gate, SituacaoDoGateDaEsteira.Bloqueado,
                    $"O revisor {papel} ({candidato.Handle}) não é independente de quem implementa."), null);
            if (confinamento.RecusaDaRevisaoConfinada(candidato.Driver) is { } recusa)
                return (new(gate, SituacaoDoGateDaEsteira.Bloqueado, $"{papel} ({candidato.Handle}): {recusa}"), null);
        }
        var preferido = Do(revisores[0]);
        if (preferido.Cota!.Situacao == SituacaoDaCota.Saturada && revisores.Count > 1 &&
            DecisaoDoRevisor.Decidir(preferido.Papel, revisores.Select(r => new CandidatoARevisor(r, null, Do(r).Cota!)).ToArray(),
                relogio.GetUtcNow()) is { Papel: { } escolhido })
            return (new(gate, SituacaoDoGateDaEsteira.Satisfeito, $"{Descrever(preferido)}; revisor reserva {Descrever(Do(escolhido))}."),
                escolhido);
        return preferido.Cota.Situacao switch
        {
            SituacaoDaCota.Disponivel => (new(gate, SituacaoDoGateDaEsteira.Satisfeito, Descrever(preferido) + "."), preferido.Papel),
            SituacaoDaCota.Saturada => (new(gate, SituacaoDoGateDaEsteira.Bloqueado, Descrever(preferido) +
                (revisores.Count > 1 ? "; nenhum revisor reserva tem cota, e a revisão não roda." : "; a revisão não roda.")), null),
            _ => (new(gate, SituacaoDoGateDaEsteira.Indeterminado, Descrever(preferido) + "; cota desconhecida."), null)
        };

        AgenteDoPlanoDto Do(string papel) => lista.Single(a => a.Papel == papel);
        static string Descrever(AgenteDoPlanoDto a) =>
            $"{a.Papel} ({a.Handle}, {a.Driver}, revisão confinada somente leitura): {a.Cota!.Motivo}";
    }

    private static LeituraDeCota CotaNaoLida(GateDaEsteira gate) => new(SituacaoDaCota.Indeterminada, null, null, null,
        null, $"cota não lida, porque o gate {(gate == GateDaEsteira.GitHubAppDeLeitura ? "(a)" : "(b)")} já impede a " +
              "execução da Issue; nenhum processo de agente foi iniciado");

    private Task<LeituraDeCota> LerCotaAsync(AgentKind driver, int limiar, CancellationToken cancellationToken) =>
        cotas is null
            ? Task.FromResult(LeituraDeCota.Indisponivel("leitor de cota não configurado"))
            : LeituraDeCotaDoAgente.LerAsync(cotas, driver, limiar, relogio.GetUtcNow, cancellationToken);

    // ---- (e) e (f): CI e mutações ----

    private GateDaEsteiraDto GateDoCi(string alias, IssueDoPlanoDto? issue)
    {
        const GateDaEsteira gate = GateDaEsteira.CiNoHeadExato;
        if (ci is null) return new(gate, SituacaoDoGateDaEsteira.NaoConfigurado, "A integração de CI não está composta.");
        RepositorioDeCi repositorio;
        try
        {
            repositorio = ci.Resolver(alias);
        }
        catch (FalhaNaConsultaDeCiException exception)
        {
            return new(gate, exception.Motivo == MotivoDaFalhaNaConsultaDeCi.NaoConfigurada
                ? SituacaoDoGateDaEsteira.NaoConfigurado : SituacaoDoGateDaEsteira.Bloqueado, exception.Message);
        }
        catch (ArgumentException)
        {
            return new(gate, SituacaoDoGateDaEsteira.NaoConfigurado, "Alias sem identidade de CI.");
        }
        if (issue is not null && !string.Equals(repositorio.NomeCompleto, issue.Identidade.Repositorio.NomeCompleto,
                StringComparison.OrdinalIgnoreCase))
            return new(gate, SituacaoDoGateDaEsteira.Bloqueado,
                $"A conexão de CI de {alias} aponta {repositorio.NomeCompleto}, não {issue.Identidade.Repositorio.NomeCompleto}.");
        return new(gate, SituacaoDoGateDaEsteira.Pendente,
            $"Conexão de CI {repositorio.Conexao.Id} para {repositorio.NomeCompleto}. O check só existe depois da PR: " +
            "workflow_dispatch manual com -m:1 no head exato, conferido pelo head SHA lido na hora (AD-76/77). O runner " +
            "self-hosted não é isolado e não roda PR de fork.");
    }

    private static GateDaEsteiraDto GateDasMutacoes()
    {
        const GateDaEsteira gate = GateDaEsteira.AprovacaoDeCadaMutacao;
        var acoes = CatalogoDeAcoes.DoProvedorDeCodigo;
        if (acoes.Any(a => a.Politica != PoliticaDeAprovacao.Sempre || a.Risco != ClasseDeRisco.EfeitoExterno))
            return new(gate, SituacaoDoGateDaEsteira.Bloqueado,
                "Uma mutação do provedor de código não exige mais aprovação humana em todo pedido; nada segue.");
        return new(gate, SituacaoDoGateDaEsteira.Pendente,
            $"Cada mutação ({string.Join(", ", acoes.Select(a => a.Nome))}) exige o dono aprovar o hash do payload e " +
            "executa uma vez pelo gateway (AD-72/82/83). O plano não pede nenhuma.");
    }

    // ---- etapas, riscos e identidade ----

    private static IReadOnlyList<EtapaPrevistaDto> Etapas(Agentes agentes)
    {
        var configuracao = agentes.Configuracao;
        var roteiro = configuracao?.Roteiro ?? RoteiroPadrao;
        var etapas = new List<EtapaPrevistaDto>();
        void Adicionar(TipoDeEtapaPrevista tipo, string? papel, string? acao, GateDaEsteira[] gates, string descricao,
            int? rodadas = null)
        {
            var agente = papel is null ? null : agentes.Lista.FirstOrDefault(a => a.Papel == papel)?.Handle;
            etapas.Add(new(etapas.Count + 1, tipo, papel, agente, acao, gates, descricao, rodadas));
        }
        string? Papel(TipoDePassoDoRoteiro tipo) => roteiro.FirstOrDefault(p => p.Tipo == tipo)?.Papel;
        // Com continuidade, quem escreve é decidido na fronteira; o plano mostra quem assumiria agora.
        string? Escritor(TipoDePassoDoRoteiro tipo) => configuracao?.Continuidade is not null ? agentes.Implementador : Papel(tipo);

        Adicionar(TipoDeEtapaPrevista.ReivindicarIssue, null, CatalogoDeAcoes.ReivindicarIssue.Nome,
            [GateDaEsteira.GitHubAppDeLeitura, GateDaEsteira.PoliticaEIssueAutorizada, GateDaEsteira.AprovacaoDeCadaMutacao],
            "status:ready → status:in-progress, depois de reavaliar a Issue, o SHA base e a política (AD-82).");
        Adicionar(TipoDeEtapaPrevista.Implementar, Escritor(TipoDePassoDoRoteiro.Implementar), null,
            [GateDaEsteira.AgenteEscritor], "Escreve só na worktree da execução, sem commit, push nem credencial (AD-71/79).");
        Adicionar(TipoDeEtapaPrevista.Revisar, Papel(TipoDePassoDoRoteiro.Revisar), null, [GateDaEsteira.RevisorIndependente],
            "Lê a worktree e registra um veredito estruturado (AD-69).");
        if (roteiro.Any(p => p.Tipo == TipoDePassoDoRoteiro.Corrigir))
        {
            var rodadas = configuracao?.Politica.RodadasDeRevisaoMaximas;
            Adicionar(TipoDeEtapaPrevista.Corrigir, Escritor(TipoDePassoDoRoteiro.Corrigir), null, [GateDaEsteira.AgenteEscritor],
                "Corrige a partir do veredito, na mesma worktree.", rodadas);
            Adicionar(TipoDeEtapaPrevista.Revisar, Papel(TipoDePassoDoRoteiro.Revisar), null,
                [GateDaEsteira.RevisorIndependente], "Revisa de novo; sem convergência no limite de rodadas, bloqueia.", rodadas);
        }
        Adicionar(TipoDeEtapaPrevista.AprovacaoHumanaDoRoteiro, null, null, [],
            "O dono decide sobre o artefato revisado, preso ao hash do conteúdo (AD-69).");
        Adicionar(TipoDeEtapaPrevista.PublicarBranch, null, CatalogoDeAcoes.PublicarBranch.Nome,
            [GateDaEsteira.AprovacaoDeCadaMutacao, GateDaEsteira.ProtecaoDaCredencialDoPush],
            "Push do host da branch dante/… sem --force, com token de uma operação (AD-82).");
        Adicionar(TipoDeEtapaPrevista.AbrirPullRequest, null, CatalogoDeAcoes.AbrirPullRequest.Nome,
            [GateDaEsteira.AprovacaoDeCadaMutacao], "PR da branch publicada, no commit aprovado (AD-82).");
        Adicionar(TipoDeEtapaPrevista.CiManualNoHead, null, CatalogoDeAcoes.DispararCi.Nome,
            [GateDaEsteira.CiNoHeadExato, GateDaEsteira.AprovacaoDeCadaMutacao],
            "workflow_dispatch manual no head exato da PR, pelo gateway e só se o host declarar o disparo (AD-132), uma vez por head; " +
            "dispara e segue: o resultado vale só para aquele SHA (AD-76/77) e não segura a entrega (AD-163).");
        Adicionar(TipoDeEtapaPrevista.ComentarRevisao, null, CatalogoDeAcoes.ComentarRevisao.Nome,
            [GateDaEsteira.RevisorIndependente, GateDaEsteira.AprovacaoDeCadaMutacao],
            "Comentário da revisão preso ao head da PR (AD-82).");
        Adicionar(TipoDeEtapaPrevista.EncaminharParaRevisao, null, CatalogoDeAcoes.EncaminharParaRevisao.Nome,
            [GateDaEsteira.AprovacaoDeCadaMutacao],
            "status:in-progress → status:review, só para PR aberta pelo D.A.N.T.E. (AD-83). O merge é sempre humano.");
        return etapas;
    }

    private static IReadOnlyList<string> Riscos(Agentes agentes)
    {
        var riscos = new List<string>
        {
            "O plano é uma leitura: claim e publicação reconferem Issue, SHA base e política antes de qualquer efeito " +
            "(TOCTOU, AD-82).",
            "O runner self-hosted é persistente e não isolado: só workflow_dispatch manual no próprio repositório; nunca " +
            "PR de fork ou código não confiável."
        };
        if (agentes.Lista.Any(a => a.Driver == AgentKind.Claude && a.Cota is not null))
            riscos.Add("A leitura de cota do Claude é experimental (AD-31): indeterminada, ele não recebe escrita (AD-84).");
        if (agentes.Configuracao?.Continuidade is not null)
            riscos.Add("Uma troca de implementador entrega trabalho parcial a outro agente; a revisão independente continua " +
                "obrigatória (AD-84).");
        return riscos;
    }

    // Uma linha por fato de identidade, em ordem fixa; ausentes como "-". Sem instantes de leitura nem cotas.
    private static string HashDaIdentidade(SelecaoDeCandidatasDto lida, IssueDoPlanoDto? issue, Agentes agentes)
    {
        var texto = new StringBuilder();
        void Linha(string nome, object? valor) =>
            texto.Append(nome).Append('=').Append(Convert.ToString(valor, CultureInfo.InvariantCulture) ?? "-").Append('\n');
        Linha("formato", 1);
        Linha("alias", lida.Alias);
        Linha("repositorio", lida.Base?.Repositorio.NomeCompleto);
        Linha("repositorio_id", lida.Base?.Repositorio.IdNoProvedor);
        Linha("conexao", lida.Base?.Repositorio.Conexao.Id);
        Linha("politica_versao", lida.VersaoDaPolitica);
        Linha("politica_hash", lida.HashDaPolitica);
        Linha("branch_base", lida.Base?.BranchPadrao);
        Linha("sha_base", lida.Base?.ShaDaBranchPadrao);
        Linha("issue", issue?.Identidade.Numero);
        Linha("issue_id", issue?.Identidade.IdDaIssue);
        Linha("issue_atualizada_em", issue?.Identidade.AtualizadaEm.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        Linha("grupo", agentes.Resolucao?.Nome);
        Linha("grupo_versao", agentes.Resolucao?.Versao?.Numero);
        Linha("grupo_hash", agentes.Resolucao?.Versao?.HashDaConfiguracao);
        foreach (var agente in agentes.Lista.OrderBy(a => a.Papel, StringComparer.Ordinal))
            Linha("agente", $"{agente.Papel}:{agente.Handle}:{agente.VersaoDoAgente}:{agente.HashDaVersao}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(texto.ToString())));
    }

    private static string Curto(string? valor) => valor is null ? "-" : valor.Length <= 12 ? valor : valor[..12];
}
