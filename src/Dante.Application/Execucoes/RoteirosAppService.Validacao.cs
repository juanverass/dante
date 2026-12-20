using System.Globalization;
using System.Text.Json;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Application.Execucoes;

public sealed partial class RoteirosAppService
{
    public Task RegistrarValidacaoAsync(PosseDoTrabalho posse, Guid idEtapa, ResultadoDaValidacaoDto resultado, int tentativa,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resultado);
        if (!HashValido(resultado.HashDoArtefato)) throw new ArgumentException("Hash do artefato inválido.", nameof(resultado));
        return fila.GravarComPosseAsync(posse, async token =>
        {
            var etapa = await etapas.ObterPorIdAsync(idEtapa, token) ??
                throw new InvalidOperationException("Etapa não registrada no ledger.");
            var execucao = await execucoes.ObterPorIdAsync(etapa.IdExecucao, token) ??
                throw new InvalidOperationException("Execução não registrada no ledger.");
            // Escrita em execução, ou a revisão que ainda vai começar e precisa do resultado (#469, AD-148).
            if (!(etapa.Estado == EstadoDaEtapa.EmExecucao && etapa.Passo is TipoDePassoDoRoteiro.Implementar or TipoDePassoDoRoteiro.Corrigir) &&
                !(etapa.Passo == TipoDePassoDoRoteiro.Revisar && !etapa.Terminal))
                throw new InvalidOperationException("Só um passo de escrita em execução ou uma revisão por começar tem o artefato validado.");
            await eventos.AdicionarAsync(ArtefatoValidado(execucao, etapa, resultado, tentativa), token);
            await unidade.SalvarAlteracoesAsync(token);
        }, null, cancellationToken: cancellationToken);
    }

    private EventoDeOrquestracao ArtefatoValidado(Execucao execucao, EtapaDaExecucao? etapa, ResultadoDaValidacaoDto resultado, int tentativa) =>
        EventoDeOrquestracao.DaExecucao(execucao, TipoDeEventoDeOrquestracao.ArtefatoValidado, Json(new()
        {
            ["artefato"] = resultado.HashDoArtefato,
            ["situacao"] = resultado.Situacao.ToString(),
            ["etapa"] = resultado.Etapa,
            ["tentativa"] = Numero(tentativa),
            ["configuracao"] = resultado.HashDaConfiguracao,
            ["segundos"] = Numero((int)resultado.Duracao.TotalSeconds)
        }), fila.Agora, etapa);

    // 1, 2, 4… até 60 minutos: a causa é do host, e um ambiente que volta é notado logo sem martelar um que não volta.
    public static TimeSpan EsperaDaValidacao(int tentativas) =>
        TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Clamp(tentativas - 1, 0, 6))));

    public async Task<EsperaDaValidacaoDto> ObterEsperaDaValidacaoAsync(Guid idExecucao, string hashDoArtefato,
        CancellationToken cancellationToken = default)
    {
        var tentativas = 0;
        DateTimeOffset? ultima = null;
        foreach (var evento in (await eventos.ListarDaExecucaoAsync(idExecucao, cancellationToken))
                     .Where(e => e is { Tipo: TipoDeEventoDeOrquestracao.ArtefatoValidado, Dados: not null }))
        {
            var dados = JsonSerializer.Deserialize<Dictionary<string, string?>>(evento.Dados!)!;
            if (dados.GetValueOrDefault("artefato") != hashDoArtefato) continue;
            if (dados.GetValueOrDefault("situacao") == nameof(SituacaoDaValidacao.Indisponivel)) (tentativas, ultima) = (tentativas + 1, evento.OcorridoEm);
            else (tentativas, ultima) = (0, null);
        }
        return new(tentativas, ultima + EsperaDaValidacao(tentativas));
    }

    public async Task<RevalidacaoDto?> PrepararRevalidacaoAsync(Guid idExecucao, CancellationToken cancellationToken = default)
    {
        if (await execucoes.ObterPorIdAsync(idExecucao, cancellationToken) is not { Estado: EstadoDaExecucao.AguardandoAprovacao } execucao ||
            await pedidos.ObterPendenteAsync(idExecucao, cancellationToken) is not { } pedido) return null;
        var (tentativas, proxima) = await ObterEsperaDaValidacaoAsync(idExecucao, pedido.HashDoArtefato, cancellationToken);
        if (proxima is { } quando && quando > fila.Agora) return null;
        var reserva = (await reservas.ListarDaExecucaoAsync(idExecucao, cancellationToken))
            .SingleOrDefault(r => r.Principal && r.Estado == EstadoDaReservaDeWorktree.AguardandoDecisao);
        if (reserva is null || reserva.MaquinaDoWorker != (identidade?.Host ?? Environment.MachineName))
            throw new InvalidOperationException("A worktree do resultado não está disponível neste host.");
        if (await ArtefatoAtualAsync(execucao.Id, cancellationToken) != pedido.HashDoArtefato)
            throw new InvalidOperationException("O conteúdo da worktree mudou depois da revisão; nada é validado nem aprovado.");
        return new(idExecucao, pedido.HashDoArtefato, WorktreeDaExecucaoDto.De(reserva).Planejada, tentativas + 1);
    }

    public Task RegistrarRevalidacaoAsync(RevalidacaoDto revalidacao, ResultadoDaValidacaoDto resultado,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(revalidacao);
        ArgumentNullException.ThrowIfNull(resultado);
        if (resultado.HashDoArtefato != revalidacao.HashDoArtefato) throw new ArgumentException("O resultado é de outro artefato.", nameof(resultado));
        return fila.ExecutarEmTransacaoAsync(async token =>
        {
            var execucao = await execucoes.ObterParaAtualizarAsync(revalidacao.IdExecucao, token) ??
                throw new InvalidOperationException("Execução não registrada no ledger.");
            // Decidido ou trocado enquanto a validação rodava: o resultado não interessa mais.
            if (execucao.Estado != EstadoDaExecucao.AguardandoAprovacao ||
                (await pedidos.ObterPendenteAsync(execucao.Id, token))?.HashDoArtefato != resultado.HashDoArtefato) return;
            await eventos.AdicionarAsync(ArtefatoValidado(execucao, null, resultado, revalidacao.Tentativa), token);
            await unidade.SalvarAlteracoesAsync(token);
        }, cancellationToken);
    }

    public async Task<ValidacaoRegistradaDto?> ObterValidacaoAsync(Guid idExecucao, string hashDoArtefato,
        CancellationToken cancellationToken = default)
    {
        foreach (var evento in (await eventos.ListarDaExecucaoAsync(idExecucao, cancellationToken))
                     .Where(e => e is { Tipo: TipoDeEventoDeOrquestracao.ArtefatoValidado, Dados: not null }).Reverse())
        {
            var dados = JsonSerializer.Deserialize<Dictionary<string, string?>>(evento.Dados!)!;
            if (dados.GetValueOrDefault("artefato") != hashDoArtefato ||
                !Enum.TryParse<SituacaoDaValidacao>(dados.GetValueOrDefault("situacao"), out var situacao)) continue;
            return new ValidacaoRegistradaDto(situacao, hashDoArtefato, dados.GetValueOrDefault("etapa"),
                int.Parse(dados.GetValueOrDefault("tentativa") ?? "0", CultureInfo.InvariantCulture),
                dados.GetValueOrDefault("configuracao"), evento.OcorridoEm);
        }
        return null;
    }
}
