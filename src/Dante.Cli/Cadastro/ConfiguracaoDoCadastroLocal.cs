using System.Globalization;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Dante.Cli.Cadastro;

// Recusa de configuração do cadastro local (#373): o texto é fixo da CLI e nunca carrega valor de configuração,
// conexão, ID de autor ou allowlist. Sai com ConfiguracaoInvalida (4), antes de qualquer conexão com o banco.
public sealed class CadastroLocalRecusadoException(string motivo) : Exception(motivo);

// Destino confirmado do cadastro: host, porta e database, sem usuário nem senha. É o que vai para a auditoria e a saída.
public sealed record DestinoDoCadastro(string Host, int Porta, string Database)
{
    public override string ToString() => $"{Host}:{Porta.ToString(CultureInfo.InvariantCulture)}/{Database}";
}

// Autor escolhido por --autor: o apelido público e o ID que o domínio grava em id_do_autor.
public sealed record AutorDoCadastro(string Apelido, long Id);

// Conferências do cadastro local antes de compor qualquer serviço (#373, DA1 e DA4 da #373):
// * conexão: só ConnectionStrings__Dante do ambiente do processo. A mesma chave num appsettings.json é recusada, e o
//   valor nunca vem de argumento nem do JSON de entrada;
// * destino: --banco host:porta/database tem de ser exatamente o da conexão e constar de CadastroLocal:BancosPermitidos
//   (vazia recusa tudo). A porta 5432 do banco canônico é recusada mesmo se permitida por engano; socket Unix e mais de
//   um host também, porque o destino deixaria de ser verificável;
// * autor: --autor é um apelido de CadastroLocal:Autores:<apelido>:Id, e esse ID precisa estar em
//   CadastroLocal:ProprietariosPermitidos. Instalações anteriores podem continuar usando Telegram:AllowedUserIds
//   quando a chave local estiver ausente. Uma lista malformada não autoriza ninguém. Nada é derivado do login do SO ou do GitHub, e
//   nenhuma mensagem mostra IDs ou o conteúdo das allowlists.
public static class ConfiguracaoDoCadastroLocal
{
    public const string ChaveDaConexao = "ConnectionStrings:Dante";
    public const string ChaveDosBancos = "CadastroLocal:BancosPermitidos";
    public const string SecaoDosAutores = "CadastroLocal:Autores";
    public const string ChaveDoProprietario = "CadastroLocal:ProprietariosPermitidos";
    private const string ChaveLegadaDoProprietario = "Telegram:AllowedUserIds";
    public const int PortaDoBancoCanonico = 5432;

