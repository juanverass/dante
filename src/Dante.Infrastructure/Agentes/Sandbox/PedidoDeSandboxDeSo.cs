namespace Dante.Infrastructure.Agentes.Sandbox;

// O que uma sessão pede ao sandbox. O diretório de trabalho do AgentProcessRequest é a raiz principal; as adicionais são
// as worktrees vinculadas. Em Escrita, todas são graváveis; em Leitura, todas só leitura. Quem escolhe o modo é o papel
// da etapa (código do D.A.N.T.E.), nunca o agente.
public sealed record PedidoDeSandboxDeSo(ModoDoSandbox Modo, IReadOnlyList<string>? RaizesAdicionais = null)
{
    // Toolchain .NET offline: cache NuGet do host montado só leitura (exige OpcoesSandboxDeSo.CacheNuGet).
    public bool ComCacheNuGet { get; init; }

    // PostgreSQL de teste descartável, alcançável só pelo socket Unix do diretório indicado (nenhuma rede TCP).
    public PostgreSqlDeTesteDoSandbox? PostgreSqlDeTeste { get; init; }
}

// Conexão de teste exposta como DANTE_TEST_POSTGRES dentro do sandbox, com Host apontando o socket montado. A senha vai
// pelo ambiente do processo, nunca por argumento.
public sealed record PostgreSqlDeTesteDoSandbox(string DiretorioDoSocket, string Usuario, string Senha, string Banco = "postgres")
{
    public override string ToString() => $"PostgreSqlDeTesteDoSandbox {{ DiretorioDoSocket = {DiretorioDoSocket}, Usuario = {Usuario}, Senha = ***, Banco = {Banco} }}";
}
