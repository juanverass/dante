using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Grupos;
using Dante.Application.Supervisao;

namespace Dante.Cli.Cadastro;

// Arquivo de entrada inválido (#373): o texto é fixo e cita só o caminho JSON do problema, nunca o conteúdo. Sai com
// UsoInvalido (2), antes de qualquer conexão com o banco.
public sealed class EntradaDoCadastroInvalidaException(string motivo) : Exception(motivo);

// Leitura do JSON de dante cadastro agente/grupo criar (#373). O arquivo espelha os DTOs da Application
// (ConfiguracaoDoAgenteDto, ConfiguracaoDoGrupoDto) e é lido de forma estrita: arquivo regular de até 64 KiB, membro
// desconhecido recusado (inclusive autor, banco ou credencial: o autor vem de --autor e a conexão, do ambiente), null em
// propriedade não anulável recusado, enum só pelo nome (nunca pelo número). Nenhuma regra de domínio é aplicada aqui:
// a validação é a do AppService, como no Telegram.
public static class EntradaDoCadastro
{
    public const int TamanhoMaximo = 64 * 1024;

    public static NovoAgenteDto Agente(string caminho, long idDoAutor)
    {
        var conteudo = Conteudo(caminho);
        return Interpretar(() => CadastroEmJson.Agente(conteudo, idDoAutor));
    }

    public static NovoGrupoDto Grupo(string caminho, long idDoAutor)
    {
        var conteudo = Conteudo(caminho);
        return Interpretar(() => CadastroEmJson.Grupo(conteudo, idDoAutor));
    }

    // Modelo ou esforço informados fazem o catálogo do driver ser consultado ao salvar (processo efêmero da CLI, sem
    // turno). A CLI avisa antes; sem os dois, o padrão do driver é usado e nenhum processo é iniciado.
    public static bool ConsultaOCatalogo(NovoAgenteDto agente) =>
        agente.Configuracao.Modelo is not null || agente.Configuracao.Esforco is not null;

    private static byte[] Conteudo(string caminho)
    {
        byte[] conteudo;
        try
        {
            var info = new FileInfo(caminho);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.Directory) != 0)
                throw new EntradaDoCadastroInvalidaException("--arquivo precisa ser um arquivo regular existente (não link).");
            if (info.Length > TamanhoMaximo)
                throw new EntradaDoCadastroInvalidaException($"--arquivo maior que {TamanhoMaximo / 1024} KiB.");
            using var fluxo = new FileStream(caminho, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, Options = FileOptions.SequentialScan
            });
            if (fluxo.Length > TamanhoMaximo)
                throw new EntradaDoCadastroInvalidaException($"--arquivo maior que {TamanhoMaximo / 1024} KiB.");
            conteudo = new byte[fluxo.Length];
            fluxo.ReadExactly(conteudo);
        }
        catch (Exception erro) when (erro is IOException or UnauthorizedAccessException or ArgumentException
                                         or NotSupportedException)
        {
            throw new EntradaDoCadastroInvalidaException("--arquivo não pôde ser lido.");
        }
        return conteudo;
    }

    private static T Interpretar<T>(Func<T> leitura)
    {
        try
        {
            return leitura();
        }
        catch (InvalidDataException)
        {
            throw new EntradaDoCadastroInvalidaException("--arquivo vazio: esperado um objeto JSON.");
        }
        catch (JsonException erro)
        {
            // Path é o caminho JSON ($.configuracao.driver), nunca o valor lido.
            throw new EntradaDoCadastroInvalidaException(erro.Path is { Length: > 1 } caminhoJson
                ? $"--arquivo inválido em {caminhoJson}: membro desconhecido, nulo, tipo ou valor fora do contrato."
                : "--arquivo não é um JSON válido para este cadastro.");
        }
        // ArgumentException de um construtor do domínio (passo do roteiro, política de continuidade) não é tratada aqui:
        // é recusa de regra e segue para o mapeamento do cadastro, com a mensagem do domínio.
        catch (Exception erro) when (erro is NotSupportedException or InvalidOperationException)
        {
            throw new EntradaDoCadastroInvalidaException("--arquivo não é um JSON válido para este cadastro.");
        }
    }
}
