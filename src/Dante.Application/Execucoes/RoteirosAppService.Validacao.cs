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
            if (etapa.Estado != EstadoDaEtapa.EmExecucao || etapa.Passo is not (TipoDePassoDoRoteiro.Implementar or TipoDePassoDoRoteiro.Corrigir))
                throw new InvalidOperationException("Só um passo de escrita em execução tem o artefato validado.");
            await eventos.AdicionarAsync(EventoDeOrquestracao.DaExecucao(execucao, TipoDeEventoDeOrquestracao.ArtefatoValidado,
                Json(new()
                {
                    ["artefato"] = resultado.HashDoArtefato,
                    ["situacao"] = resultado.Situacao.ToString(),
                    ["etapa"] = resultado.Etapa,
                    ["tentativa"] = Numero(tentativa),
                    ["configuracao"] = resultado.HashDaConfiguracao,
                    ["segundos"] = Numero((int)resultado.Duracao.TotalSeconds)
                }), fila.Agora, etapa), token);
            await unidade.SalvarAlteracoesAsync(token);
        }, null, cancellationToken: cancellationToken);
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
