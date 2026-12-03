using System.Net;
using System.Net.Sockets;

namespace Dante.WebApi.CliRemota;

// Limite antes de autenticar (#365, AD-88): cada requisição a /api/cli reserva uma tentativa da sua origem antes do TLS,
// do token, do hash e da auditoria; só uma autenticação bem-sucedida devolve a reserva. Assim credencial ausente,
// malformada, desconhecida ou revogada e requisição sem TLS fora de loopback contam no mesmo limite por origem, sem
// custo de CPU nem de log depois de esgotado, e o cliente válido continua no limite próprio (LimitePorMinuto).
// * Origem é só o endereço da conexão (RemoteIpAddress), nunca X-Forwarded-For nem outro cabeçalho: não há como forjá-la
//   pela requisição. IPv4 (e IPv4 mapeado em IPv6) por endereço; IPv6 pelo /64, para que trocar o sufixo não renove o
//   limite; sem endereço, uma partição comum. Atrás de um proxy local, todos chegam de loopback e dividem a partição.
// * Janela fixa de um minuto por origem. Esgotada, toda requisição daquela origem sai 429 com Retry-After até a janela
//   acabar, inclusive com token válido: o 429 não diz nada sobre a credencial. O aviso de auditoria sai uma vez por
//   janela e origem.
// * Reservar e devolver sob a mesma trava: com requisições concorrentes, no máximo Limite tentativas por janela chegam à
//   autenticação sem que uma delas tenha autenticado. A tabela acompanha até OrigensAcompanhadas origens com janela
//   aberta; cheia, uma origem nova é recusada (fail-closed) em vez de liberada.
public sealed class LimiteDeTentativasDaCliRemota(TimeProvider relogio)
{
    public const int OrigensAcompanhadas = 4096;
    public static readonly TimeSpan Janela = TimeSpan.FromMinutes(1);

    private readonly Lock trava = new();
    private readonly Dictionary<string, Contagem> origens = new(StringComparer.Ordinal);
    private DateTimeOffset avisoDeTabelaCheia = DateTimeOffset.MinValue;

    public Reserva Reservar(string origem, int limite)
    {
        var agora = relogio.GetUtcNow();
        lock (trava)
        {
            if (!origens.TryGetValue(origem, out var contagem) || agora - contagem.Inicio >= Janela)
            {
                if (contagem is null && origens.Count >= OrigensAcompanhadas) Podar(agora);
                if (contagem is null && origens.Count >= OrigensAcompanhadas)
                {
                    var avisar = agora - avisoDeTabelaCheia >= Janela;
                    if (avisar) avisoDeTabelaCheia = agora;
                    return new Reserva(false, avisar, Janela, agora);
                }
                contagem = new Contagem(agora);
                origens[origem] = contagem;
            }
            if (contagem.Tentativas >= limite)
            {
                var avisar = !contagem.Avisada;
                contagem.Avisada = true;
                return new Reserva(false, avisar, contagem.Inicio + Janela - agora, contagem.Inicio);
            }
            contagem.Tentativas++;
            return new Reserva(true, false, TimeSpan.Zero, contagem.Inicio);
        }
    }

    // A tentativa autenticou: não conta. Só devolve à janela em que foi reservada; numa janela nova, ela já não conta.
    public void Devolver(string origem, Reserva reserva)
    {
        if (!reserva.Concedida) return;
        lock (trava)
        {
            if (origens.TryGetValue(origem, out var contagem) && contagem.Inicio == reserva.Inicio &&
                contagem.Tentativas > 0)
                contagem.Tentativas--;
        }
    }

    // A partição de uma conexão: IPv4 pelo endereço, IPv6 pelo /64, loopback e ausência como partições próprias.
    public static string Particao(IPAddress? endereco)
    {
        if (endereco is null) return "-";
        if (endereco.IsIPv4MappedToIPv6) endereco = endereco.MapToIPv4();
        if (IPAddress.IsLoopback(endereco)) return "loopback";
        if (endereco.AddressFamily != AddressFamily.InterNetworkV6) return endereco.ToString();
        var bytes = endereco.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    // Janela vencida, ou origem que só autenticou (nada a lembrar dela).
    private void Podar(DateTimeOffset agora)
    {
        foreach (var (origem, contagem) in origens.ToArray())
            if (agora - contagem.Inicio >= Janela || contagem is { Tentativas: 0, Avisada: false })
                origens.Remove(origem);
    }

    public readonly record struct Reserva(bool Concedida, bool Avisar, TimeSpan TentarDepoisDe, DateTimeOffset Inicio);

    private sealed class Contagem(DateTimeOffset inicio)
    {
        public DateTimeOffset Inicio { get; } = inicio;
        public int Tentativas { get; set; }
        public bool Avisada { get; set; }
    }
}
