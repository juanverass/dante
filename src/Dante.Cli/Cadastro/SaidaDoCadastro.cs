using System.Text.Json;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Application.Grupos;

namespace Dante.Cli.Cadastro;

// Saída de dante cadastro (#373): texto para pessoas e JSON estável (formato dante.cadastro/v1) para scripts. Só dados
// do cadastro e o destino host:porta/database; nunca a conexão, o ID do autor ou a configuração do host. O hash completo
// da versão criada aparece porque a ativação é a confirmação humana dele (GrupoDeAgentes.Ativar).
internal static class SaidaDoCadastro
{
    public const string Formato = "dante.cadastro/v1";
    private static readonly JsonSerializerOptions Indentado = new() { WriteIndented = true };

    public static void AgenteCriado(TextWriter saida, DestinoDoCadastro destino, AgenteDto agente, bool json)
    {
        if (json)
        {
            Escrever(saida, "agente-criar", destino, new JsonObject { ["agente"] = Agente(agente) });
            return;
        }
        var versao = agente.VersaoAtual;
        saida.WriteLine($"Agente {agente.Handle} criado em {destino}.");
        saida.WriteLine($"  versão {versao?.Numero}, hash {versao?.HashDaConfiguracao}");
        saida.WriteLine($"  driver {versao?.Configuracao.Driver}, modelo {versao?.Configuracao.Modelo ?? "padrão do driver"}, " +
                        $"escrita {(versao?.Configuracao.PodeEscrever == true ? "sim" : "não")}");
    }

    public static void GrupoCriado(TextWriter saida, DestinoDoCadastro destino, GrupoDeAgentesDto grupo, bool json)
    {
        var versao = grupo.VersaoAtual;
        if (json)
        {
            Escrever(saida, "grupo-criar", destino, new JsonObject { ["grupo"] = Grupo(grupo) });
            return;
        }
        saida.WriteLine($"Grupo {grupo.Nome} criado em {destino}: versão {versao?.Numero}, NÃO ativada.");
        saida.WriteLine($"  hash {versao?.HashDaConfiguracao}");
        foreach (var participante in versao?.Participantes ?? [])
            saida.WriteLine($"  {participante.Papel}: {participante.Handle}, escrita {(participante.PodeEscrever ? "sim" : "não")}");
        if (versao is not null)
            saida.WriteLine($"Para ativar, confira o hash e rode: dante cadastro grupo ativar {grupo.Nome} --versao " +
                            $"{versao.Numero} --hash {Prefixo(versao.HashDaConfiguracao)} --autor <apelido> --banco {destino}");
    }

    public static void GrupoAtivado(TextWriter saida, DestinoDoCadastro destino, GrupoDeAgentesDto grupo, bool json)
    {
        if (json)
        {
            Escrever(saida, "grupo-ativar", destino, new JsonObject { ["grupo"] = Grupo(grupo) });
            return;
        }
        saida.WriteLine($"Grupo {grupo.Nome}: versão {grupo.NumeroDaVersaoAtiva} ativada em {destino}.");
        saida.WriteLine($"  hash {grupo.VersaoAtiva?.HashDaConfiguracao}");
    }

    public static void Listagem(TextWriter saida, DestinoDoCadastro destino, IReadOnlyList<AgenteDto> agentes,
        IReadOnlyList<GrupoDeAgentesDto> grupos, bool json)
    {
        if (json)
        {
            Escrever(saida, "listar", destino, new JsonObject
            {
                ["agentes"] = new JsonArray(agentes.Select(Agente).ToArray<JsonNode?>()),
                ["grupos"] = new JsonArray(grupos.Select(Grupo).ToArray<JsonNode?>())
            });
            return;
        }
        saida.WriteLine($"Cadastro em {destino}");
        saida.WriteLine($"Agentes ({agentes.Count}):");
        foreach (var agente in agentes)
        {
            if (agente.Embutido)
            {
                saida.WriteLine($"  {agente.Handle} — embutido ({agente.DriverEmbutido})");
                continue;
            }
            var versao = agente.VersaoAtual;
            saida.WriteLine($"  {agente.Handle} — {agente.Estado}, v{versao?.Numero} {Prefixo(versao?.HashDaConfiguracao)}, " +
                            $"{versao?.Configuracao.Driver}, escrita {(versao?.Configuracao.PodeEscrever == true ? "sim" : "não")}");
        }
        saida.WriteLine($"Grupos ({grupos.Count}):");
        foreach (var grupo in grupos)
        {
            var ativa = grupo.NumeroDaVersaoAtiva is { } numero
                ? $"ativa v{numero} {Prefixo(grupo.VersaoAtiva?.HashDaConfiguracao)}"
                : "nenhuma versão ativa";
            saida.WriteLine($"  {grupo.Nome} — {grupo.Estado}, atual v{grupo.NumeroDaVersaoAtual} " +
                            $"{Prefixo(grupo.VersaoAtual?.HashDaConfiguracao)}, {ativa}");
        }
    }

    private static JsonObject Agente(AgenteDto agente) => new()
    {
        ["handle"] = agente.Handle,
        ["estado"] = agente.Estado.ToString(),
        ["embutido"] = agente.Embutido,
        ["driver"] = (agente.VersaoAtual?.Configuracao.Driver ?? agente.DriverEmbutido)?.ToString(),
        ["versao"] = agente.VersaoAtual?.Numero,
        ["hash"] = agente.VersaoAtual?.HashDaConfiguracao,
        ["modelo"] = agente.VersaoAtual?.Configuracao.Modelo,
        ["podeEscrever"] = agente.VersaoAtual?.Configuracao.PodeEscrever
    };

    private static JsonObject Grupo(GrupoDeAgentesDto grupo) => new()
    {
        ["nome"] = grupo.Nome,
        ["estado"] = grupo.Estado.ToString(),
        ["versaoAtual"] = Versao(grupo.VersaoAtual),
        ["versaoAtiva"] = Versao(grupo.VersaoAtiva)
    };

    private static JsonObject? Versao(VersaoDoGrupoDto? versao) => versao is null ? null : new JsonObject
    {
        ["numero"] = versao.Numero,
        ["hash"] = versao.HashDaConfiguracao,
        ["integra"] = versao.Integra,
        ["participantes"] = new JsonArray(versao.Participantes.Select(p => (JsonNode?)new JsonObject
        {
            ["papel"] = p.Papel, ["handle"] = p.Handle, ["podeEscrever"] = p.PodeEscrever
        }).ToArray())
    };

    private static void Escrever(TextWriter saida, string operacao, DestinoDoCadastro destino, JsonObject dados)
    {
        var raiz = new JsonObject { ["formato"] = Formato, ["operacao"] = operacao, ["banco"] = destino.ToString() };
        foreach (var (chave, valor) in dados.ToArray())
        {
            dados.Remove(chave);
            raiz[chave] = valor;
        }
        saida.WriteLine(raiz.ToJsonString(Indentado));
    }

    private static string Prefixo(string? hash) => hash is { Length: >= 12 } ? hash[..12] : hash ?? "-";
}
