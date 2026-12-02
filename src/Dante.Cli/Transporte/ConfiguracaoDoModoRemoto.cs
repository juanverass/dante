namespace Dante.Cli.Transporte;

// Configuração do modo remoto (#362, AD-87), só por variáveis de ambiente do usuário (nunca argumento: nada de segredo
// na linha de comando, e a URL fica fixa por máquina):
// * DANTE_MODO: local | remoto, quando --modo não é informada;
// * DANTE_REMOTO_URL: endereço base do host. https:// sempre; http:// só para loopback (um túnel local). Sem usuário e
//   senha embutidos, query ou fragmento;
// * DANTE_REMOTO_TOKEN_ARQUIVO: escolhe explicitamente um arquivo como cofre da credencial, em qualquer sistema.
// Sem ela, o cofre é o do sistema: Gerenciador de Credenciais no Windows (credencial genérica "dante-cli", protegida pela
// DPAPI do usuário) e ${XDG_CONFIG_HOME:-~/.config}/dante/token-remoto (600) no Linux e no macOS. Uma origem por
// execução: se ela não tem a credencial, a CLI falha; nunca procura em outra.
public static class ConfiguracaoDoModoRemoto
{
    public const string VariavelDoModo = "DANTE_MODO";
    public const string VariavelDaUrl = "DANTE_REMOTO_URL";
    public const string VariavelDoArquivo = "DANTE_REMOTO_TOKEN_ARQUIVO";
    public const string AlvoNoWindows = "dante-cli";

    public static Uri LerEndereco(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor) || !Uri.TryCreate(valor.Trim(), UriKind.Absolute, out var endereco))
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.ConfiguracaoInvalida);
        var seguro = endereco.Scheme == Uri.UriSchemeHttps || (endereco.Scheme == Uri.UriSchemeHttp && endereco.IsLoopback);
        if (!seguro || endereco.UserInfo.Length > 0 || endereco.Query.Length > 0 || endereco.Fragment.Length > 0)
            throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.ConfiguracaoInvalida);
        // O caminho base (um prefixo de proxy) é preservado; a rota do endpoint é relativa a ele.
        return endereco.AbsolutePath.EndsWith('/') ? endereco : new Uri(endereco.AbsoluteUri + "/");
    }

    public static ICofreDaCredencialRemota Cofre(Func<string, string?> ambiente)
    {
        ArgumentNullException.ThrowIfNull(ambiente);
        if (ambiente(VariavelDoArquivo) is { Length: > 0 } arquivo)
        {
            if (!Path.IsPathFullyQualified(arquivo))
                throw new FalhaDoModoRemotoException(FalhaDoModoRemoto.ConfiguracaoInvalida, VariavelDoArquivo);
            return new CofreEmArquivo(arquivo, $"o arquivo indicado em {VariavelDoArquivo}");
        }
        if (OperatingSystem.IsWindows())
            return new GerenciadorDeCredenciaisDoWindows(AlvoNoWindows);
        var configuracao = ambiente("XDG_CONFIG_HOME") is { Length: > 0 } xdg && Path.IsPathFullyQualified(xdg)
            ? xdg
            : Path.Combine(ambiente("HOME") is { Length: > 0 } home ? home
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return new CofreEmArquivo(Path.Combine(configuracao, "dante", "token-remoto"),
            "~/.config/dante/token-remoto (ou $XDG_CONFIG_HOME/dante/token-remoto)");
    }
}
