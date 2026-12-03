using System.Text.RegularExpressions;
using Dante.Infrastructure.Contextos;
using Microsoft.Extensions.Options;

namespace Dante.WebApi.CliRemota;

// Seção CliRemota (#362, AD-87). Desabilitada por padrão: sem Habilitada=true, nada desta seção é lido nem composto.
// Por cliente, só o hash do token (sha256:<hex>), gerado no cliente por "dante remoto credencial gerar": o host nunca
// tem o segredo. Exemplo por variável de ambiente:
//   CliRemota__Habilitada=true
//   CliRemota__Clientes__notebook__HashDoToken=sha256:<64 hex>
//   CliRemota__Clientes__notebook__Repositorios__0=@dante
//   CliRemota__Clientes__notebook__Permissoes__0=esteira.plano.ler
//   CliRemota__TentativasNaoAutenticadasPorMinuto=10   (opcional; limite por origem antes de autenticar, #365)
// Revogar: Revogado=true (ou remover o cliente). A configuração é relida a cada requisição; com recarga (appsettings),
// a revogação vale na requisição seguinte, e com variável de ambiente, no próximo início do processo.
public sealed class OpcoesDaCliRemota
{
    public const string Secao = "CliRemota";

    public bool Habilitada { get; set; }

    public int LimitePorMinuto { get; set; } = 30;

    // Tentativas sem autenticação aceitas por origem da conexão por minuto, antes do 429 (#365, AD-88).
    public int TentativasNaoAutenticadasPorMinuto { get; set; } = 10;

    public Dictionary<string, ClienteDaCliRemota> Clientes { get; set; } = new(StringComparer.Ordinal);
}

public sealed class ClienteDaCliRemota
{
    public string? HashDoToken { get; set; }

    public List<string> Repositorios { get; set; } = [];

    public List<string> Permissoes { get; set; } = [];

    public bool Revogado { get; set; }
}

// Conferência da seção na partida (ValidateOnStart) e a cada releitura: configuração inválida impede a WebApi de subir
// e, depois de uma recarga, recusa toda requisição (fail-closed). As mensagens citam o cliente, nunca o hash.
internal sealed class ConferenciaDaCliRemota : IValidateOptions<OpcoesDaCliRemota>
{
    public const string PermissaoDoPlano = "esteira.plano.ler";

    private static readonly Regex Cliente = new("^[a-z][a-z0-9-]{1,39}$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex Hash = new("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public ValidateOptionsResult Validate(string? name, OpcoesDaCliRemota opcoes)
    {
        if (!opcoes.Habilitada) return ValidateOptionsResult.Success;
        var falhas = new List<string>();
        if (opcoes.LimitePorMinuto is < 1 or > 600) falhas.Add("CliRemota:LimitePorMinuto deve estar entre 1 e 600.");
        if (opcoes.TentativasNaoAutenticadasPorMinuto is < 1 or > 600)
            falhas.Add("CliRemota:TentativasNaoAutenticadasPorMinuto deve estar entre 1 e 600.");
        if (opcoes.Clientes.Count == 0) falhas.Add("CliRemota habilitada sem nenhum cliente.");
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, cliente) in opcoes.Clientes)
        {
            if (!Cliente.IsMatch(id)) falhas.Add("CliRemota:Clientes tem um nome de cliente inválido (a-z, 0-9 e -).");
            if (cliente.HashDoToken is null || !Hash.IsMatch(cliente.HashDoToken))
                falhas.Add($"CliRemota:Clientes:{Seguro(id)}:HashDoToken deve ser sha256:<64 hexadecimais minúsculos>.");
            else if (!hashes.Add(cliente.HashDoToken))
                falhas.Add($"CliRemota:Clientes:{Seguro(id)}:HashDoToken repete o de outro cliente.");
            if (cliente.Repositorios.Count == 0)
                falhas.Add($"CliRemota:Clientes:{Seguro(id)}:Repositorios exige pelo menos um alias.");
            foreach (var alias in cliente.Repositorios)
            {
                try
                {
                    RepositoryRegistry.NormalizeAlias(alias);
                }
                catch (ArgumentException)
                {
                    falhas.Add($"CliRemota:Clientes:{Seguro(id)}:Repositorios tem alias inválido (use @nome).");
                }
            }
            if (cliente.Permissoes.Count == 0 || cliente.Permissoes.Any(p => p != PermissaoDoPlano))
                falhas.Add($"CliRemota:Clientes:{Seguro(id)}:Permissoes aceita só {PermissaoDoPlano}.");
        }
        return falhas.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(falhas);
    }

    private static string Seguro(string id) => Cliente.IsMatch(id) ? id : "<inválido>";
}
