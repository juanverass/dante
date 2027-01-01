using Dante.Application.Execucoes;
using Dante.Domain.Comunicacao;

namespace Dante.Application.Comunicacao;

public sealed record NovaVersaoDeModeloDto(string Texto, IReadOnlyList<CampoDoModeloDeMensagem>? Campos = null,
    IReadOnlyList<string>? Links = null);

public sealed record VersaoDoModeloDeMensagemDto(int Numero, string Hash, bool TextoFixo, string Texto,
    IReadOnlyList<CampoDoModeloDeMensagem> Campos, IReadOnlyList<string> Links, DateTimeOffset CriadaEm, bool Integra);

public sealed record ModeloDeMensagemDto(string Nome, string Canal, EstadoDoModeloDeMensagem Estado, int NumeroDaVersaoAtual,
    int? NumeroDaVersaoAtiva, string? HashAtivo);

// VersaoCriada é falso quando o conteúdo já era o de uma versão do modelo: nada novo foi gravado.
public sealed record CriacaoDeVersaoDoModeloDto(ModeloDeMensagemDto Modelo, VersaoDoModeloDeMensagemDto Versao, bool VersaoCriada);

public sealed record LimiteDeEnvioDto(string Projeto, int MaximoPorDia, int MaximoPorDestinatarioPorDia, DateTimeOffset AtualizadoEm);

// Pedido de mensagem externa (#429, AD-127). Exatamente um entre Modelo (com os valores dos campos) e TextoLivre. A identidade do
// solicitante segue a do gateway: com Dono, a pessoa que deu o comando; sem Dono, o agente da etapa.
public sealed record SolicitacaoDeMensagemDto(
    Guid IdExecucao,
    Guid? IdEtapa,
    ProprietarioDaExecucao? Dono,
    string Canal,
    string Destinatario,
    string ChaveDeIdempotencia,
    string? Modelo = null,
    IReadOnlyDictionary<string, string>? Valores = null,
    string? TextoLivre = null);

// O pedido gravado no ledger e, para modelo aprovado, a resposta da autorização do projeto (nula para texto livre, que só o dono
// decide).
public sealed record PedidoDeMensagemDto(PedidoDeAcaoDto Pedido, DecisaoDeAcaoDto? Decisao);
