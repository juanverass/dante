using Dante.Domain.Agentes;

namespace Dante.Application.Execucoes;

// Quem pediu o trabalho (#490, AD-157): a execução da esteira contínua (raiz com Issue da esteira) ou qualquer outro pedido, que é
// sempre de uma pessoa. A ordem dos valores é a ordem da fila.
public enum ClasseDoTrabalho
{
    PedidoDePessoa,
    Continuo
}

// Trabalho pronto como a reivindicação justa o vê, tudo lido do banco: conta pela versão do agente da etapa (nula quando o trabalho
// não abre sessão de agente), projeto pelo alias do contexto da execução ("" fora de repositório) e classe pela Issue da esteira.
// A prioridade legada do trabalho não entra aqui: ela só vale na ordem de sempre, com a distribuição desligada.
public sealed record CandidatoDaFila(Guid Id, AgentKind? Conta, string Projeto, ClasseDoTrabalho Classe, DateTimeOffset CriadoEm);

// Uma conta no instante da reivindicação. Com vaga para pessoa, a vaga já está reservada para esta reivindicação; Motivo diz por que
// a classe recusada espera (sem vaga ou saturada vale para as duas; só a reserva recusa apenas o contínuo).
public sealed record ContaNoRetrato(AgentKind Conta, bool AdmitePessoa, bool AdmiteContinuo, string? Motivo);

// Vagas que um projeto ocupa agora numa conta e a vez em que recebeu a última (0: nunca). A vez é um contador, não um instante.
public sealed record ProjetoNaConta(AgentKind Conta, string Projeto, int EmUso, long UltimaVez);

// Retrato das contas que a reivindicação recebe (#490, AD-157). ProximaAbertura: quando a primeira conta saturada volta a admitir.
public sealed record RetratoDasContas(IReadOnlyList<ContaNoRetrato> Contas, IReadOnlyList<ProjetoNaConta> Projetos,
    DateTimeOffset? ProximaAbertura);

public sealed record TrabalhoEsperando(Guid Id, string Motivo);

// Escolha justa entre os trabalhos prontos (#490, AD-157). Ordem: classe (pessoa, depois contínuo), projeto com menos vagas em uso
// naquela conta, projeto atendido há mais tempo naquela conta e, por fim, ordem de chegada (criado_em, que a devolução não muda). A
// prioridade legada não passa por cima da distribuição entre projetos. Quem não abre sessão não espera vaga; quem abriria sessão numa conta que não admite a sua
// classe espera, com o motivo. Conta fora do retrato não é barrada aqui: OcuparAsync continua como guarda.
public static class DistribuicaoDaFila
{
    public static (IReadOnlyList<CandidatoDaFila> Elegiveis, IReadOnlyList<TrabalhoEsperando> Esperando) Ordenar(
        IEnumerable<CandidatoDaFila> candidatos, RetratoDasContas retrato)
    {
        ArgumentNullException.ThrowIfNull(candidatos);
        ArgumentNullException.ThrowIfNull(retrato);
        var contas = retrato.Contas.ToDictionary(c => c.Conta);
        var projetos = retrato.Projetos.ToDictionary(p => (p.Conta, p.Projeto));
        var elegiveis = new List<CandidatoDaFila>();
        var esperando = new List<TrabalhoEsperando>();
        foreach (var candidato in candidatos)
        {
            if (candidato.Conta is { } conta && contas.TryGetValue(conta, out var situacao) &&
                !(candidato.Classe == ClasseDoTrabalho.PedidoDePessoa ? situacao.AdmitePessoa : situacao.AdmiteContinuo))
                esperando.Add(new TrabalhoEsperando(candidato.Id, situacao.Motivo ?? $"Aguardando vaga da conta {conta}"));
            else elegiveis.Add(candidato);
        }
        return (elegiveis
            .OrderBy(c => c.Classe)
            .ThenBy(c => Projeto(c)?.EmUso ?? 0)
            .ThenBy(c => Projeto(c)?.UltimaVez ?? 0)
            .ThenBy(c => c.CriadoEm)
            .ThenBy(c => c.Id)
            .ToArray(), esperando);

        ProjetoNaConta? Projeto(CandidatoDaFila candidato) =>
            candidato.Conta is { } conta && projetos.TryGetValue((conta, candidato.Projeto), out var projeto) ? projeto : null;
    }
}
