using Dante.Application.Agentes;
using Dante.Domain.Agentes;
using Dante.Domain.Grupos;

namespace Dante.Application.Grupos;

// O que um agente precisa ter para ocupar um papel do roteiro (AD-69, #308, decisões A e D). Conferido ao salvar uma
// versão, ao ativá-la e ao resolver o grupo para uma execução, sempre contra a versão atual do agente: nada é
// inferido do prompt nem das instruções do agente.
// * Implementar e corrigir: capacidade implementar, escrita na versão do agente e driver com confinamento de escrita
//   conferido pelo host (ConfinamentoDeEscrita do Worker, AD-79): qualquer provider que o host confine e autorize, sem
//   provider fixo no papel. Sem a composição opt-in, só o sandbox da própria CLI (Codex).
// * Revisar: capacidade revisar e revisão confinada conferida pelo host (a mesma instância de ConfinamentoDeEscrita): o Codex
//   pela própria CLI, outro provider só com a revisão autorizada no sandbox de SO (#518, AD-173). O papel que revisa nunca
//   escreve (domínio, ConfiguracaoDoGrupo).
// * PodeEscrever do participante nunca passa do PodeEscrever da versão do agente.
// * Implementador da continuidade por cota (#344): capacidade implementar e escrita, como quem implementa. O
//   confinamento autorizado pelo host é exigido de quem o roteiro põe em implementar/corrigir (o grupo precisa poder
//   rodar hoje); dos demais implementadores ele é conferido a cada fronteira, e quem não o tem é pulado na troca.
internal static class ParticipacaoNoRoteiro
{
    internal static string? Recusa(ParticipanteDoGrupo participante, string handle, ConfiguracaoDoAgente agente,
        IReadOnlyList<PassoDoRoteiro> roteiro, ConfinamentoDeEscrita confinamento, PoliticaDeContinuidade? continuidade = null)
    {
        ArgumentNullException.ThrowIfNull(confinamento);
        if (participante.PodeEscrever && !agente.PodeEscrever)
            return $"O agente {handle} não tem escrita; o papel {participante.Papel} não pode escrever.";
        if (continuidade?.Implementa(participante.Papel) == true)
        {
            if (!agente.Capacidades.Contains(CapacidadeDoAgente.Implementar))
                return $"O agente {handle} não declara a capacidade implementar, exigida na continuidade (papel " +
                    $"{participante.Papel}).";
            if (agente.PerfilPadrao == AgentPermissionProfile.Plan)
                return $"O agente {handle} não tem modo padrão de escrita, exigido na continuidade (papel {participante.Papel}).";
        }
        // Reserva da revisão (#518, AD-173): o mesmo que se exige do revisor do passo, que passa pela conferência do roteiro logo abaixo.
        if (continuidade?.Revisa(participante.Papel) == true && roteiro.All(passo => passo.Papel != participante.Papel))
        {
            if (!agente.Capacidades.Contains(CapacidadeDoAgente.Revisar))
                return $"O agente {handle} não declara a capacidade revisar, exigida na lista de revisores (papel {participante.Papel}).";
            if (confinamento.RecusaDaRevisaoConfinada(agente.Driver) is { } recusaDaReserva)
                return $"O papel {participante.Papel} ({handle}) revisa: {recusaDaReserva}";
        }
        foreach (var passo in roteiro.Where(passo => passo.Papel == participante.Papel))
        {
            var (capacidade, acao) = passo.Tipo switch
            {
                TipoDePassoDoRoteiro.Revisar => (CapacidadeDoAgente.Revisar, "revisar"),
                TipoDePassoDoRoteiro.Corrigir => (CapacidadeDoAgente.Implementar, "corrigir"),
                _ => (CapacidadeDoAgente.Implementar, "implementar")
            };
            if (!agente.Capacidades.Contains(capacidade))
                return $"O agente {handle} não declara a capacidade {Nome(capacidade)}, exigida para {acao} " +
                    $"(papel {participante.Papel}).";
            if (passo.Escreve && confinamento.Recusa(agente.Driver) is { } recusa)
                return $"O papel {participante.Papel} ({handle}) escreve: {recusa}";
            if (passo.Tipo == TipoDePassoDoRoteiro.Revisar &&
                confinamento.RecusaDaRevisaoConfinada(agente.Driver) is { } recusaDaRevisao)
                return $"O papel {participante.Papel} ({handle}) revisa: {recusaDaRevisao}";
        }
        return null;
    }

    private static string Nome(CapacidadeDoAgente capacidade) => capacidade.ToString().ToLowerInvariant();
}
