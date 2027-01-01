namespace Dante.Infrastructure.Agentes.Sandbox;

// O que uma sessão pede ao sandbox. O diretório de trabalho do AgentProcessRequest é a raiz principal; as adicionais são
// as worktrees vinculadas. Em Escrita, todas são graváveis; em Leitura, todas só leitura. Quem escolhe o modo é o papel
// da etapa (código do D.A.N.T.E.), nunca o agente.
public sealed record PedidoDeSandboxDeSo(ModoDoSandbox Modo, IReadOnlyList<string>? RaizesAdicionais = null)
{
    // Toolchain .NET offline: cache NuGet do host montado só leitura (exige OpcoesSandboxDeSo.CacheNuGet).
    public bool ComCacheNuGet { get; init; }

    // Alias do projeto da sessão de escrita (#463, AD-146): recebe só as ferramentas de build declaradas para ele em
    // SandboxDeSo:Projetos. Quem o define é o D.A.N.T.E. (o repositório principal da execução), nunca o agente.
    public string? Projeto { get; init; }

    // PostgreSQL de teste descartável, alcançável só pelo socket Unix do diretório indicado (nenhuma rede TCP).
    public PostgreSqlDeTesteDoSandbox? PostgreSqlDeTeste { get; init; }

    // Servidores de ferramentas do D.A.N.T.E. concedidos à sessão (#401, AD-105), só em LeituraIsolada. Cada um vira um
    // socket exclusivo da sessão, montado só leitura no sandbox, e um processo servidor próprio num segundo sandbox.
    public IReadOnlyList<CanalDeFerramentaDoSandbox> Ferramentas { get; init; } = [];

    // Área de trabalho da execução sem repositório (#414, AD-107), só em EscritaIsolada: a ocupação ativa da área, cujo
    // diretório é montado gravável em /trabalho e cujas entradas entram só leitura em /entradas/<n>. Quem a escolhe é o
    // D.A.N.T.E.; o processo lançado fica vinculado à ocupação e é parado antes de ela soltar a área.
    public AreaDeTrabalhoDoSandbox? AreaDeTrabalho { get; init; }

    // Cópia imutável e profunda do pedido (#414, AD-107), fixada uma única vez no início do lançamento: as conferências
    // (inclusive a de sobreposição à raiz das áreas) e as montagens, do agente e de cada servidor de ferramenta aberto depois
    // na conexão, usam a mesma cópia. Quem mantém a coleção original não troca um caminho depois de conferido. Nulos são
    // preservados para a conferência recusar.
    internal PedidoDeSandboxDeSo Fixado() => this with
    {
        RaizesAdicionais = RaizesAdicionais is null ? null : Fixar(RaizesAdicionais),
        Ferramentas = Ferramentas is null ? null! : Fixar(Ferramentas, canal => canal?.Fixado()!)
    };

    internal static IReadOnlyList<T> Fixar<T>(IEnumerable<T> itens) => Array.AsReadOnly(itens.ToArray());

    internal static IReadOnlyList<T> Fixar<T>(IEnumerable<T> itens, Func<T, T> copiar) =>
        Array.AsReadOnly(itens.ToArray().Select(copiar).ToArray());

    internal static IReadOnlyDictionary<string, string> Fixar(IReadOnlyDictionary<string, string> valores) =>
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(valores.ToArray(), StringComparer.Ordinal));
}

// A ocupação de uma área de trabalho: caminho e entradas do host, todos sob a raiz das áreas (<raiz>/<id>/area). Só a
// ocupação real das áreas configuradas (AreasDeTrabalhoDasExecucoes), ativa, é montada.
public sealed record AreaDeTrabalhoDoSandbox(Dante.Application.Execucoes.OcupacaoDaAreaDeTrabalho Ocupacao);

// Um servidor de ferramentas visto pelo sandbox: o nome (diagnóstico) e o processo que interpreta o MCP dele. O host só
// copia bytes entre a única conexão do repassador de dentro do sandbox do agente e o stdio desse processo.
public sealed record CanalDeFerramentaDoSandbox(string Nome, ServidorDeFerramentaDoSandbox Servidor)
{
    internal CanalDeFerramentaDoSandbox Fixado() => this with { Servidor = Servidor?.Fixado()! };
}

// O processo que interpreta o MCP de um servidor concedido (#401, AD-105), separado do Worker: roda num bubblewrap próprio,
// sem rede, sem o ambiente do Worker, sem a home do host, sem banco e sem o socket da supervisão. Vê só o /usr do host,
// os Diretorios do runtime e do executável (só leitura, com os Ocultos trocados por arquivo vazio) e os Sockets da
// sessão (o pipe exclusivo da AD-56), por onde chegam ao Worker apenas as operações que o canal da sessão autoriza.
// Ambiente leva só valores desta sessão (o token do canal); nunca aparece em log nem na linha de comando.
public sealed record ServidorDeFerramentaDoSandbox(string Executavel, IReadOnlyList<string> Argumentos)
{
    public IReadOnlyDictionary<string, string> Ambiente { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> Diretorios { get; init; } = [];
    public IReadOnlyList<string> Ocultos { get; init; } = [];
    public IReadOnlyList<SocketDaSessao> Sockets { get; init; } = [];

    // Cópia profunda (PedidoDeSandboxDeSo.Fixado): argumentos, ambiente, diretórios, ocultos e sockets fixados.
    internal ServidorDeFerramentaDoSandbox Fixado() => this with
    {
        Argumentos = Argumentos is null ? null! : PedidoDeSandboxDeSo.Fixar(Argumentos),
        Ambiente = Ambiente is null ? null! : PedidoDeSandboxDeSo.Fixar(Ambiente),
        Diretorios = Diretorios is null ? null! : PedidoDeSandboxDeSo.Fixar(Diretorios),
        Ocultos = Ocultos is null ? null! : PedidoDeSandboxDeSo.Fixar(Ocultos),
        Sockets = Sockets is null ? null! : PedidoDeSandboxDeSo.Fixar(Sockets)
    };

    public override string ToString() =>
        $"ServidorDeFerramentaDoSandbox {{ Executavel = {Executavel}, Ambiente = [{string.Join(", ", Ambiente.Keys)}] }}";
}

// Socket Unix da sessão no host (Origem) e o caminho em que o processo servidor o encontra (Destino, sob /tmp).
public sealed record SocketDaSessao(string Origem, string Destino);

// Conexão de teste exposta como DANTE_TEST_POSTGRES dentro do sandbox, com Host apontando o socket montado. A senha vai
// pelo ambiente do processo, nunca por argumento.
public sealed record PostgreSqlDeTesteDoSandbox(string DiretorioDoSocket, string Usuario, string Senha, string Banco = "postgres")
{
    public override string ToString() => $"PostgreSqlDeTesteDoSandbox {{ DiretorioDoSocket = {DiretorioDoSocket}, Usuario = {Usuario}, Senha = ***, Banco = {Banco} }}";
}
