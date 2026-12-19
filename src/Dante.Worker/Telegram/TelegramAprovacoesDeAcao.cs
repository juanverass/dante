using System.Globalization;
using Dante.Application.Comum;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Worker.Execucoes;

namespace Dante.Worker.Telegram;

// Adaptador de decisão das ações protegidas (AD-72, #311, PR 2): mostra o pedido com resumo redigido, hash curto e
// botões, e encaminha aprovar/recusar à Application. Nenhuma regra de autorização vive aqui: dono, prazo, hash,
// revogação e decisão única são do IAprovacoesDeAcaoAppService. Os pedidos vêm do ledger, então /acoes os mostra de novo
// depois de um reinício, e um botão antigo continua valendo só se a Application ainda aceitar a decisão. Sem botões
// (transporte sem teclado inline), os comandos textuais equivalentes. Só existe com Orquestracao:Habilitada.
public sealed class TelegramAprovacoesDeAcao(IServiceScopeFactory escopos, ITelegramBotApi telegram,
    ILogger<TelegramAprovacoesDeAcao> logger, IdentidadesDoHost? identidades = null)
{
    public const string Desabilitado =
        "Aprovações de ação não estão habilitadas neste Worker (dependem do ledger de execuções).";
    public const string Indisponivel = "Aprovações de ação indisponíveis (banco de dados); nada foi decidido. Tente novamente.";
    internal const string Uso = "Uso: /acoes | /acoes aprovar <id> <hash> | /acoes recusar <id> [motivo] | " +
        "/acoes executar <id> | /acoes estado <id>";
    internal const int TamanhoDoIdCurto = 8;
    // Quantos pedidos recentes do dono a consulta de estado considera ao resolver um id curto.
    internal const int PedidosConsultaveis = 50;

    // Ponto único da identidade (#402, AD-106): o usuário já passou pela allowlist; aqui vira o dono canônico, com as
    // identidades de outras interfaces ligadas a ele pela configuração do host.
    private ProprietarioDaExecucao Dono(long idDoUsuario) =>
        (identidades ?? IdentidadesDoHost.Nenhuma).Resolver(LedgerChannel.Telegram, idDoUsuario);

    // /acoes: cada pedido em aberto numa mensagem própria, com os botões quando pendente.
    // /acoes aprovar|recusar <id> …: o equivalente textual dos botões.
    public async Task<string?> AtenderAsync(long chatId, long idDoUsuario, string argumentos,
        CancellationToken cancellationToken)
    {
        var partes = argumentos.Trim().Split([' ', '\t', '\n'], 3, StringSplitOptions.RemoveEmptyEntries);
        if (partes.Length == 0) return await ListarAsync(chatId, idDoUsuario, cancellationToken);
        var acao = partes[0].ToLowerInvariant();
        // Execução explícita de um pedido já aprovado e consulta do estado (#352): um id, nada mais.
        if (acao is "executar" or "estado")
            return partes.Length == 2 ? await (acao == "executar" ? ExecutarAprovadaAsync(idDoUsuario, partes[1], cancellationToken)
                : EstadoAsync(idDoUsuario, partes[1], cancellationToken)) : Uso;
        if (acao is not ("aprovar" or "recusar") || partes.Length < 2 || (acao == "aprovar" && partes.Length < 3))
            return Uso;
        var resto = partes.Length > 2 ? partes[2].Trim() : null;
        return await ExecutarAsync(async servicos =>
        {
            var aprovacoes = servicos.GetRequiredService<IAprovacoesDeAcaoAppService>();
            if (await ResolverIdAsync(aprovacoes, idDoUsuario, partes[1], cancellationToken) is not { } id)
                return $"Pedido {partes[1]} não encontrado entre os seus em aberto. Veja /acoes.";
            var decisao = acao == "aprovar"
                ? await aprovacoes.AprovarAsync(Dono(idDoUsuario), id, resto!.Split([' ', '\t', '\n'])[0], cancellationToken)
                : await aprovacoes.RecusarAsync(Dono(idDoUsuario), id, string.IsNullOrWhiteSpace(resto) ? null : resto,
                    cancellationToken);
            return await DecisaoEExecucaoAsync(servicos, idDoUsuario, decisao, cancellationToken);
        });
    }

    // Botão: o callback leva o pedido e o hash que esta mensagem mostrou; a Application confere o resto.
    internal Task<string> DecidirAsync(long idDoUsuario, TelegramAcaoCallback botao, CancellationToken cancellationToken) =>
        ExecutarAsync(async servicos =>
        {
            var aprovacoes = servicos.GetRequiredService<IAprovacoesDeAcaoAppService>();
            var decisao = botao.Aprovar
                ? await aprovacoes.AprovarAsync(Dono(idDoUsuario), botao.Id, botao.Hash, cancellationToken)
                : await aprovacoes.RecusarAsync(Dono(idDoUsuario), botao.Id, null, cancellationToken);
            return await DecisaoEExecucaoAsync(servicos, idDoUsuario, decisao, cancellationToken);
        });

    // Depois de uma aprovação, o consumidor confiável a executa (#311, PR 3; #352): a entrega do artefato ou a mutação
    // de código aprovada. Só a aprovação que esta mesma decisão gravou; decisão repetida (JaDecidida) não executa nada.
    // A Application confere de novo a aprovação, o prazo e o payload, e o CAS do gateway garante uma execução.
    private async Task<string> DecisaoEExecucaoAsync(IServiceProvider servicos, long idDoUsuario,
        DecisaoDeAcaoDto decisao, CancellationToken cancellationToken)
    {
        var texto = Decisao(decisao);
        if (decisao.Desfecho != DesfechoDaDecisaoDeAcao.Aprovada || decisao.Aprovacao is not { } aprovada ||
            servicos.GetService<IConsumidorDeAcoesAprovadas>() is not { } consumidor)
            return texto;
        return await consumidor.ExecutarAsync(Dono(idDoUsuario), aprovada.Id, cancellationToken) is { } execucao
            ? texto + "\n" + Execucao(execucao)
            : texto;
    }

    // /acoes executar <id> (#352): executa um pedido seu já aprovado e ainda não executado, por exemplo depois de um
    // reinício entre a aprovação e a execução. O id curto só localiza entre os seus em aberto, e precisa ser único.
    // Pendente não executa (falta a aprovação do hash); executado, falho ou incerto não se repete.
    private Task<string> ExecutarAprovadaAsync(long idDoUsuario, string texto, CancellationToken cancellationToken) =>
        ExecutarAsync(async servicos =>
        {
            var aprovacoes = servicos.GetRequiredService<IAprovacoesDeAcaoAppService>();
            if (await ResolverIdAsync(aprovacoes, idDoUsuario, texto, cancellationToken) is not { } id)
                return $"Pedido {texto} não encontrado entre os seus em aberto. Veja /acoes ou /acoes estado {texto}.";
            if (servicos.GetService<IConsumidorDeAcoesAprovadas>() is not { } consumidor) return Desabilitado;
            return await consumidor.ExecutarAsync(Dono(idDoUsuario), id, cancellationToken) is { } execucao
                ? Execucao(execucao)
                : $"Pedido {texto} sem executor neste Worker; nada foi feito.";
        });

    // /acoes estado <id> (#352): o estado gravado no ledger, em qualquer fase, com motivo e resultado (o estado observado
    // de uma ação incerta). Só lê: nada é executado, repetido ou decidido.
    private Task<string> EstadoAsync(long idDoUsuario, string texto, CancellationToken cancellationToken) =>
        ExecutarAsync(async servicos =>
        {
            var aprovacoes = servicos.GetRequiredService<IAprovacoesDeAcaoAppService>();
            var recentes = await aprovacoes.ListarRecentesAsync(Dono(idDoUsuario), PedidosConsultaveis, cancellationToken);
            var candidatos = Guid.TryParse(texto, out var completo)
                ? recentes.Where(a => a.Id == completo).ToArray()
                : texto.Length < TamanhoDoIdCurto ? []
                : recentes.Where(a => a.Id.ToString("N", CultureInfo.InvariantCulture)
                    .StartsWith(texto.ToLowerInvariant(), StringComparison.Ordinal)).ToArray();
            if (candidatos.Length == 0 && Guid.TryParse(texto, out completo) &&
                await aprovacoes.ObterAsync(Dono(idDoUsuario), completo, cancellationToken) is { } antigo)
                candidatos = [antigo];
            return candidatos.Length == 1 ? Estado(candidatos[0]) : $"Pedido {texto} não encontrado entre os seus.";
        });

    // O pedido como o ledger o tem: estado, motivo e resultado já redigidos pela Application.
    internal static string Estado(AprovacaoDeAcaoDto a)
    {
        var linhas = new List<string>
        {
            $"🔐 Ação {IdCurto(a.Id)}: {a.Descricao}",
            $"Ação: {a.Acao}{(a.Alvo is null ? "" : $" em {a.Alvo}")}" +
            (a.CodigoDaExecucao is null ? "" : $", execução {a.CodigoDaExecucao}") + $"; hash {a.HashCurto}",
            "Estado: " + a.Estado switch
            {
                EstadoDaAprovacaoDeAcao.Pendente => $"pendente, aguardando sua decisão até {Momento(a.ExpiraEm)}",
                EstadoDaAprovacaoDeAcao.Aprovada => $"aprovada, aguardando execução até {Momento(a.ExpiraEm)} " +
                    $"(/acoes executar {IdCurto(a.Id)})",
                EstadoDaAprovacaoDeAcao.EmExecucao => "em execução",
                EstadoDaAprovacaoDeAcao.Executada => "executada",
                EstadoDaAprovacaoDeAcao.Falhou => "sem efeito",
                EstadoDaAprovacaoDeAcao.Incerto => "incerta: o efeito não é conhecido e a ação não será repetida",
                EstadoDaAprovacaoDeAcao.Recusada => "recusada",
                EstadoDaAprovacaoDeAcao.Expirada => "expirada sem executar",
                _ => "cancelada sem executar"
            }
        };
        if (a.Motivo is { } motivo) linhas.Add($"Motivo: {motivo}");
        if (a.Resultado is { } resultado)
            linhas.Add((a.Estado == EstadoDaAprovacaoDeAcao.Incerto ? "Estado observado: " : "Resultado: ") + resultado);
        return string.Join('\n', linhas);
    }

    // O desfecho de uma execução, como o ledger o registrou (motivo e resultado já redigidos pela Application).
    internal static string Execucao(ExecucaoDeAcaoDto? execucao)
    {
        var a = execucao?.Aprovacao;
        var id = a is null ? "" : IdCurto(a.Id);
        return execucao?.Resultado switch
        {
            ResultadoDaExecucaoDeAcao.Executada => $"✅ Ação {id} executada: {a?.Resultado}",
            ResultadoDaExecucaoDeAcao.Falhou => $"❌ Ação {id} não teve efeito: {a?.Motivo} Peça de novo se ainda quiser.",
            ResultadoDaExecucaoDeAcao.Incerta => $"⚠️ Ação {id} ficou incerta e não será repetida: {a?.Motivo} " +
                $"Estado observado: {a?.Resultado ?? "não disponível"}. Confira antes de qualquer outra ação.",
            ResultadoDaExecucaoDeAcao.PayloadAlterado => $"🚫 Ação {id} não executada: o conteúdo ou os fatos mudaram " +
                "depois da aprovação (outro hash). Nada foi feito; peça de novo.",
            ResultadoDaExecucaoDeAcao.Revogada => $"🚫 Ação {id} cancelada sem executar: {a?.Motivo}",
            ResultadoDaExecucaoDeAcao.Expirada => $"⌛ Ação {id} expirou antes de executar; nada foi feito.",
            ResultadoDaExecucaoDeAcao.JaIniciada => "Esta ação já foi iniciada por outra solicitação; nada foi repetido.",
            ResultadoDaExecucaoDeAcao.NaoAutorizada => $"A ação {id} não está aprovada para execução " +
                $"({a?.Estado.ToString() ?? "desconhecida"}); nada foi feito.",
            ResultadoDaExecucaoDeAcao.SemExecutor => "Esta ação ainda não tem executor neste Worker; nada foi feito.",
            _ => "Pedido não encontrado."
        };
    }

    // Aviso ao dono de um pedido encerrado pela manutenção (expirado ou incerto depois de reinício).
    public async Task AvisarAsync(AprovacaoDeAcaoDto aprovacao, CancellationToken cancellationToken)
    {
        if (aprovacao.CanalDoDono != LedgerChannel.Telegram) return;
        var texto = aprovacao.Estado switch
        {
            EstadoDaAprovacaoDeAcao.Expirada =>
                $"⌛ O pedido de ação {IdCurto(aprovacao.Id)} expirou sem ser executado: {aprovacao.Descricao}. " +
                "Nada foi feito; peça de novo se ainda quiser.",
            EstadoDaAprovacaoDeAcao.Incerto =>
                $"⚠️ A ação {IdCurto(aprovacao.Id)} ({aprovacao.Descricao}) foi interrompida por um reinício: o efeito não " +
                "é conhecido e ela não será repetida." +
                (aprovacao.Resultado is { } estado ? $" Estado observado: {estado}" : "") +
                " Confira o estado real antes de pedir de novo.",
            _ => null
        };
        if (texto is null) return;
        try
        {
            await telegram.SendMessageAsync(aprovacao.IdDoDono, texto, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Falha ao avisar sobre a ação {Aprovacao} ({ErrorType}).", IdCurto(aprovacao.Id),
                exception.GetType().Name);
        }
    }

    private async Task<string?> ListarAsync(long chatId, long idDoUsuario, CancellationToken cancellationToken)
    {
        IReadOnlyList<AprovacaoDeAcaoDto> lista;
        try
        {
            await using var escopo = escopos.CreateAsyncScope();
            lista = await escopo.ServiceProvider.GetRequiredService<IAprovacoesDeAcaoAppService>()
                .ListarEmAbertoAsync(Dono(idDoUsuario), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Consulta de aprovações de ação falhou ({ErrorType}).", exception.GetType().Name);
            return Indisponivel;
        }
        if (lista.Count == 0) return "Nenhum pedido de ação aguardando você.";
        foreach (var aprovacao in lista)
        {
            var pendente = aprovacao.Estado == EstadoDaAprovacaoDeAcao.Pendente;
            if (pendente && telegram.SupportsInlineKeyboards)
                await telegram.SendApprovalAsync(chatId, Texto(aprovacao), Teclado(aprovacao), cancellationToken);
            else
                await telegram.SendMessageAsync(chatId, Texto(aprovacao) + (pendente ? "\n" + Comandos(aprovacao) : ""),
                    cancellationToken);
        }
        return null;
    }

    // Resumo redigido: ação, alvo, execução, solicitante, parâmetros (já redigidos e cortados pela Application), hash
    // curto e prazo. O payload bruto nunca chega aqui.
    internal static string Texto(AprovacaoDeAcaoDto a)
    {
        var linhas = new List<string>
        {
            $"🔐 Ação {IdCurto(a.Id)}: {a.Descricao}",
            $"Ação: {a.Acao} ({Risco(a.Risco)}){(a.Alvo is null ? "" : $" em {a.Alvo}")}" +
            (a.CodigoDaExecucao is null ? "" : $", execução {a.CodigoDaExecucao}"),
            $"Pedida por: {a.Solicitante}"
        };
        linhas.AddRange(a.Parametros.Select(p => $"• {p.Nome}: {p.Valor}"));
        linhas.Add($"Hash: {a.HashCurto}");
        linhas.Add(a.Estado == EstadoDaAprovacaoDeAcao.Pendente
            ? $"Aguardando sua decisão até {Momento(a.ExpiraEm)}. Aprovar autoriza uma execução deste conteúdo exato."
            : $"Aprovada; aguardando execução até {Momento(a.ExpiraEm)}: /acoes executar {IdCurto(a.Id)}");
        return string.Join('\n', linhas);
    }

    internal static TelegramInlineKeyboard Teclado(AprovacaoDeAcaoDto a) => new(
    [
        [new TelegramInlineButton($"Aprovar {a.HashCurto}", TelegramAcaoCallback.Aprovacao(a.Id, a.HashCurto))],
        [new TelegramInlineButton("Recusar", TelegramAcaoCallback.Recusa(a.Id))]
    ]);

    private static string Comandos(AprovacaoDeAcaoDto a) =>
        $"/acoes aprovar {IdCurto(a.Id)} {a.HashCurto}\n/acoes recusar {IdCurto(a.Id)} [motivo]";

    internal static string Decisao(DecisaoDeAcaoDto decisao)
    {
        var id = decisao.Aprovacao is { } a ? IdCurto(a.Id) : "";
        return decisao.Desfecho switch
        {
            DesfechoDaDecisaoDeAcao.Aprovada => $"✅ Ação {id} aprovada (hash {decisao.Aprovacao!.HashCurto}): uma " +
                "execução deste conteúdo exato.",
            DesfechoDaDecisaoDeAcao.Recusada => $"❌ Ação {id} recusada; nada será executado.",
            DesfechoDaDecisaoDeAcao.Expirada => $"⌛ O pedido {id} expirou antes da decisão; nada foi autorizado.",
            DesfechoDaDecisaoDeAcao.Cancelada => $"🚫 O pedido {id} foi cancelado: {decisao.Aprovacao!.Motivo}",
            DesfechoDaDecisaoDeAcao.JaDecidida => "Este pedido já foi decidido ou encerrado; a decisão não muda.",
            _ => "Pedido não encontrado."
        };
    }

    internal static string IdCurto(Guid id) => id.ToString("N", CultureInfo.InvariantCulture)[..TamanhoDoIdCurto];

    // O id curto só localiza o pedido entre os em aberto do próprio usuário; quem confere o dono é a Application.
    private async Task<Guid?> ResolverIdAsync(IAprovacoesDeAcaoAppService aprovacoes, long idDoUsuario, string texto,
        CancellationToken cancellationToken)
    {
        if (Guid.TryParse(texto, out var completo)) return completo;
        if (texto.Length < TamanhoDoIdCurto) return null;
        var candidatos = (await aprovacoes.ListarEmAbertoAsync(Dono(idDoUsuario), cancellationToken))
            .Where(a => a.Id.ToString("N", CultureInfo.InvariantCulture)
                .StartsWith(texto.ToLowerInvariant(), StringComparison.Ordinal)).ToArray();
        return candidatos.Length == 1 ? candidatos[0].Id : null;
    }

    private async Task<string> ExecutarAsync(Func<IServiceProvider, Task<string>> acao)
    {
        try
        {
            await using var escopo = escopos.CreateAsyncScope();
            return await acao(escopo.ServiceProvider);
        }
        catch (ConflitoDeConcorrenciaException)
        {
            return "Este pedido já foi decidido ou encerrado; a decisão não muda.";
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // Recusas do domínio (hash diferente do exibido, por exemplo) já vêm em texto para a pessoa.
            return exception.Message;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Decisão de ação protegida falhou ({ErrorType}).", exception.GetType().Name);
            return Indisponivel;
        }
    }

    private static string Risco(ClasseDeRisco risco) => risco switch
    {
        ClasseDeRisco.Leitura => "leitura",
        ClasseDeRisco.EscritaInterna => "escrita local",
        _ => "efeito externo"
    };

    private static string Momento(DateTimeOffset quando) =>
        quando.ToUniversalTime().ToString("dd/MM HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
