using Dante.Application.Execucoes;
using Dante.Infrastructure.Identidades;

namespace Dante.Worker.Execucoes;

// Um dono, várias interfaces (#402, AD-106). Lê Identidades:Donos:<nome> da configuração do host pela mesma regra que a
// WebApi usa (LeituraDasIdentidades, #418): canal:usuario, com telegram, cli-local (UID do SO) e web. Ausente, nenhuma
// identidade é ligada; qualquer entrada inválida, ou a mesma identidade em dois donos, impede a partida com a causa.
// Ligar não autoriza: o Telegram continua exigindo a allowlist e a supervisão, o UID do socket.
internal static class ConfiguracaoDeIdentidades
{
    public const string Secao = LeituraDasIdentidades.Secao;
    public const string CanalWeb = LeituraDasIdentidades.CanalWeb;

    public static IdentidadesDoHost Ler(IConfiguration configuration) =>
        new(LeituraDasIdentidades.Ler(configuration));
}

// O vínculo lido do host, registrado na composição do Worker (o host não registra tipos da Application). Os adaptadores
// o recebem e resolvem a identidade de canal na entrada; sem ele, nenhuma identidade é ligada.
public sealed class IdentidadesDoHost(IdentidadesDoDono vinculos)
{
    public static IdentidadesDoHost Nenhuma { get; } = new(IdentidadesDoDono.Nenhuma);

    public IdentidadesDoDono Vinculos { get; } = vinculos ?? throw new ArgumentNullException(nameof(vinculos));

    public ProprietarioDaExecucao Resolver(string canal, long idDoUsuario) => Vinculos.Resolver(canal, idDoUsuario);
}
