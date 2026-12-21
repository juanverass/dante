using System.Text.RegularExpressions;
using Dante.Infrastructure.Validacao;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Diretório do host montado só leitura na sessão de escrita de um projeto (#463, AD-146). Destino sob /base.
public sealed record MontagemDoProjeto(string Origem, string Destino);

// Ferramentas de build de um projeto na sessão de escrita do sandbox (#463, AD-146): o que o dono do host declarou em
// SandboxDeSo:Projetos:<alias sem @>. Só a sessão de escrita daquele alias recebe as montagens e as variáveis; nenhuma
// outra sessão, de nenhum projeto, as vê. Os caminhos seguem as regras da validação do artefato (AD-98), e as variáveis
// passam pelas proibições da validação e do sandbox. O comando de validação só vai ao prompt do implementador.
public sealed partial record FerramentasDoProjeto
{
    public const int MaximoDeMontagens = 20;
    public const int MaximoDeVariaveis = 50;
    public const int TamanhoMaximoDoComando = 300;

    public IReadOnlyList<MontagemDoProjeto> Montagens { get; init; } = [];
    public IReadOnlyDictionary<string, string> Ambiente { get; init; } = new Dictionary<string, string>();

    // Comando que o implementador roda dentro da sessão para validar a entrega antes de terminar (ex.: /base/node/validar.sh tudo).
    public required string Validacao { get; init; }

    internal static bool AliasValido(string alias) => Alias().IsMatch(alias);

    // visiveis: diretórios do host que outra montagem já expõe à sessão (o /usr, o /etc do host, o cache NuGet global, as
    // bases dos outros projetos). Uma origem dentro de um deles, ou que contenha um deles, recusa: a base privada de um
    // projeto ficaria visível em toda sessão pelo bind comum, ou a deste projeto exporia a de outro.
    public void Validar(string alias, string homeDoHost, string raizDoEstado, IEnumerable<string>? visiveis = null)
    {
        if (!AliasValido(alias)) throw new ArgumentException($"Alias de projeto inválido no sandbox: {alias}.");
        var nome = $"Ferramentas do projeto {alias}";
        if (string.IsNullOrWhiteSpace(Validacao) || Validacao.Length > TamanhoMaximoDoComando || Validacao.Any(char.IsControl))
            throw new ArgumentException($"{nome}: o comando de validação é obrigatório, numa linha de até {TamanhoMaximoDoComando} caracteres.");
        if (Montagens is null || Montagens.Count is 0 or > MaximoDeMontagens)
            throw new ArgumentException($"{nome}: declare de 1 a {MaximoDeMontagens} montagens.");
        if (Ambiente is null || Ambiente.Count > MaximoDeVariaveis)
            throw new ArgumentException($"{nome}: no máximo {MaximoDeVariaveis} variáveis.");
        foreach (var montagem in Montagens)
        {
            if (montagem is null || !CaminhosDoSandbox.DestinoSobABase(montagem.Destino) || montagem.Destino.EndsWith('/'))
                throw new ArgumentException($"{nome}: o destino de uma montagem fica sob /base ({montagem?.Destino}).");
            if (!CaminhosDoSandbox.OrigemPropria(montagem.Origem, homeDoHost))
                throw new ArgumentException(
                    $"{nome}: a origem {montagem.Origem} precisa ser um diretório próprio, nunca a home ou um ancestral dela.");
            // O estado das sessões guarda a credencial mínima e o socket do proxy: nunca entra numa montagem.
            if (CaminhosDoSandbox.Contem(montagem.Origem, raizDoEstado) || CaminhosDoSandbox.Contem(raizDoEstado, montagem.Origem))
                throw new ArgumentException($"{nome}: a origem {montagem.Origem} cruza o estado do sandbox.");
            if ((visiveis ?? []).FirstOrDefault(v => CaminhosDoSandbox.Contem(v, montagem.Origem) || CaminhosDoSandbox.Contem(montagem.Origem, v))
                is { } comum)
                throw new ArgumentException(
                    $"{nome}: a origem {montagem.Origem} se sobrepõe a {comum}, já montado em outras sessões; use um diretório próprio.");
        }
        var origens = Montagens.Select(m => m.Origem).ToArray();
        if (origens.Any(a => origens.Count(b => CaminhosDoSandbox.Contem(a, b)) > 1))
            throw new ArgumentException($"{nome}: montagens com origem repetida ou aninhada.");
        var destinos = Montagens.Select(m => m.Destino).ToArray();
        if (destinos.Any(a => destinos.Count(b => CaminhosDoSandbox.Contem(a, b)) > 1))
            throw new ArgumentException($"{nome}: montagens com destino repetido ou aninhado.");
        foreach (var (variavel, valor) in Ambiente)
            if (valor is null || valor.Contains('\0') || !ConfiguracaoDaValidacao.VariavelPermitida(variavel) ||
                !AmbienteDoSandbox.NomePermitidoNoPerfil(variavel) || !PoliticaDeAmbienteDosAgentes.BindingPermitido(variavel, valor))
                throw new ArgumentException($"{nome}: variável {variavel} não permitida.");
    }

    // Origens conferidas agora, na abertura da sessão: diretório existente, sem link em nenhum componente. Ausente ou
    // trocada por link recusa a sessão com o motivo (nunca uma sessão sem a base que o prompt promete).
    internal IReadOnlyList<MontagemDoProjeto> Resolver(string alias, string homeDoHost, string raizDoEstado,
        IEnumerable<string>? visiveis = null)
    {
        try { Validar(alias, homeDoHost, raizDoEstado, visiveis); }
        catch (ArgumentException falha) { throw new AgentProcessStartException(falha.Message + " Sessão recusada.", falha); }
        return Montagens.Select(m => m with
        {
            Origem = CaminhosDoSandbox.DiretorioReal(m.Origem, $"Montagem {m.Destino} do projeto {alias}")
        }).ToArray();
    }

    // Trecho do prompt do implementador: o que existe em /base e como validar. A origem no host não aparece.
    public string Instrucoes() =>
        "Ferramentas de build deste projeto estão montadas só leitura em " + string.Join(", ", Montagens.Select(m => m.Destino)) +
        " (sem rede; não tente instalar pacotes da internet). Antes de terminar, valide a entrega na worktree com: " + Validacao;

    [GeneratedRegex("^@[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Alias();
}
