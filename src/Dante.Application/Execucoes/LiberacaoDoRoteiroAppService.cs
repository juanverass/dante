using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Liberação do trabalho inicial de um roteiro que aguarda o claim (AD-94): só com o claim executado no gateway, para a mesma
// execução, dono, repositório e Issue. A liberação e o evento são atômicos, e repetir com o mesmo claim não libera duas vezes.
public interface ILiberacaoDoRoteiroAppService
{
    // Nulo quando liberado (agora ou antes, por este claim); senão, o motivo da recusa.
    Task<string?> LiberarAsync(ProprietarioDaExecucao dono, string codigo, Guid idDoClaim,
        CancellationToken cancellationToken = default);
}

// Chave do trabalho inicial de um roteiro que aguarda claim: dono, repositório, Issue e o identificador do pedido.
public static class ChaveDoRoteiroComClaim
{
    public static string Prefixo(ProprietarioDaExecucao dono, string alias, int issue) =>
        FormattableString.Invariant($"{dono.Autor}:{alias}:{issue}:");

    public static string De(ProprietarioDaExecucao dono, string alias, int issue, Guid pedido) =>
        Prefixo(dono, alias, issue) + pedido.ToString("N");

    // Cada vez da Issue sob a mesma autorização tem a própria chave; a primeira é a de sempre.
    public static string De(ProprietarioDaExecucao dono, string alias, int issue, Guid pedido, int tentativa) =>
        De(dono, alias, issue, tentativa == 1 ? pedido
            : new Guid(SHA256.HashData([.. pedido.ToByteArray(), .. BitConverter.GetBytes(tentativa)]).AsSpan(0, 16)));
}

public sealed class LiberacaoDoRoteiroAppService(
    IRoteirosAppService roteiros,
    IAprovacaoDeAcaoRepository aprovacoes,
    IFilaDeTrabalho fila,
    IExecucaoRepository execucoes,
    IEventoDeOrquestracaoRepository eventos,
    IUnitOfWorkDaOrquestracao unidade) : ILiberacaoDoRoteiroAppService
{
    public async Task<string?> LiberarAsync(ProprietarioDaExecucao dono, string codigo, Guid idDoClaim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var roteiro = await roteiros.ObterDoProprietarioAsync(dono, codigo, cancellationToken);
        if (roteiro is null) return "Execução não encontrada.";
        var claim = await aprovacoes.ObterPorIdAsync(idDoClaim, cancellationToken);
        if (claim is null || claim.IdExecucao != roteiro.IdExecucao || !dono.EDono(claim.CanalDoDono, claim.IdDoDono) ||
            claim.Acao != CatalogoDeAcoes.ReivindicarIssue.Nome || claim.Estado != EstadoDaAprovacaoDeAcao.Executada ||
            claim.Alvo != roteiro.AliasDoRepositorio ||
            !int.TryParse(PayloadDaAcao.Parametro(claim.Payload, "issue"), NumberStyles.None, CultureInfo.InvariantCulture, out var issue))
            return "Informe o ID do claim executado deste roteiro.";

        var dados = JsonSerializer.Serialize(new { aprovacao = idDoClaim, autor = dono.Autor, issue });
        var liberado = false;
        await fila.ExecutarEmTransacaoAsync(async token =>
        {
            var trabalhos = await fila.TravarAtivosDaExecucaoAsync(roteiro.IdExecucao, token);
            var execucao = await execucoes.ObterParaAtualizarAsync(roteiro.IdExecucao, token);
            if (execucao is null) return;
            if ((await eventos.ListarDaExecucaoAsync(execucao.Id, token)).Any(e =>
                    e.Tipo == TipoDeEventoDeOrquestracao.RoteiroLiberadoAposClaim && Claim(e.Dados) == idDoClaim))
            {
                liberado = true;
                return;
            }
            if (execucao.Terminal) return;
            // A chave foi gravada com a identidade que criou o roteiro; com identidades ligadas (#402), a liberação pode vir
            // de outra interface do mesmo dono, então o prefixo é o do dono gravado na execução.
            var criador = new ProprietarioDaExecucao(execucao.Canal, execucao.IdDoUsuarioNoCanal);
            var inicial = trabalhos.SingleOrDefault(t => t.DisponivelEm == DateTimeOffset.MaxValue &&
                t.ChaveDeDeduplicacao.StartsWith(ChaveDoRoteiroComClaim.Prefixo(criador, claim.Alvo!, issue), StringComparison.Ordinal));
            if (inicial is null || !await fila.LiberarAguardandoClaimAsync(inicial.Id, token)) return;
            await eventos.AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao,
                TipoDeEventoDeOrquestracao.RoteiroLiberadoAposClaim, dados, fila.Agora), token);
            await unidade.SalvarAlteracoesAsync(token);
            liberado = true;
        }, cancellationToken);
        return liberado ? null : "Roteiro já liberado, cancelado ou vinculado a outra Issue.";
    }

    private static Guid? Claim(string? dados)
    {
        if (dados is null) return null;
        using var documento = JsonDocument.Parse(dados);
        return documento.RootElement.TryGetProperty("aprovacao", out var valor) && valor.TryGetGuid(out var id) ? id : null;
    }
}
