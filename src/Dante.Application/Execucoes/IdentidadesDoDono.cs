namespace Dante.Application.Execucoes;

// Um dono, várias interfaces (#402, AD-106). Liga identidades de canal (Telegram, cli-local, web) a uma identidade
// canônica. Vem só da configuração do host, lida na partida; nunca do banco, de prompt ou de mensagem. Cada adaptador
// resolve aqui, num único ponto da entrada, a identidade de canal que já autenticou (allowlist do Telegram, UID do
// socket da supervisão), e os casos de uso recebem só o dono canônico. Vincular não autoriza ninguém: quem não passou
// pela autenticação do próprio canal nunca chega a resolver.
public sealed class IdentidadesDoDono
{
    private readonly IReadOnlyDictionary<IdentidadeDeCanal, (string Nome, IReadOnlyList<IdentidadeDeCanal> Ligadas)> porIdentidade;

    // Sem vínculo: cada identidade de canal é dona só do que é dela, como antes.
    public static IdentidadesDoDono Nenhuma { get; } = new([]);

    // A mesma identidade de canal em dois donos, ou dois donos com o mesmo nome, impedem a partida.
    public IdentidadesDoDono(IEnumerable<DonoConfigurado> donos)
    {
        ArgumentNullException.ThrowIfNull(donos);
        var mapa = new Dictionary<IdentidadeDeCanal, (string, IReadOnlyList<IdentidadeDeCanal>)>();
        var nomes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dono in donos)
        {
            ArgumentNullException.ThrowIfNull(dono);
            if (!nomes.Add(dono.Nome))
                throw new ArgumentException($"Dono repetido na configuração de identidades: {dono.Nome}.");
            foreach (var identidade in dono.Identidades)
                if (!mapa.TryAdd(identidade, (dono.Nome, dono.Identidades)))
                    throw new ArgumentException(
                        $"A identidade {identidade} está ligada a dois donos ({mapa[identidade].Item1} e {dono.Nome}).");
        }
        porIdentidade = mapa;
    }

    public int Quantidade => porIdentidade.Values.Select(v => v.Nome).Distinct().Count();

    // O dono canônico da identidade de canal que chegou pela interface. Não ligada: só ela mesma.
    public ProprietarioDaExecucao Resolver(string canal, long idDoUsuario)
    {
        var identidade = new IdentidadeDeCanal(canal, idDoUsuario);
        return porIdentidade.TryGetValue(identidade, out var dono)
            ? new ProprietarioDaExecucao(canal, idDoUsuario, dono.Nome, dono.Ligadas)
            : new ProprietarioDaExecucao(canal, idDoUsuario);
    }
}

// Um dono da configuração do host: nome e as identidades de canal ligadas a ele (ao menos uma, sem repetir).
public sealed record DonoConfigurado
{
    public DonoConfigurado(string nome, IEnumerable<IdentidadeDeCanal> identidades)
    {
        if (string.IsNullOrWhiteSpace(nome) || nome.Length > 64 || nome.Trim() != nome)
            throw new ArgumentException("Nome de dono inválido na configuração de identidades.", nameof(nome));
        ArgumentNullException.ThrowIfNull(identidades);
        var lista = identidades.ToArray();
        if (lista.Length == 0)
            throw new ArgumentException($"O dono {nome} não tem identidade de canal.", nameof(identidades));
        if (lista.Distinct().Count() != lista.Length)
            throw new ArgumentException($"Identidade de canal repetida no dono {nome}.", nameof(identidades));
        Nome = nome;
        Identidades = lista;
    }

    public string Nome { get; }
    public IReadOnlyList<IdentidadeDeCanal> Identidades { get; }
}
