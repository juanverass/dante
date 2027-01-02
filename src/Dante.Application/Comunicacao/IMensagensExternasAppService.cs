using Dante.Application.Execucoes;

namespace Dante.Application.Comunicacao;

// Mensagens externas com modelo aprovado, supressão e limites (#429, AD-127), sobre a ação mensagem.enviar e o gateway da AD-72.
// Recusas de entrada são ArgumentException; recusas de regra (supressão, limite, modelo inativo, canal ausente, projeto de outro
// dono) são InvalidOperationException. Nenhuma mensagem sai sem aprovação gravada, reserva e conferência no ledger.
public interface IMensagensExternasAppService
{
    // Versão nova do modelo (criado na primeira); o mesmo conteúdo de uma versão existente não cria outra. Só o dono do projeto.
    Task<CriacaoDeVersaoDoModeloDto> CriarVersaoAsync(ProprietarioDaExecucao dono, string projeto, string modelo, string canal,
        NovaVersaoDeModeloDto conteudo, CancellationToken cancellationToken = default);

    // Ativação pelo hash que o dono viu (inteiro ou prefixo de 12).
    Task<ModeloDeMensagemDto> AtivarAsync(ProprietarioDaExecucao dono, string projeto, string modelo, int numero, string hashConfirmado,
        CancellationToken cancellationToken = default);

    Task<ModeloDeMensagemDto> DesativarAsync(ProprietarioDaExecucao dono, string projeto, string modelo,
        CancellationToken cancellationToken = default);

    Task<LimiteDeEnvioDto> DefinirLimitesAsync(ProprietarioDaExecucao dono, string projeto, int maximoPorDia,
        int maximoPorDestinatarioPorDia, CancellationToken cancellationToken = default);

    // Suprimir só restringe: qualquer pessoa identificada pode pedir, e repetir não muda nada. Verdadeiro quando gravou agora.
    Task<bool> SuprimirAsync(ProprietarioDaExecucao autor, string canal, string destinatario, string? motivo,
        CancellationToken cancellationToken = default);

    // Confere supressão, limites (sem reservar), modelo ativo e campos, e pede mensagem.enviar ao gateway. Pedido de modelo aprovado
    // passa pela autorização do projeto; texto livre fica com o dono.
    Task<PedidoDeMensagemDto> SolicitarAsync(SolicitacaoDeMensagemDto solicitacao, CancellationToken cancellationToken = default);

    // Execução única de uma mensagem.enviar aprovada, pelo gateway. Nulo se o pedido não existe, é de outro dono ou é outra ação.
    Task<ExecucaoDeAcaoDto?> ExecutarAprovadaAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default);
}
