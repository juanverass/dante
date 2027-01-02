namespace Dante.Infrastructure.Agentes.Sandbox;

// O que uma sessão pede ao sandbox. O diretório de trabalho do AgentProcessRequest é a raiz principal; as adicionais são
// as worktrees vinculadas. Em Escrita, todas são graváveis; em Leitura, todas só leitura. Quem escolhe o modo é o papel
// da etapa (código do D.A.N.T.E.), nunca o agente.
public sealed record PedidoDeSandboxDeSo(ModoDoSandbox Modo, IReadOnlyList<string>? RaizesAdicionais = null)
{
    // Único servidor de ferramentas que a revisão (Leitura) aceita (#518, AD-173).
    public const string FerramentaDaRevisao = "dante_coordenacao";

    // Toolchain .NET offline: cache NuGet do host montado só leitura (exige OpcoesSandboxDeSo.CacheNuGet).
    public bool ComCacheNuGet { get; init; }

    // Alias do projeto da sessão de escrita (#463, AD-146): recebe só as ferramentas de build declaradas para ele em
    // SandboxDeSo:Projetos. Quem o define é o D.A.N.T.E. (o repositório principal da execução), nunca o agente.
    public string? Projeto { get; init; }

    // PostgreSQL de teste descartável, alcançável só pelo socket Unix do diretório indicado (nenhuma rede TCP).
    public PostgreSqlDeTesteDoSandbox? PostgreSqlDeTeste { get; init; }

    // Servidores de ferramentas do D.A.N.T.E. concedidos à sessão (#401, AD-105), em LeituraIsolada e, só a da revisão, em Leitura. Cada um vira um
    // socket exclusivo da sessão, montado só leitura no sandbox, e um processo servidor próprio num segundo sandbox.
    public IReadOnlyList<CanalDeFerramentaDoSandbox> Ferramentas { get; init; } = [];
}

// Um servidor de ferramentas visto pelo sandbox: o nome (diagnóstico) e o processo que interpreta o MCP dele. O host só
// copia bytes entre a única conexão do repassador de dentro do sandbox do agente e o stdio desse processo.
public sealed record CanalDeFerramentaDoSandbox(string Nome, ServidorDeFerramentaDoSandbox Servidor);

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
