using Dante.Application.Agentes;
using Dante.Domain.Agentes;

namespace Dante.Application.Demandas;

// Conclusão do agente sobre um critério de aceite da demanda, na ordem dos critérios (1 = o primeiro).
public sealed record ConclusaoDoCriterioDto(int Numero, bool Atendido, string Justificativa);

// O que o agente entregou para a demanda (#406, AD-108): o texto do resultado e a conclusão contra cada critério de aceite.
// Conclusoes nula: o agente não fechou o bloco de conclusão no formato pedido (a demanda vai a AguardandoPessoa).
public sealed record EntregaDaDemandaDto(string Resultado, IReadOnlyList<ConclusaoDoCriterioDto>? Conclusoes);

// A demanda conferida e pronta para iniciar: a versão atual do agente (que será congelada), o driver e o alias do
// repositório do projeto. Alias nulo: a demanda roda sem repositório, na sessão confinada de leitura isolada.
public sealed record PreparoDaDemandaDto(Guid IdDemanda, string Codigo, string Handle, VersaoDoAgenteDto Versao,
    string? AliasDoRepositorio)
{
    public AgentKind Driver => Versao.Configuracao.Driver;
}

// Tentativa da demanda criada na fila: a execução (E…) e a demanda (D…), já em EmExecucao.
public sealed record DemandaIniciadaDto(Guid IdDemanda, string CodigoDaDemanda, Guid IdExecucao, long NumeroDaExecucao,
    string CodigoDaExecucao);

// O pedido de uma tentativa, montado só do banco: a demanda, a versão congelada na execução e o contexto congelado.
// Recusa preenchida: a tentativa não pode abrir processo (agente desativado, sem acesso ao projeto, demanda fora de
// execução); o texto é exibível.
public sealed record PedidoDaDemandaDto
{
    public string? Recusa { get; init; }
    public Guid IdDemanda { get; init; }
    public string CodigoDaDemanda { get; init; } = "";
    public string Titulo { get; init; } = "";
    public string Objetivo { get; init; } = "";
    public IReadOnlyList<string> CriteriosDeAceite { get; init; } = [];
    public string Handle { get; init; } = "";
    public VersaoDoAgenteDto? Versao { get; init; }
    // O contexto congelado da execução, serializado como no ledger (AD-11).
    public string Contexto { get; init; } = "";
    public long IdDoUsuarioNoCanal { get; init; }
    public bool SemRepositorio { get; init; }
    // Pedidos de conector com efeito já encerrados nesta tentativa (#426, AD-125), dos mais antigos para os mais novos: a etapa
    // retomada recebe o desfecho de cada um como dado não confiável.
    public IReadOnlyList<DesfechoDePedidoDeConectorDto> DesfechosDosPedidos { get; init; } = [];
}

// O desfecho de um pedido conector.executar como o agente o recebe: código, conector, ferramenta, estado final, motivo e o
// resultado (o texto do conector ou o estado lido pela conferência), já redigidos e cortados pelo gateway.
public sealed record DesfechoDePedidoDeConectorDto(string Codigo, string Conector, string Ferramenta, string Estado, string? Motivo,
    string? Resultado);

// Último resultado gravado para a demanda, com a execução que o produziu.
public sealed record ResultadoDaDemandaDto(string CodigoDaDemanda, string CodigoDaExecucao, string Resultado,
    IReadOnlyList<ConclusaoDoCriterioDto>? Conclusoes, bool TodosOsCriteriosAtendidos, DateTimeOffset RegistradoEm);