    public static DestinoDoCadastro LerDestino(string banco)
    {
        var barra = banco.IndexOf('/');
        var doisPontos = barra < 0 ? -1 : banco.LastIndexOf(':', barra);
        if (barra <= 0 || doisPontos <= 0 || barra == banco.Length - 1 ||
            !int.TryParse(banco.AsSpan(doisPontos + 1, barra - doisPontos - 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var porta) || porta is < 1 or > 65535)
            throw new CadastroLocalRecusadoException("--banco inválida: use host:porta/database (como 127.0.0.1:55434/dante_lab_e4).");
        return new DestinoDoCadastro(banco[..doisPontos].Trim().ToLowerInvariant(), porta, banco[(barra + 1)..].Trim());
    }

    // A conexão do ambiente, conferida contra --banco e a allowlist. Devolve a string para compor os serviços.
    public static string ConferirConexao(IConfiguration ambiente, IConfiguration arquivo, DestinoDoCadastro pedido)
    {
        if (!string.IsNullOrWhiteSpace(arquivo[ChaveDaConexao]))
            throw new CadastroLocalRecusadoException("o appsettings.json da CLI traz ConnectionStrings:Dante; no cadastro a " +
                "conexão vem só do ambiente do processo (ConnectionStrings__Dante). Nada foi lido.");
        if (pedido.Porta == PortaDoBancoCanonico)
            throw new CadastroLocalRecusadoException("a porta 5432 é a do banco canônico, recusada pelo cadastro local nesta " +
                "versão. Nada foi lido.");
        var conexao = ambiente[ChaveDaConexao];
        if (string.IsNullOrWhiteSpace(conexao))
            throw new CadastroLocalRecusadoException("ConnectionStrings__Dante não está no ambiente do processo. Nada foi lido.");

        DestinoDoCadastro real;
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(conexao);
            var host = builder.Host?.Trim() ?? "";
            if (host.Length == 0 || host.Contains(',') || host.StartsWith('/') || string.IsNullOrWhiteSpace(builder.Database))
                throw new CadastroLocalRecusadoException("ConnectionStrings__Dante não tem um destino verificável (um host TCP, " +
                    "uma porta e um database). Nada foi lido.");
            real = new DestinoDoCadastro(host.ToLowerInvariant(), builder.Port, builder.Database.Trim());
        }
        catch (Exception erro) when (erro is ArgumentException or FormatException or KeyNotFoundException)
        {
            throw new CadastroLocalRecusadoException("ConnectionStrings__Dante malformada. Nada foi lido.");
        }

        if (real.Porta == PortaDoBancoCanonico)
            throw new CadastroLocalRecusadoException("ConnectionStrings__Dante aponta para a porta 5432 do banco canônico, " +
                "recusada pelo cadastro local nesta versão. Nada foi lido.");
        if (real != pedido)
            throw new CadastroLocalRecusadoException("--banco não confere com o destino de ConnectionStrings__Dante. Nada foi lido.");
        var permitidos = (ambiente[ChaveDosBancos] ?? arquivo[ChaveDosBancos] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!permitidos.Any(item => TentarDestino(item) == pedido))
            throw new CadastroLocalRecusadoException($"o destino não está em {ChaveDosBancos}. Nada foi lido.");
        return conexao;
    }

    public static AutorDoCadastro ConferirAutor(IConfiguration configuracao, string apelido)
    {
        var secao = configuracao.GetSection(SecaoDosAutores);
        var autores = secao.GetChildren().ToArray();
        if (autores.Length == 0)
            throw new CadastroLocalRecusadoException($"nenhum autor em {SecaoDosAutores}; declare o apelido e o ID do " +
                "proprietário na configuração local. Nada foi lido.");
        var escolhido = autores.Where(item => string.Equals(item.Key, apelido, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (escolhido.Length != 1)
            throw new CadastroLocalRecusadoException($"--autor não está em {SecaoDosAutores}. Nada foi lido.");
        if (!long.TryParse(escolhido[0]["Id"], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new CadastroLocalRecusadoException($"o autor escolhido não tem Id numérico positivo em {SecaoDosAutores}. " +
                "Nada foi lido.");
        var chave = configuracao[ChaveDoProprietario] is null ? ChaveLegadaDoProprietario : ChaveDoProprietario;
        if (!Proprietarios(configuracao[chave]).Contains(id))
            throw new CadastroLocalRecusadoException("não foi possível conferir o autor na allowlist do proprietário " +
                $"({chave}): ausente, malformada ou sem esse ID. Nada foi lido.");
        return new AutorDoCadastro(escolhido[0].Key, id);
    }

    // Mesma leitura do TelegramUserAuthorizer do Worker: qualquer entrada malformada esvazia a allowlist.
    private static HashSet<long> Proprietarios(string? valor)
    {
        var ids = new HashSet<long>();
        if (string.IsNullOrWhiteSpace(valor)) return ids;
        foreach (var entrada in valor.Split(','))
        {
            if (!long.TryParse(entrada.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                return [];
            ids.Add(id);
        }
        return ids;
    }

    private static DestinoDoCadastro? TentarDestino(string valor)
    {
        try
        {
            return LerDestino(valor);
        }
        catch (CadastroLocalRecusadoException)
        {
            return null;
        }
    }
}
