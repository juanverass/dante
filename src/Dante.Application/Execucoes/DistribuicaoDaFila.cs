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
// A prioridade legada do trabalho não entra aqui: ela só vale na ordem de sempre, com a distribuição desligada. PrioridadeDaIssue e
// RaizCriadaEm (#500, AD-166) vêm da raiz da execução: a posição da Issue na política, gravada pela esteira (nula sem Issue), e a
// criação da raiz, que nenhum passo, devolução ou retomada muda (nula sem execução).
// Reservas (#518, AD-173): só numa revisão com lista de revisores, as contas dos outros revisores, em ordem de preferência.
public sealed record CandidatoDaFila(Guid Id, AgentKind? Conta, string Projeto, ClasseDoTrabalho Classe, DateTimeOffset CriadoEm,
    int? PrioridadeDaIssue = null, DateTimeOffset? RaizCriadaEm = null, IReadOnlyList<AgentKind>? Reservas = null);

// Uma conta no instante da reivindicação. Com vaga para pessoa, a vaga já está reservada para esta reivindicação; Motivo diz por que
// a classe recusada espera (sem vaga ou saturada vale para as duas; só a reserva recusa apenas o contínuo). Saturada: fechada pelo limite
// do provider, e não por falta de vaga.
public sealed record ContaNoRetrato(AgentKind Conta, bool AdmitePessoa, bool AdmiteContinuo, string? Motivo,
    bool Saturada = false);

// Vagas que um projeto ocupa agora numa conta e a vez em que recebeu a última (0: nunca). A vez é um contador, não um instante.
public sealed record ProjetoNaConta(AgentKind Conta, string Projeto, int EmUso, long UltimaVez);

// Retrato das contas que a reivindicação recebe (#490, AD-157). ProximaAbertura: quando a primeira conta saturada volta a admitir.
public sealed record RetratoDasContas(IReadOnlyList<ContaNoRetrato> Contas, IReadOnlyList<ProjetoNaConta> Projetos,
    DateTimeOffset? ProximaAbertura);

public sealed record TrabalhoEsperando(Guid Id, string Motivo);

// Escolha justa entre os trabalhos prontos (#490, AD-157). Ordem: classe (pessoa, depois contínuo), projeto com menos vagas em uso
// naquela conta, projeto atendido há mais tempo naquela conta e ordem de chegada (criado_em, que a devolução não muda): essa ordem
// escolhe a classe e o projeto de cada posição, inclusive no empate entre projetos. Dentro do projeto escolhido (#500,
// AD-166), entre os trabalhos da mesma classe com vagas em uso e última vez empatadas, mesmo em contas diferentes, o trabalho da posição sai por prioridade da Issue, antiguidade da execução raiz (a execução em curso não perde o lugar a
// cada passo), criado_em e id; sem prioridade (pedido de pessoa, execução sem Issue), depois dos que têm, só por criado_em e id, como
// antes. Nenhuma prioridade passa por cima da distribuição entre projetos. Quem não abre sessão não espera vaga; quem abriria sessão numa conta que não admite a sua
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
        foreach (var lido in candidatos)
        {
            var candidato = ComReserva(lido);
            if (candidato.Conta is { } conta && contas.TryGetValue(conta, out var situacao) &&
                !(candidato.Classe == ClasseDoTrabalho.PedidoDePessoa ? situacao.AdmitePessoa : situacao.AdmiteContinuo))
                esperando.Add(new TrabalhoEsperando(candidato.Id, situacao.Motivo ?? $"Aguardando vaga da conta {conta}"));
            else elegiveis.Add(candidato);
        }
        // A ordem da AD-157 decide de que grupo sai cada posição, também no empate entre projetos; a ordem de dentro do grupo (#500,
        // AD-166) só decide qual trabalho do grupo ocupa a posição. O grupo é a classe, o projeto e a chave que a AD-157 olha antes da
        // chegada (vagas em uso e última vez na conta do trabalho), não a conta: trabalhos do mesmo projeto e classe em contas
        // diferentes, com uso e vez empatados, ocupam posições que a AD-157 não distingue e se desempatam por prioridade e raiz.
        var dentroDoGrupo = elegiveis
            .OrderBy(c => c.PrioridadeDaIssue ?? int.MaxValue)
            .ThenBy(c => c.PrioridadeDaIssue is null ? c.CriadoEm : c.RaizCriadaEm ?? c.CriadoEm)
            .ThenBy(c => c.CriadoEm)
            .ThenBy(c => c.Id)
            .GroupBy(Grupo)
            .ToDictionary(g => g.Key, g => new Queue<CandidatoDaFila>(g));
        return (elegiveis
            .OrderBy(c => c.Classe)
            .ThenBy(c => Projeto(c)?.EmUso ?? 0)
            .ThenBy(c => Projeto(c)?.UltimaVez ?? 0)
            .ThenBy(c => c.CriadoEm)
            .ThenBy(c => c.Id)
            .Select(c => dentroDoGrupo[Grupo(c)].Dequeue())
            .ToArray(), esperando);

        // A revisão da conta saturada sai pela conta do primeiro outro revisor que admite a classe (#518, AD-173), com a vaga dele; quem
        // decide o revisor, com a cota lida, é o executor. Conta cheia não é saturada: a revisão espera a vaga do preferido.
        CandidatoDaFila ComReserva(CandidatoDaFila candidato)
        {
            if (candidato is not { Conta: { } preferida, Reservas: { Count: > 0 } reservas } ||
                !contas.TryGetValue(preferida, out var situacao) || !situacao.Saturada) return candidato;
            foreach (var reserva in reservas)
                if (reserva != preferida && contas.TryGetValue(reserva, out var outra) &&
                    (candidato.Classe == ClasseDoTrabalho.PedidoDePessoa ? outra.AdmitePessoa : outra.AdmiteContinuo))
                    return candidato with { Conta = reserva };
            return candidato;
        }

        (ClasseDoTrabalho, string, int, long) Grupo(CandidatoDaFila candidato) =>
            (candidato.Classe, candidato.Projeto, Projeto(candidato)?.EmUso ?? 0, Projeto(candidato)?.UltimaVez ?? 0);

        ProjetoNaConta? Projeto(CandidatoDaFila candidato) =>
            candidato.Conta is { } conta && projetos.TryGetValue((conta, candidato.Projeto), out var projeto) ? projeto : null;
    }
}
