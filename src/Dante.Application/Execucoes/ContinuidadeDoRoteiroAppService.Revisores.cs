using Dante.Application.Comum;
using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Application.Execucoes;

// Revisor reserva por cota (#518, AD-173). A lista vem da política congelada na versão do grupo, e cada revisão decide de novo pela ordem.
public sealed partial class ContinuidadeDoRoteiroAppService
{
    public async Task<DecisaoDoRevisor?> DecidirRevisorAsync(Guid idEtapa, ConfinamentoDeEscrita confinamento, ControleDeContas contas,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confinamento);
        ArgumentNullException.ThrowIfNull(contas);
        if (await RevisaoAsync(idEtapa, cancellationToken) is not { } contexto) return null;
        var (execucao, etapa, revisores) = contexto;
        var snapshot = await participantes.ListarDaExecucaoAsync(execucao.Id, cancellationToken);
        var leituras = new Dictionary<AgentKind, LeituraDeCota>();
        var candidatos = new List<CandidatoARevisor>();
        foreach (var papel in revisores)
        {
            var participante = snapshot.SingleOrDefault(p => p.Papel == papel);
            var versao = participante is null ? null
                : await versoesDeAgente.ObterPorIdAsync(participante.IdVersaoDoAgente, cancellationToken);
            LeituraDeCota leitura;
            var recusa = RecusaDoRevisor(papel, participante, versao, confinamento);
            if (recusa is not null) leitura = LeituraDeCota.Indisponivel("não consultada");
            else if (!leituras.TryGetValue(versao!.Driver, out leitura!))
                leituras[versao.Driver] = leitura = await contas.LerCotaAsync(versao.Driver, cancellationToken);
            candidatos.Add(new CandidatoARevisor(papel, recusa, leitura));
            // Quem vem depois só importa com todos os anteriores sem cota: nenhuma leitura a mais no caso comum.
            if (recusa is null && leitura.Situacao == SituacaoDaCota.Disponivel) break;
        }
        return DecisaoDoRevisor.Decidir(etapa.Papel!, candidatos, fila.Agora);
    }

    public async Task<TrocaDeRevisorDto> TrocarRevisorAsync(PosseDoTrabalho posse, Guid idEtapa, string papel, string motivo,
        DateTimeOffset? resetEm, CancellationToken cancellationToken = default)
    {
        TrocaDeRevisorDto? troca = null;
        await fila.GravarComPosseAsync(posse, async token =>
        {
            var (execucao, etapa, revisores) = await RevisaoAsync(idEtapa, token) ??
                throw new InvalidOperationException("A etapa não é uma revisão de um roteiro com lista de revisores.");
            if (etapa.Terminal || etapa.Estado == EstadoDaEtapa.EmExecucao || etapa.Papel == papel || !revisores.Contains(papel))
                throw new InvalidOperationException("A revisão já começou, terminou ou o papel não está na lista de revisores.");
            var agora = fila.Agora;
            var nova = await ContinuacaoAsync(execucao, etapa, papel, token, agora);
            etapa.Ignorar($"Revisão passa a {papel} por cota.");
            await EventoAsync(execucao, nova, TipoDeEventoDeOrquestracao.RevisorTrocado, agora, token, ("de", etapa.Papel),
                ("providerDe", etapa.Agente?.ToString()), ("para", papel), ("providerPara", nova.Agente?.ToString()),
                (EtapaSubstituida, etapa.Id.ToString("D")), ("motivo", TextoUnicode.Cortar(motivo, 500)),
                ("reset", resetEm is { } reset ? Instante(reset) : null));
            await fila.EnfileirarAsync(TrabalhoDaFila.AvancarExecucao(execucao, nova, Chave(execucao, nova, agora), agora), token);
            await unidade.SalvarAlteracoesAsync(token);
            troca = new(etapa.Papel!, etapa.Agente, papel, nova.Agente!.Value, motivo, resetEm);
        }, EstadoDoTrabalho.Concluido, cancellationToken: cancellationToken);
        return troca!;
    }

    // Dado do evento RevisorTrocado: a etapa que a nova substitui. A autorização de refazer uma revisão (AD-95) é da primeira da cadeia.
    internal const string EtapaSubstituida = "etapaSubstituida";

    private async Task<(Execucao, EtapaDaExecucao, IReadOnlyList<string>)?> RevisaoAsync(Guid idEtapa, CancellationToken cancellationToken)
    {
        var etapa = await etapas.ObterPorIdAsync(idEtapa, cancellationToken);
        if (etapa is not { Passo: TipoDePassoDoRoteiro.Revisar, Papel: not null }) return null;
        var execucao = await execucoes.ObterPorIdAsync(etapa.IdExecucao, cancellationToken);
        if (execucao is not { Tipo: TipoDeExecucao.Roteiro } || execucao.Terminal) return null;
        return await PoliticaAsync(execucao.Id, cancellationToken) is { Revisores: { } revisores } ? (execucao, etapa, revisores) : null;
    }

    // Conferido de novo a cada revisão: versão congelada e íntegra, sem escrita no papel, capacidade revisar e revisão confinada.
    private static string? RecusaDoRevisor(string papel, ParticipanteDaExecucao? participante, VersaoDoAgente? versao,
        ConfinamentoDeEscrita confinamento)
    {
        if (participante is null) return $"o papel {papel} não está no snapshot";
        if (participante.PodeEscrever) return $"o papel {papel} escreve no grupo";
        if (versao is null || !versao.Integra || versao.HashDaConfiguracao != participante.HashDaConfiguracaoDoAgente)
            return $"a versão de {participante.HandleDoAgente} não confere com a congelada";
        if (!versao.Capacidades.Contains(CapacidadeDoAgente.Revisar)) return $"{participante.HandleDoAgente} não declara revisar";
        return confinamento.RecusaDaRevisaoConfinada(versao.Driver) is { } recusa ? $"{participante.HandleDoAgente}: {recusa}" : null;
    }
}
