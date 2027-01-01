using System.Text.Json.Serialization;

namespace Dante.WebApi.ConsultasWeb;

// Contrato das consultas da interface web (#515, AD-137), versionado em /api/web/v1. DTOs e enumerações próprios: nenhum tipo do
// domínio nem da Application sai pela API, e um nome novo no domínio não muda o contrato em silêncio (os testes conferem que cada
// enumeração daqui tem exatamente os nomes da origem). Sem texto livre vindo do ledger: só identificadores, enumerações, números,
// instantes e textos de cadastro do próprio dono (nome e descrição de equipe, nome de agente e de projeto). Objetivo, erro, motivo,
// título, critérios, descrição de ação e parâmetros ficam de fora; voltam só com a redação da parte B.

// Uma página de uma listagem. ProximoCursor nulo: não há mais itens depois desta página.
public sealed record PaginaWebDto<T>(IReadOnlyList<T> Itens, string? ProximoCursor);

public sealed record ProjetoWebDto(
    Guid Id,
    string Chave,
    string Nome,
    EstadoDoProjetoWeb Estado,
    IReadOnlyList<string> Repositorios,
    IReadOnlyList<string> Equipes,
    IReadOnlyList<string> Agentes,
    DateTimeOffset CriadoEm,
    DateTimeOffset AtualizadoEm);

public sealed record ParticipanteWebDto(string Papel, string Handle, bool PodeEscrever);

// HashDaConfiguracao, Participantes e Repositorios são os da versão atual; VersaoAtiva é a que as execuções novas usam.
public sealed record EquipeWebDto(
    string Nome,
    string? Descricao,
    EstadoDoCadastroWeb Estado,
    int VersaoAtual,
    int? VersaoAtiva,
    string? HashDaConfiguracao,
    IReadOnlyList<ParticipanteWebDto> Participantes,
    IReadOnlyList<string> Repositorios);

// Driver, Modelo, PodeEscrever e Capacidades são os da versão atual. Modelo nulo: o padrão do driver.
public sealed record AgenteWebDto(
    string Handle,
    string? Nome,
    EstadoDoCadastroWeb Estado,
    int Versao,
    string? HashDaConfiguracao,
    DriverWeb? Driver,
    string? Modelo,
    bool? PodeEscrever,
    IReadOnlyList<CapacidadeWeb> Capacidades);

// Destinatario: o handle do agente ou o nome da equipe. Dependencias: códigos D… das demandas de que esta depende.
public sealed record DemandaWebDto(
    Guid Id,
    string Codigo,
    long Numero,
    string Projeto,
    EstadoDaDemandaWeb Estado,
    PrioridadeWeb Prioridade,
    OrigemDaDemandaWeb Origem,
    DestinatarioWeb TipoDeDestinatario,
    string Destinatario,
    int CriteriosDeAceite,
    DateTimeOffset? Prazo,
    IReadOnlyList<string> Dependencias,
    DateTimeOffset CriadaEm,
    DateTimeOffset AtualizadaEm);

// Agente: "handle vN" do agente registrado ou o driver do job legado. Espera: a categoria do motivo de uma execução não
// terminal que não está rodando. Projeto, Issue e PullRequest: o vínculo com a esteira, quando houver.
public sealed record ExecucaoWebDto(
    string Codigo,
    long Numero,
    TipoDeExecucaoWeb Tipo,
    EstadoDaExecucaoWeb Estado,
    bool Terminal,
    string? Agente,
    int? EtapaAtual,
    int TotalDeEtapas,
    EstadoDaEtapaWeb? EstadoDaEtapaAtual,
    int? Tentativa,
    EsperaWeb? Espera,
    bool CancelamentoSolicitado,
    string? Projeto,
    int? Issue,
    int? PullRequest,
    DateTimeOffset CriadaEm,
    DateTimeOffset? EncerradaEm);

// O contexto só como modo e aliases (nunca o diretório). ComErro diz se a execução gravou um erro, sem o texto dele.
public sealed record DetalheDaExecucaoWebDto(
    ExecucaoWebDto Resumo,
    string ModoDoContexto,
    string? AliasDoContexto,
    IReadOnlyList<string> AliasesVinculados,
    bool ComErro,
    DateTimeOffset? IniciadaEm,
    DateTimeOffset? CancelamentoSolicitadoEm,
    IReadOnlyList<EtapaWebDto> Etapas);

