using System.Globalization;
using Dante.Application.Artefatos;
using Dante.Application.Execucoes;
using Dante.Worker.Execucoes;

namespace Dante.Worker.Telegram;

// Resposta do /artefatos: texto, ou um artefato conferido para enviar como documento ao dono.
public sealed record RespostaDeArtefatos(string? Texto, ConteudoDoArtefatoDto? Arquivo = null);

// Adapter de entrada dos artefatos versionados (#425, AD-109): interpreta /artefatos, chama o caso de uso da Application
// num escopo próprio e formata. Dono, hash, versões e limpeza são da Application; artefato de outro dono é respondido como
// inexistente. Só existe com o ledger habilitado.
public sealed class TelegramArtefatos(IServiceScopeFactory escopos, ILogger<TelegramArtefatos> logger,
    IdentidadesDoHost? identidades = null, TimeProvider? relogio = null)
{
    public const string Desabilitado =
        "Artefatos não estão habilitados neste Worker (dependem do ledger de execuções).";
    public const string Indisponivel = "Artefatos indisponíveis (banco de dados). Tente novamente.";
    public const string SoNoPrivado =
        "/artefatos só responde no chat privado com o bot; nada foi consultado nem enviado aqui.";
    internal const string Uso = "Uso: /artefatos <E…> | /artefatos <E…> <nome> | /artefatos enviar <E…> <nome> [versão] | " +
        "/artefatos comparar <E…> <nome> <versão> <versão> | /artefatos limpar <dias> [confirmar]";
    private const int LimiteDaMensagem = 3900;

    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    private ProprietarioDaExecucao Dono(long idDoUsuario) =>
        (identidades ?? IdentidadesDoHost.Nenhuma).Resolver(LedgerChannel.Telegram, idDoUsuario);

    public async Task<RespostaDeArtefatos> AtenderAsync(long idDoUsuario, string argumentos, CancellationToken cancellationToken)
    {
        var partes = argumentos.Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (partes.Length == 0) return new(Uso);
        var dono = Dono(idDoUsuario);
        var acao = partes[0].ToLowerInvariant();
        try
        {
            await using var escopo = escopos.CreateAsyncScope();
            var artefatos = escopo.ServiceProvider.GetRequiredService<IArtefatosAppService>();
            switch (acao)
            {
                case "enviar" when partes.Length is 3 or 4:
                {
                    int? versao = null;
                    if (partes.Length == 4)
                    {
                        if (Versao(partes[3]) is not { } numero) return new(Uso);
                        versao = numero;
                    }
                    var lido = await artefatos.LerAsync(dono, partes[1], partes[2], versao, cancellationToken);
                    return new($"Enviando {lido.Artefato.Nome} v{lido.Artefato.Versao} de {lido.Artefato.Execucao} " +
                        $"(SHA-256 {lido.Artefato.Sha256[..12]}).", lido);
                }
                case "comparar" when partes.Length == 5:
                {
                    if (Versao(partes[3]) is not { } de || Versao(partes[4]) is not { } para) return new(Uso);
                    var comparacao = await artefatos.CompararAsync(dono, partes[1], partes[2], de, para, cancellationToken);
                    return new(Comparacao(comparacao));
                }
                case "limpar" when partes.Length is 2 or 3:
                {
                    if (!int.TryParse(partes[1], NumberStyles.None, CultureInfo.InvariantCulture, out var dias) || dias < 1 ||
                        (partes.Length == 3 && !partes[2].Equals("confirmar", StringComparison.OrdinalIgnoreCase)))
                        return new(Uso);
                    var aplicar = partes.Length == 3;
                    var limpeza = await artefatos.LimparAsync(dono, relogio.GetUtcNow().AddDays(-dias), aplicar,
                        cancellationToken);
                    return new(limpeza.Aplicada
                        ? $"Limpeza feita: {limpeza.Versoes} versão(ões) e {limpeza.Conteudos} conteúdo(s) apagados."
                        : $"A limpeza apagaria {limpeza.Versoes} versão(ões) de execuções encerradas há mais de {dias} dia(s) " +
                          $"e {limpeza.Conteudos} conteúdo(s) sem referência. Para apagar: /artefatos limpar {dias} confirmar");
                }
                case "enviar" or "comparar" or "limpar":
                    return new(Uso);
            }
            if (partes.Length == 1)
            {
                var lista = await artefatos.ListarAsync(dono, partes[0], cancellationToken);
                return new(lista.Count == 0 ? $"Nenhum artefato em {partes[0].ToUpperInvariant()}."
                    : $"Artefatos de {lista[0].Execucao}:\n" + string.Join('\n', lista.Select(a =>
                        $"{a.Nome} v{a.Versao} · {Tamanho(a.Tamanho)} · {a.Sha256[..12]}")) +
                      "\nVersões: /artefatos <E…> <nome>");
            }
            if (partes.Length == 2)
            {
                var versoes = await artefatos.ListarVersoesAsync(dono, partes[0], partes[1], cancellationToken);
                return new($"{versoes[0].Nome} em {versoes[0].Execucao}:\n" + string.Join('\n', versoes.Select(a =>
                    $"v{a.Versao} · {Tamanho(a.Tamanho)} · {a.Sha256[..12]} · S{a.Sessao} · " +
                    a.CriadoEm.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC")));
            }
            return new(Uso);
        }
        catch (InvalidOperationException exception)
        {
            // Recusas do caso de uso: não encontrado, conteúdo alterado ou ausente, comparação grande demais.
            return new(exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Consulta de artefatos falhou ({ErrorType}).", exception.GetType().Name);
            return new(Indisponivel);
        }
    }

    private static int? Versao(string texto)
    {
        if (texto.StartsWith('v') || texto.StartsWith('V')) texto = texto[1..];
        return int.TryParse(texto, NumberStyles.None, CultureInfo.InvariantCulture, out var numero) && numero > 0 ? numero : null;
    }

    private static string Comparacao(ComparacaoDeArtefatoDto comparacao)
    {
        var cabecalho = $"{comparacao.De.Nome} em {comparacao.De.Execucao}: v{comparacao.De.Versao} → v{comparacao.Para.Versao}\n";
        // A igualdade vem do caso de uso, decidida sobre a diferença inteira, nunca sobre as linhas mostradas.
        var corpo = !comparacao.Iguais ? string.Join('\n', comparacao.Linhas)
            : comparacao.MesmoConteudo ? "(sem diferenças)"
            : "(sem diferenças nas linhas; os textos diferem só nos fins de linha)";
        var texto = cabecalho + corpo;
        if (texto.Length > LimiteDaMensagem) return texto[..LimiteDaMensagem] + "\n… (cortado; envie as versões para ver tudo)";
        return comparacao.Cortada ? texto + "\n… (cortado)" : texto;
    }

    private static string Tamanho(long bytes) => bytes < 1024
        ? $"{bytes} B" : $"{(bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture)} KiB";
}
