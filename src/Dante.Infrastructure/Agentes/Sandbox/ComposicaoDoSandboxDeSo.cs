using Dante.Domain.Agentes;
using Microsoft.Extensions.Configuration;

namespace Dante.Infrastructure.Agentes.Sandbox;

// Composição opt-in do sandbox de SO no Worker (AD-79, #343). Só existe com SandboxDeSo:Habilitado=true explícito; sem
// a chave, ou com false, nada é composto, mesmo que o resto da seção exista, e a escrita pelo sandbox continua
// impossível. Habilitado, toda peça é conferida na inicialização e qualquer falta recusa a composição inteira com a
// causa (o Worker não sobe com um opt-in que não pode honrar; nunca há fallback para execução sem sandbox):
// * Linux e contenção estrita da AD-63 (compatibilidade nunca atende sandbox);
// * seção válida (OpcoesSandboxDeSo.DaConfiguracao: caminhos, perfis, egress, credencial e limites);
// * bubblewrap executável e, se algum perfil tem egress, o Python da ponte;
// * SandboxDeSo:EscritaAutorizada: a lista explícita de providers que o host autoriza a escrever pelo sandbox. Cada um
//   precisa de perfil na seção. Vazia ou ausente: o sandbox é composto, mas nenhum provider escreve por ele.
// * SandboxDeSo:RevisaoAutorizada (#518, AD-173): a lista explícita de providers que o host autoriza a revisar pelo sandbox em modo de
//   leitura. É independente da escrita, também exige perfil, e exige o Python da ponte de ferramentas. Vazia ou ausente: ninguém.
// O que o host autoriza vira o ConfinamentoDeEscrita do Worker; o lançador e o driver ainda conferem o sandbox efetivo a
// cada sessão (bwrap, perfil, credencial, raízes), e a falta recusa a sessão antes do processo.
public sealed record ComposicaoDoSandboxDeSo(OpcoesSandboxDeSo Opcoes, IReadOnlyList<AgentKind> EscritaAutorizada)
{
    public const string Secao = "SandboxDeSo";

    public IReadOnlyList<AgentKind> RevisaoAutorizada { get; init; } = [];

    // A capacidade que o Worker, a CLI local e a CLI remota conferem: a mesma nos três.
    public Dante.Application.Agentes.ConfinamentoDeEscrita Confinamento() => new(EscritaAutorizada, RevisaoAutorizada);

    // Nulo: sandbox não composto (o comportamento de sempre).
    public static ComposicaoDoSandboxDeSo? DaConfiguracao(IConfiguration configuracao, string homeDoHost,
        ModoContencaoAgentes? modoDeContencao = null, bool? linux = null, Func<string, bool>? executavel = null)
    {
        ArgumentNullException.ThrowIfNull(configuracao);
        var secao = configuracao.GetSection(Secao);
        var habilitado = secao["Habilitado"];
        if (string.IsNullOrWhiteSpace(habilitado)) return null;
        if (!bool.TryParse(habilitado, out var ligado))
            throw new ArgumentException($"{Secao}:Habilitado inválido ({habilitado}); use true ou false.");
        if (!ligado) return null;

        if (!(linux ?? OperatingSystem.IsLinux()))
            throw new ArgumentException($"{Secao}:Habilitado exige Linux; o sandbox de SO não existe neste sistema.");
        var modo = modoDeContencao ?? OpcoesContencaoAgentes.DoAmbiente().Modo;
        if (modo != ModoContencaoAgentes.Estrito)
            throw new ArgumentException($"{Secao}:Habilitado exige a contenção estrita da AD-63 (DANTE_AGENT_CONTAINMENT_MODE " +
                "ausente ou strict); o modo compatibilidade nunca atende sandbox.");
        var opcoes = OpcoesSandboxDeSo.DaConfiguracao(secao, homeDoHost);
        var existe = executavel ?? Executavel;
        if (!existe(opcoes.Bubblewrap))
            throw new ArgumentException($"{Secao}: bubblewrap indisponível ({opcoes.Bubblewrap}).");
        if (opcoes.Provedores.Values.Any(perfil => perfil.Egress.Count > 0) && !existe(opcoes.Python))
            throw new ArgumentException($"{Secao}: Python da ponte de rede indisponível ({opcoes.Python}).");

        var revisores = Autorizados(secao, opcoes, "RevisaoAutorizada");
        // A revisão recebe o dante_coordenacao pela ponte (AD-105), que roda no Python mesmo sem egress.
        if (revisores.Count > 0 && !existe(opcoes.Python))
            throw new ArgumentException($"{Secao}: Python da ponte de ferramentas indisponível ({opcoes.Python}).");
        return new ComposicaoDoSandboxDeSo(opcoes, Autorizados(secao, opcoes, "EscritaAutorizada")) { RevisaoAutorizada = revisores };
    }

    private static List<AgentKind> Autorizados(IConfigurationSection secao, OpcoesSandboxDeSo opcoes, string chave)
    {
        var autorizados = new List<AgentKind>();
        foreach (var item in secao.GetSection(chave).GetChildren())
        {
            if (!Enum.TryParse<AgentKind>(item.Value, ignoreCase: false, out var agente) || !Enum.IsDefined(agente) ||
                item.Value != agente.ToString())
                throw new ArgumentException($"Provider desconhecido em {Secao}:{chave}: {item.Value}.");
            if (!opcoes.Provedores.ContainsKey(agente))
                throw new ArgumentException($"{Secao}:{chave} inclui {agente}, sem perfil em {Secao}:Provedores.");
            if (!autorizados.Contains(agente)) autorizados.Add(agente);
        }
        return autorizados;
    }

    private static bool Executavel(string caminho) =>
        OperatingSystem.IsLinux() && File.Exists(caminho) && (File.GetUnixFileMode(caminho) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute |
            UnixFileMode.OtherExecute)) != 0;
}
