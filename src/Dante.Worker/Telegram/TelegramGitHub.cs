using System.Globalization;
using Dante.Application.Comum;
using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;

namespace Dante.Worker.Telegram;

// Pedido das mutações GitHub pelo dono (#352, AD-82): /github interpreta uma gramática fechada e chama o caso de uso das
// mutações, que lê os fatos no GitHub e no Git local, monta o payload e pede a aprovação ao gateway da AD-72. Nada é
// escrito no GitHub por este comando: a aprovação do hash e a execução são do /acoes. Nenhuma regra vive aqui: dono da
// execução, gates da esteira, IDs, SHAs, contenção e redação são da Application. Não há payload livre: cada operação tem
// argumentos posicionais tipados, e só a revisão e o título da PR levam texto, que viram parâmetros do payload e passam
// pela proteção de segredos. Só existe com Orquestracao:Habilitada (depende do ledger e do gateway).
public sealed class TelegramGitHub(IServiceScopeFactory escopos, ILogger<TelegramGitHub> logger,
    IdentidadesDoHost? identidades = null)
{
    public const string Desabilitado =
        "Operações no GitHub não estão habilitadas neste Worker (dependem do ledger de execuções).";
    public const string Indisponivel = "Operações no GitHub indisponíveis (banco de dados); nada foi pedido. Tente novamente.";
    internal const string Uso = "Uso: /github claim <E…> <@alias> <issue> | /github publicar <E…> <@alias> <issue> <branch> | " +
        "/github pr <E…> <@alias> <issue> <branch> [título] | /github revisao <E…> <@alias> <pr> <texto> | " +
        "/github concluir <E…> <@alias> <issue> <pr>";

    // Ponto único da identidade (#402, AD-106): o usuário já passou pela allowlist; aqui vira o dono canônico, com as
    // identidades de outras interfaces ligadas a ele pela configuração do host.
    private ProprietarioDaExecucao Dono(long idDoUsuario) =>
        (identidades ?? IdentidadesDoHost.Nenhuma).Resolver(LedgerChannel.Telegram, idDoUsuario);

    public Task<string> AtenderAsync(long idDoUsuario, string argumentos, CancellationToken cancellationToken)
    {
        var operacao = argumentos.Trim().Split([' ', '\t', '\n'], 2, StringSplitOptions.RemoveEmptyEntries);
        if (operacao.Length < 2) return Task.FromResult(Uso);
        var nome = operacao[0].ToLowerInvariant();
        // Quantos argumentos posicionais cada operação tem antes do texto livre (título ou revisão), se houver.
        var (posicionais, texto) = nome switch
        {
            "claim" => (3, TextoDaOperacao.Nenhum),
            "publicar" => (4, TextoDaOperacao.Nenhum),
            "pr" => (4, TextoDaOperacao.Opcional),
            "revisao" or "revisão" => (3, TextoDaOperacao.Obrigatorio),
            "concluir" => (4, TextoDaOperacao.Nenhum),
            _ => (0, TextoDaOperacao.Nenhum)
        };
        if (posicionais == 0) return Task.FromResult(Uso);
        var partes = operacao[1].Trim().Split([' ', '\t', '\n'], posicionais + 1, StringSplitOptions.RemoveEmptyEntries);
        var resto = partes.Length > posicionais ? partes[posicionais].Trim() : null;
        if (partes.Length < posicionais || (texto == TextoDaOperacao.Nenhum && resto is not null) ||
            (texto == TextoDaOperacao.Obrigatorio && string.IsNullOrEmpty(resto)))
            return Task.FromResult(Uso);
        var (codigo, alias) = (partes[0], partes[1]);
        if (Numero(partes[2]) is not { } numero || (posicionais == 4 && nome == "concluir" && Numero(partes[3]) is null))
            return Task.FromResult(Uso);

        return ExecutarAsync(async servicos =>
        {
            var mutacoes = servicos.GetRequiredService<IMutacoesDeCodigoAppService>();
            var dono = Dono(idDoUsuario);
            if (await mutacoes.LocalizarExecucaoAsync(dono, codigo, cancellationToken) is not { } execucao)
                return $"Execução {codigo} não encontrada. Veja /execucoes.";
            var pedido = nome switch
            {
                "claim" => await mutacoes.SolicitarReivindicacaoAsync(dono, execucao, alias, numero, cancellationToken),
                "publicar" => await mutacoes.SolicitarPublicacaoAsync(dono, execucao, alias, numero, partes[3],
                    cancellationToken),
                "pr" => await mutacoes.SolicitarPullRequestAsync(dono, execucao, alias, numero, partes[3], resto,
                    cancellationToken),
                "concluir" => await mutacoes.SolicitarEncaminhamentoParaRevisaoAsync(dono, execucao, alias, numero,
                    Numero(partes[3])!.Value, cancellationToken),
                _ => await mutacoes.SolicitarComentarioDeRevisaoAsync(dono, execucao, alias, numero, resto!,
                    cancellationToken)
            };
            return Pedido(pedido);
        });
    }

    // O pedido registrado (ou o vigente do mesmo payload) e o próximo passo, que é sempre do dono em /acoes.
    internal static string Pedido(PedidoDeAcaoDto pedido)
    {
        var a = pedido.Aprovacao;
        var id = TelegramAprovacoesDeAcao.IdCurto(a.Id);
        return a.Estado switch
        {
            EstadoDaAprovacaoDeAcao.Pendente =>
                (pedido.Novo ? "🐙 Pedido registrado" : "🐙 Este pedido já existia") + "; nada foi escrito no GitHub.\n" +
                TelegramAprovacoesDeAcao.Texto(a) + "\n" +
                $"Aprove em /acoes ou com /acoes aprovar {id} {a.HashCurto}",
            EstadoDaAprovacaoDeAcao.Aprovada =>
                $"🐙 Este pedido já foi aprovado e ainda não executou. Execute com /acoes executar {id}",
            _ => "🐙 Este pedido já existe no ledger e não é repetido.\n" + TelegramAprovacoesDeAcao.Estado(a)
        };
    }

    // Número de Issue ou PR: dígitos, com # opcional.
    private static int? Numero(string texto) =>
        int.TryParse(texto.StartsWith('#') ? texto[1..] : texto, NumberStyles.None, CultureInfo.InvariantCulture,
            out var numero) && numero > 0 ? numero : null;

    private async Task<string> ExecutarAsync(Func<IServiceProvider, Task<string>> acao)
    {
        try
        {
            await using var escopo = escopos.CreateAsyncScope();
            return await acao(escopo.ServiceProvider);
        }
        catch (ConflitoDeConcorrenciaException)
        {
            return "O pedido mudou enquanto era registrado. Consulte /acoes e tente novamente.";
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                              or FalhaNoProvedorDeCodigoException)
        {
            // Recusas da Application e falhas do provedor já vêm em texto seguro para a pessoa (sem credencial nem URL).
            return exception.Message;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Pedido de operação no GitHub falhou ({ErrorType}).", exception.GetType().Name);
            return Indisponivel;
        }
    }

    private enum TextoDaOperacao
    {
        Nenhum,
        Opcional,
        Obrigatorio
    }
}