// Sessao: o código S… da sessão de agente da etapa. ComErro diz se a etapa gravou um erro, sem o texto dele.
public sealed record EtapaWebDto(
    int Numero,
    TipoDeEtapaWeb Tipo,
    EstadoDaEtapaWeb Estado,
    bool Escrita,
    int Tentativa,
    DriverWeb? Agente,
    string? Sessao,
    int? CodigoDeSaida,
    bool ComErro,
    DateTimeOffset? IniciadaEm,
    DateTimeOffset? EncerradaEm);

// Um pedido que espera a decisão do dono. Acao: o pedido de uma ação protegida (Acao é o nome no catálogo, com o risco dele);
// Resultado: o artefato revisado de um roteiro (Rodada preenchida). Hash: o que a decisão precisará confirmar.
public sealed record AprovacaoPendenteWebDto(
    TipoDeAprovacaoWeb Tipo,
    Guid Id,
    string? Execucao,
    string? Acao,
    RiscoWeb? Risco,
    int? Rodada,
    string Hash,
    DateTimeOffset CriadaEm,
    DateTimeOffset? ExpiraEm);

[JsonConverter(typeof(JsonStringEnumConverter<EstadoDoProjetoWeb>))]
public enum EstadoDoProjetoWeb { Ativo, Arquivado }

// Estado de agente e de equipe, que têm os mesmos nomes.
[JsonConverter(typeof(JsonStringEnumConverter<EstadoDoCadastroWeb>))]
public enum EstadoDoCadastroWeb { Ativo, Desativado, Arquivado }

[JsonConverter(typeof(JsonStringEnumConverter<DriverWeb>))]
public enum DriverWeb { Codex, Claude }

[JsonConverter(typeof(JsonStringEnumConverter<CapacidadeWeb>))]
public enum CapacidadeWeb { Implementar, Revisar, Pesquisar, Planejar, Produzir, Atender }

[JsonConverter(typeof(JsonStringEnumConverter<EstadoDaDemandaWeb>))]
public enum EstadoDaDemandaWeb { Rascunho, Pronta, EmExecucao, AguardandoPessoa, Concluida, Cancelada }

[JsonConverter(typeof(JsonStringEnumConverter<PrioridadeWeb>))]
public enum PrioridadeWeb { Critica, Alta, Media, Baixa }

[JsonConverter(typeof(JsonStringEnumConverter<OrigemDaDemandaWeb>))]
public enum OrigemDaDemandaWeb { Pessoa, Rotina, Evento, Conversa }

[JsonConverter(typeof(JsonStringEnumConverter<DestinatarioWeb>))]
public enum DestinatarioWeb { Agente, Grupo }

[JsonConverter(typeof(JsonStringEnumConverter<TipoDeExecucaoWeb>))]
public enum TipoDeExecucaoWeb { Avulsa, Tarefa, Roteiro, Delegada, Coordenada }

[JsonConverter(typeof(JsonStringEnumConverter<EstadoDaExecucaoWeb>))]
public enum EstadoDaExecucaoWeb
{
    Pendente, EmExecucao, AguardandoAprovacao, AguardandoEntrada, AguardandoDelegacoes, Bloqueada, Interrompida, Concluida,
    Falhou, Cancelada
}

[JsonConverter(typeof(JsonStringEnumConverter<EstadoDaEtapaWeb>))]
public enum EstadoDaEtapaWeb
{
    Pendente, Pronta, EmExecucao, AguardandoAprovacao, AguardandoEntrada, Interrompida, Concluida, Falhou, Cancelada, Ignorada
}

[JsonConverter(typeof(JsonStringEnumConverter<TipoDeEtapaWeb>))]
public enum TipoDeEtapaWeb { ProcessoAvulso, TurnoDeAgente, AprovacaoHumana, UnidadeDoPlano }

// A categoria do motivo da espera (MotivoDaEspera da Application), nunca o texto do motivo.
[JsonConverter(typeof(JsonStringEnumConverter<EsperaWeb>))]
public enum EsperaWeb
{
    NaFila, AguardandoNovaTentativa, Interrompida, Bloqueada, AguardandoAprovacao, AguardandoEntrada, AguardandoDelegacoes
}

[JsonConverter(typeof(JsonStringEnumConverter<RiscoWeb>))]
public enum RiscoWeb { Leitura, EscritaInterna, EfeitoExterno }

[JsonConverter(typeof(JsonStringEnumConverter<TipoDeAprovacaoWeb>))]
public enum TipoDeAprovacaoWeb { Acao, Resultado }
