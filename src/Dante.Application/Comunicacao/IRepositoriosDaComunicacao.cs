using Dante.Application.Comum;
using Dante.Domain.Comunicacao;

namespace Dante.Application.Comunicacao;

// Repositories do módulo comunicacao (#429, AD-127), gravados pela IUnitOfWorkDaComunicacao.
public interface IModeloDeMensagemRepository : IRepository<ModeloDeMensagem>
{
    Task<ModeloDeMensagem?> ObterPorNomeAsync(Guid idProjeto, string nome, CancellationToken cancellationToken = default);

    // A linha atual do banco, sem rastrear: um escopo que já leu o modelo vê a desativação ou a ativação feita em outro.
    Task<ModeloDeMensagem?> ObterEstadoGravadoAsync(Guid idProjeto, string nome, CancellationToken cancellationToken = default);
}

public interface IVersaoDoModeloDeMensagemRepository : IRepository<VersaoDoModeloDeMensagem>
{
    Task<VersaoDoModeloDeMensagem?> ObterPorNumeroAsync(Guid idModelo, int numero, CancellationToken cancellationToken = default);

    Task<VersaoDoModeloDeMensagem?> ObterPorHashAsync(Guid idModelo, string hash, CancellationToken cancellationToken = default);
}

public interface ISupressaoDeDestinatarioRepository : IRepository<SupressaoDeDestinatario>
{
    // Lido no banco a cada chamada; o destinatário já vem normalizado.
    Task<bool> SuprimidoAsync(string canal, string destinatario, CancellationToken cancellationToken = default);
}

public interface ILimiteDeEnvioRepository : IRepository<LimiteDeEnvio>
{
    Task<LimiteDeEnvio?> ObterDoProjetoAsync(Guid idProjeto, CancellationToken cancellationToken = default);
}

// Reserva do envio antes da rede (#429, AD-127), numa transação própria do módulo: trava o limite do projeto (FOR UPDATE), confere a
// supressão e as reservas das últimas 24 horas e grava a reserva. Aprovação e chave de idempotência no canal são únicas: a segunda
// tentativa é recusada, mesmo depois de uma queda. O banco confere de novo (trigger) supressão e limites.
public interface IReservasDeEnvio
{
    Task<ReservaDeEnvio> ReservarAsync(EnvioDeMensagem envio, CancellationToken cancellationToken = default);

    // Grava o desfecho de uma reserva (Enviado, NaoEnviado ou Incerto).
    Task EncerrarAsync(EnvioDeMensagem envio, CancellationToken cancellationToken = default);

    // Reservas na janela, do projeto e do destinatário no canal: só para recusar cedo, sem travar; quem decide é ReservarAsync.
    Task<(int NoProjeto, int ParaODestinatario)> ContarAsync(Guid idProjeto, string canal, string destinatario, DateTimeOffset desde,
        CancellationToken cancellationToken = default);

    Task<EnvioDeMensagem?> ObterDaAprovacaoAsync(Guid idAprovacao, CancellationToken cancellationToken = default);
}

public abstract record ReservaDeEnvio
{
    private ReservaDeEnvio()
    {
    }

    public sealed record Reservada(EnvioDeMensagem Envio) : ReservaDeEnvio;

    // Nada foi gravado nem enviado; o motivo nunca traz o destinatário nem o conteúdo.
    public sealed record Recusada(string Motivo) : ReservaDeEnvio;
}
