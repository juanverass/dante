using System.Data;
using Dante.Application.Comum;
using Dante.Application.Comunicacao;
using Dante.Domain.Comunicacao;
using Dante.Infrastructure.Data.Comunicacao;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Dante.Infrastructure.Modulos.Comunicacao;

// Reserva do envio numa transação própria do módulo (#429, AD-127), em READ COMMITTED: o limite do projeto é travado (FOR UPDATE)
// antes de contar, então duas reservas simultâneas do mesmo projeto se enfileiram e a segunda conta a primeira. O trigger da
// migration repete supressão e limites na inserção; aprovação e chave únicas recusam a segunda tentativa.
public sealed class ReservasDeEnvio(ComunicacaoDbContext context) : IReservasDeEnvio
{
    public const string MotivoRepetido =
        "Já houve uma tentativa de envio desta aprovação ou com esta chave de idempotência neste canal; nada foi enviado de novo.";

    public async Task<ReservaDeEnvio> ReservarAsync(EnvioDeMensagem envio, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envio);
        // A reserva grava só ela: outra alteração pendente do módulo entraria junto na mesma transação.
        if (context.Database.CurrentTransaction is not null || context.ChangeTracker.HasChanges())
            throw new InvalidOperationException("A reserva do envio precisa de uma transação só dela.");
        await using var transacao = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var limite = await context.Set<LimiteDeEnvio>()
            .FromSql($"SELECT *, xmin FROM comunicacao.limites_de_envio WHERE id_projeto = {envio.IdProjeto} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (limite is null) return new ReservaDeEnvio.Recusada(MotivosDoEnvio.SemLimite);
        if (await context.Set<SupressaoDeDestinatario>().AsNoTracking()
                .AnyAsync(x => x.Canal == envio.Canal && x.Destinatario == envio.Destinatario, cancellationToken))
            return new ReservaDeEnvio.Recusada(MotivosDoEnvio.Suprimido);
        var (noProjeto, paraODestinatario) = await ContarAsync(envio.IdProjeto, envio.Canal, envio.Destinatario,
            envio.ReservadoEm - LimiteDeEnvio.Janela, cancellationToken);
        if (limite.FaltaPara(noProjeto, paraODestinatario) is { } falta)
            return new ReservaDeEnvio.Recusada($"Envio recusado: {falta}; nada foi enviado.");

        context.Add(envio);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transacao.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
                                                  {
                                                      SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.RestrictViolation
                                                  } erro)
        {
            context.Entry(envio).State = EntityState.Detached;
            return new ReservaDeEnvio.Recusada(erro.SqlState == PostgresErrorCodes.UniqueViolation
                ? MotivoRepetido
                : "O banco recusou a reserva (supressão ou limite); nada foi enviado.");
        }
        return new ReservaDeEnvio.Reservada(envio);
    }

    public async Task EncerrarAsync(EnvioDeMensagem envio, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envio);
        if (context.Entry(envio).State == EntityState.Detached)
            throw new InvalidOperationException("A reserva não é deste escopo.");
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflitoDeConcorrenciaException();
        }
    }

    public async Task<(int NoProjeto, int ParaODestinatario)> ContarAsync(Guid idProjeto, string canal, string destinatario,
        DateTimeOffset desde, CancellationToken cancellationToken = default)
    {
        var naJanela = context.Set<EnvioDeMensagem>().AsNoTracking().Where(x => x.IdProjeto == idProjeto && x.ReservadoEm > desde);
        return (await naJanela.CountAsync(cancellationToken),
            await naJanela.CountAsync(x => x.Canal == canal && x.Destinatario == destinatario, cancellationToken));
    }

    public Task<EnvioDeMensagem?> ObterDaAprovacaoAsync(Guid idAprovacao, CancellationToken cancellationToken = default) =>
        context.Set<EnvioDeMensagem>().AsNoTracking().SingleOrDefaultAsync(x => x.IdAprovacao == idAprovacao, cancellationToken);
}
