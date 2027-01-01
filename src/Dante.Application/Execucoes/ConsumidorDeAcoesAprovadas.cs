using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// Consumidor confiável das ações aprovadas (#352, AD-72/AD-82). Uma aprovação só é executada aqui, por pedido explícito
// do dono da raiz: logo depois de ele aprovar o hash, ou por um comando dele de executar um pedido já aprovado (por
// exemplo, depois de um reinício entre a aprovação e a execução). Nunca por leitura de comentário, listagem, consulta ou
// tarefa de manutenção, e nunca por agente.
//
// Não há regra de autorização nova: o consumidor só escolhe quem executa pela ação gravada (a entrega do artefato, uma
// mutação de código ou a chamada de conector, #426), e cada um remonta o payload com os fatos de agora e executa pelo
// gateway, que confere dono, estado Aprovada, prazo e hash e grava o início sob o xmin da linha antes do efeito (CAS: de
// duas tentativas, só uma executa).
// Executada, Falhou e Incerto são terminais; repetir o comando não repete o efeito.
public interface IConsumidorDeAcoesAprovadas
{
    // Nulo se o pedido não existe, é de outro dono ou a ação não tem consumidor.
    Task<ExecucaoDeAcaoDto?> ExecutarAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default);
}

public sealed class ConsumidorDeAcoesAprovadas(
    IAprovacaoDeAcaoRepository aprovacoes,
    Func<IEntregaDoArtefatoAppService?> entregas,
    Func<IMutacoesDeCodigoAppService?> mutacoes,
    // A chamada de conector aprovada (#426, AD-125).
    Func<Dante.Application.Conectores.IExecucaoDeConectoresAppService?>? conectores = null) : IConsumidorDeAcoesAprovadas
{
    public async Task<ExecucaoDeAcaoDto?> ExecutarAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var aprovacao = await aprovacoes.ObterPorIdAsync(idAprovacao, cancellationToken);
        // De outro dono é indistinguível de inexistente.
        if (aprovacao is null || !dono.EDono(aprovacao.CanalDoDono, aprovacao.IdDoDono)) return null;
        var acao = CatalogoDeAcoes.Obter(aprovacao.Acao);
        if (ReferenceEquals(acao, CatalogoDeAcoes.EntregarArtefatoDoRoteiro))
            return entregas() is { } entrega
                ? await entrega.ExecutarAprovadaAsync(dono, aprovacao.Id, cancellationToken)
                : null;
        if (ReferenceEquals(acao, CatalogoDeAcoes.ExecutarConector))
            return conectores?.Invoke() is { } conector
                ? await conector.ExecutarAprovadaAsync(dono, aprovacao.Id, cancellationToken)
                : null;
        if (acao is not null && CatalogoDeAcoes.SemConsumidor.Contains(acao)) return new ExecucaoDeAcaoDto(ResultadoDaExecucaoDeAcao.SemExecutor, null);
        if (acao is not null && CatalogoDeAcoes.DoProvedorDeCodigo.Contains(acao))
            return mutacoes() is { } codigo
                ? await codigo.ExecutarAprovadaAsync(dono, aprovacao.Id, cancellationToken)
                : null;
        return null;
    }
}
