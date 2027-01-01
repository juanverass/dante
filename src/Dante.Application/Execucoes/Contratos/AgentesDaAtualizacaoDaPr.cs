using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Os agentes do grupo da execução na atualização de uma PR em conflito com a branch principal (#423, AD-134): uma rodada do
// implementador na worktree da execução, para resolver os conflitos, e a revisão do resultado. Não é porta registrada: hosts
// adaptam entrada e saída e não implementam portas da Application. Quem tem sessões de agente (o Worker) conduz o passo e entrega,
// só para aquela chamada de AvancarAsync, a entrada/saída das sessões; as regras (quando a rodada começa, o que conta, o que é
// registrado, a trava da PR) ficam no caso de uso. Sem condução, a rodada e a revisão recusam sem gravar nada, e retomam quando
// um host que tem sessões conduzir o passo.
public sealed class AgentesDaAtualizacaoDaPr(
    Func<Guid, PapelNaAtualizacao, CancellationToken, Task<string?>> impedimento,
    Func<PedidoDeResolucaoDeConflitoDto, CancellationToken, Task<ResultadoDaRodadaDto>> resolverConflito,
    Func<PedidoDeRevisaoDaAtualizacaoDto, CancellationToken, Task<RevisaoDaAtualizacaoDto>> revisar)
{
    private readonly Func<Guid, PapelNaAtualizacao, CancellationToken, Task<string?>> impedimento =
        impedimento ?? throw new ArgumentNullException(nameof(impedimento));
    private readonly Func<PedidoDeResolucaoDeConflitoDto, CancellationToken, Task<ResultadoDaRodadaDto>> resolverConflito =
        resolverConflito ?? throw new ArgumentNullException(nameof(resolverConflito));
    private readonly Func<PedidoDeRevisaoDaAtualizacaoDto, CancellationToken, Task<RevisaoDaAtualizacaoDto>> revisar =
        revisar ?? throw new ArgumentNullException(nameof(revisar));

    // Nulo quando as sessões do papel podem abrir agora para esta execução (roteiro íntegro, versão congelada conferida no
    // catálogo, confinamento do driver, autorização prévia em vigor); senão, o motivo. Conferido antes de a rodada ser registrada:
    // falta de dependência não gasta a rodada.
    public Task<string?> ImpedimentoAsync(Guid idExecucao, PapelNaAtualizacao papel, CancellationToken cancellationToken = default) =>
        impedimento(idExecucao, papel, cancellationToken);

    // Abre a sessão do implementador, com todos os arquivos em conflito, e espera ela terminar. Não iniciada (sem vaga, cota ou
    // credencial agora, sessão recusada antes de qualquer processo): nada foi escrito, e a rodada não conta. Iniciada, conta como
    // usada, com a falha do host se o turno não terminou (nunca texto do agente). Cancelamento (o host parando) propaga.
    public Task<ResultadoDaRodadaDto> ResolverConflitoAsync(PedidoDeResolucaoDeConflitoDto pedido,
        CancellationToken cancellationToken = default) => resolverConflito(pedido, cancellationToken);

    // O revisor olha a resolução no hash dado e registra o veredito num DestinoDoVereditoDaAtualizacao. HashRevisado: o hash do
    // escopo da sessão, fixado pelo orquestrador. Falha: a sessão terminou sem veredito (o motivo, do host).
    public Task<RevisaoDaAtualizacaoDto> RevisarAsync(PedidoDeRevisaoDaAtualizacaoDto pedido,
        CancellationToken cancellationToken = default) => revisar(pedido, cancellationToken);
}

public enum PapelNaAtualizacao
{
    Implementador,
    Revisor
}

public sealed record PedidoDeResolucaoDeConflitoDto(Guid IdExecucao, WorktreePlanejada Worktree, int PullRequest,
    string HeadPublicado, string Principal, IReadOnlyList<string> Arquivos);

// Arvore: a árvore Git exata do artefato revisado. Diferencas: o que o revisor lê no lugar do Git (os dois lados e todas as
// mudanças da resolução), calculado pelo orquestrador; sem elas, a revisão não começa.
public sealed record PedidoDeRevisaoDaAtualizacaoDto(Guid IdExecucao, WorktreePlanejada Worktree, int PullRequest,
    string HeadPublicado, string Principal, string Hash, IReadOnlyList<string> Arquivos)
{
    public string? Arvore { get; init; }
    public DiferencasDaResolucaoDto? Diferencas { get; init; }
}

public sealed record ResultadoDaRodadaDto(bool Iniciada, string? Falha)
{
    public static ResultadoDaRodadaDto Concluida { get; } = new(true, null);

    public static ResultadoDaRodadaDto NaoIniciada(string motivo) => new(false, motivo);

    public static ResultadoDaRodadaDto Falhou(string motivo) => new(true, motivo);
}

public sealed record RevisaoDaAtualizacaoDto(string HashRevisado, bool Aprovada)
{
    public string? Falha { get; init; }

    public static RevisaoDaAtualizacaoDto SemVeredito(string hash, string motivo) => new(hash, false) { Falha = motivo };
}

// O destino do veredito da revisão da atualização, fora das etapas do roteiro: o estado vem do roteiro e do pedido (nunca do
// agente), e só a primeira entrega vale; repetir o mesmo conteúdo é idempotente; outra entrega depois dela é recusada
// (InvalidOperationException), como no roteiro. Nada vai ao ledger das etapas.
public sealed class DestinoDoVereditoDaAtualizacao(RoteiroDaExecucaoDto roteiro, PedidoDeRevisaoDaAtualizacaoDto pedido)
{
    private readonly object gate = new();
    private VereditoInformadoDto? registrado;

    public VereditoInformadoDto? Registrado
    {
        get { lock (gate) return registrado; }
    }

    public EstadoDaRevisaoDto Estado => new(roteiro.Codigo, roteiro.NomeDoGrupo, 0, 1, pedido.Hash, [],
        $"Atualização da PR #{pedido.PullRequest} com a branch principal: revise a resolução do conflito.");

    public RegistroDeVereditoDto Entregar(VereditoInformadoDto veredito)
    {
        ArgumentNullException.ThrowIfNull(veredito);
        var itens = veredito.Itens ?? [];
        if (string.IsNullOrWhiteSpace(veredito.Resumo)) throw new ArgumentException("Informe o resumo do veredito.");
        if (ProtecaoDeSegredos.ContemSegredo(veredito.Resumo) || itens.Any(ProtecaoDeSegredos.ContemSegredo))
            throw new ArgumentException("O veredito parece conter uma credencial; reescreva sem ela.");
        if (veredito.Veredito == VereditoDeRevisao.RequerCorrecoes && itens.Count == 0)
            throw new ArgumentException("requer_correcoes precisa de ao menos um item.");
        lock (gate)
        {
            if (registrado is null)
            {
                registrado = veredito with { Itens = itens.ToArray() };
                return new(veredito.Veredito, false);
            }
            if (registrado.Veredito == veredito.Veredito && registrado.Resumo == veredito.Resumo &&
                registrado.Itens.SequenceEqual(itens))
                return new(veredito.Veredito, true);
            throw new InvalidOperationException("O veredito desta revisão já foi registrado; outra entrega não vale.");
        }
    }
}
