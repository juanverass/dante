using Dante.Application.Agentes;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Application.Grupos;

namespace Dante.WebApi.ConsultasWeb;

// Do DTO da Application para o contrato da web (#515, AD-137): só adapta a forma. Cada campo daqui é copiado de propósito; um
// campo novo da Application não aparece na web sem entrar no contrato. Os textos livres do ledger (objetivo, erro, motivo, título,
// critérios, descrição, alvo, solicitante, parâmetros e resultado de ação) não são lidos aqui: de erro, só o indicador.
internal static class ConsultasWebExibidas
{
    public static ProjetoWebDto Projeto(ProjetoOperacionalDto p) => new(p.Id, p.Chave, p.Nome,
        Enumeracao<EstadoDoProjetoWeb>(p.Estado), [.. p.AliasesDeRepositorio], [.. p.Grupos], [.. p.Agentes], p.CriadoEm,
        p.AtualizadoEm);

    // Os campos que a CLI lista (supervisão "grupos"); as responsabilidades dos participantes ficam de fora.
    public static EquipeWebDto Equipe(GrupoDeAgentesDto g) => new(g.Nome, g.Descricao, Enumeracao<EstadoDoCadastroWeb>(g.Estado),
        g.NumeroDaVersaoAtual, g.NumeroDaVersaoAtiva, g.VersaoAtual?.HashDaConfiguracao,
        g.VersaoAtual?.Participantes.Select(p => new ParticipanteWebDto(p.Papel, p.Handle, p.PodeEscrever)).ToArray() ?? [],
        g.VersaoAtual?.Configuracao?.Politica.RepositoriosPermitidos?.ToArray() ?? []);

    // Os campos que a CLI lista (supervisão "agentes"); instruções, descrição e concessões ficam de fora.
    public static AgenteWebDto Agente(AgenteDto a)
    {
        var configuracao = a.VersaoAtual?.Configuracao;
        return new(a.Handle, a.Nome, Enumeracao<EstadoDoCadastroWeb>(a.Estado), a.NumeroDaVersaoAtual, a.VersaoAtual?.HashDaConfiguracao,
            configuracao is null ? null : Enumeracao<DriverWeb>(configuracao.Driver), configuracao?.Modelo, configuracao?.PodeEscrever,
            configuracao?.Capacidades.Select(c => Enumeracao<CapacidadeWeb>(c)).ToArray() ?? []);
    }

    // Título, objetivo, critérios, referência da origem e motivo vêm de quem criou a demanda (inclusive rotina, evento ou conversa
    // com agente): ficam de fora. Dos critérios, só quantos são.
    public static DemandaWebDto Demanda(DemandaDto d) => new(d.Id, d.Codigo, d.Numero, d.ChaveDoProjeto,
        Enumeracao<EstadoDaDemandaWeb>(d.Estado), Enumeracao<PrioridadeWeb>(d.Prioridade), Enumeracao<OrigemDaDemandaWeb>(d.Origem),
        Enumeracao<DestinatarioWeb>(d.TipoDeDestinatario), d.Destinatario, d.CriteriosDeAceite.Count, d.Prazo, [.. d.Dependencias],
        d.CriadaEm, d.AtualizadaEm);

    public static ExecucaoWebDto Execucao(ResumoDaExecucaoDto e, IssueDaEsteiraExibida? esteira) => new(e.Codigo, e.Numero,
        Enumeracao<TipoDeExecucaoWeb>(e.Tipo), Enumeracao<EstadoDaExecucaoWeb>(e.Estado), e.Terminal, e.Agente, e.EtapaAtual,
        e.TotalDeEtapas, e.EstadoDaEtapaAtual is { } etapa ? Enumeracao<EstadoDaEtapaWeb>(etapa) : null, e.Tentativa,
        e.Espera is { } espera ? Enumeracao<EsperaWeb>(espera) : null, e.CancelamentoSolicitado, esteira?.Projeto, esteira?.Issue,
        esteira?.PullRequest, e.CriadaEm, e.EncerradaEm);

    // Objetivo, motivo, erro e motivo do cancelamento saem do contrato (#515): do erro, só se existe.
    public static DetalheDaExecucaoWebDto Detalhe(DetalheDaExecucaoDto d, IssueDaEsteiraExibida? esteira) => new(
        Execucao(d.Resumo, esteira), d.ModoDoContexto, d.AliasDoContexto, [.. d.AliasesVinculados], d.Erro is not null, d.IniciadaEm,
        d.CancelamentoSolicitadoEm, d.Etapas.Select(Etapa).ToArray());

    private static EtapaWebDto Etapa(EtapaExibidaDto e) => new(e.Numero, Enumeracao<TipoDeEtapaWeb>(e.Tipo),
        Enumeracao<EstadoDaEtapaWeb>(e.Estado), e.Escrita, e.Tentativa, e.Agente is { } agente ? Enumeracao<DriverWeb>(agente) : null,
        e.Sessao, e.CodigoDeSaida, e.Erro is not null, e.IniciadaEm, e.EncerradaEm);

    public static AprovacaoPendenteWebDto Acao(AprovacaoDeAcaoDto a) => new(TipoDeAprovacaoWeb.Acao, a.Id, a.CodigoDaExecucao, a.Acao,
        Enumeracao<RiscoWeb>(a.Risco), null, a.Hash, a.CriadaEm, a.ExpiraEm);

    public static AprovacaoPendenteWebDto Resultado(string codigoDaExecucao, PedidoDeAprovacaoDto p) => new(TipoDeAprovacaoWeb.Resultado,
        p.Id, codigoDaExecucao, null, null, p.Rodada, p.HashDoArtefato, p.CriadoEm, null);

    // Pelo nome: a enumeração da web tem exatamente os nomes da origem (os testes conferem). Um valor sem nome na web é falha
    // interna, nunca um número exposto.
    internal static T Enumeracao<T>(Enum valor) where T : struct, Enum =>
        Enum.TryParse<T>(valor.ToString(), ignoreCase: false, out var convertido) && Enum.IsDefined(convertido) &&
        convertido.ToString() == valor.ToString()
            ? convertido
            : throw new InvalidOperationException($"Valor sem correspondente no contrato da web: {typeof(T).Name}.");
}
