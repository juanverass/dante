using Dante.Domain.Comum;

namespace Dante.Domain.Automacao;

// Configuração congelada de uma rotina (AD-118), no padrão da VersaoDoGrupo (AD-69): imutável, e o banco recusa UPDATE
// e DELETE. Guarda o JSON canônico e o hash dele; projeto, destinatário e tipo do gatilho são repetidos em colunas só
// para consulta e precisam conferir com o JSON. Editar a rotina cria a versão seguinte, que só vale depois de ativada.
public sealed class VersaoDaRotina : EntidadeBase
{
    public const int TamanhoDoHash = 64;
    public const int TamanhoMaximoDaConfiguracao = 16000;

    private VersaoDaRotina()
    {
    }

    internal VersaoDaRotina(Rotina rotina, int numero, ConfiguracaoDaRotina configuracao, long idDoAutor, DateTimeOffset criadaEm)
    {
        ArgumentNullException.ThrowIfNull(rotina);
        ArgumentNullException.ThrowIfNull(configuracao);
        if (numero < 1) throw new ArgumentOutOfRangeException(nameof(numero), "Número da versão deve ser positivo.");
        var json = configuracao.JsonCanonico();
        if (json.Length > TamanhoMaximoDaConfiguracao)
            throw new ArgumentException("A configuração da rotina passa do tamanho máximo.", nameof(configuracao));
        IdRotina = rotina.Id;
        Numero = numero;
        Configuracao = json;
        HashDaConfiguracao = configuracao.Hash();
        IdProjetoOperacional = configuracao.IdProjetoOperacional;
        TipoDoDestinatario = configuracao.TipoDoDestinatario;
        IdDestinatario = configuracao.IdDestinatario;
        TipoDoGatilho = configuracao.Gatilho.Tipo;
        IdDoAutor = idDoAutor;
        CriadaEm = criadaEm;
    }

    public Guid IdRotina { get; private set; }
    public int Numero { get; private set; }
    // JSON canônico gravado (ConfiguracaoDaRotina.JsonCanonico).
    public string Configuracao { get; private set; } = "";
    public string HashDaConfiguracao { get; private set; } = "";
    public Guid IdProjetoOperacional { get; private set; }
    public TipoDeDestinatario TipoDoDestinatario { get; private set; }
    public Guid IdDestinatario { get; private set; }
    public TipoDeGatilho TipoDoGatilho { get; private set; }
    // Pessoa (id no canal) que criou esta versão.
    public long IdDoAutor { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }

    // Reconstrói a configuração gravada pelas validações atuais; nula se o conteúdo não passa mais nelas.
    public ConfiguracaoDaRotina? Ler()
    {
        try
        {
            return ConfiguracaoDaRotina.Ler(Configuracao);
        }
        catch (Exception exception) when (exception is ArgumentException or System.Text.Json.JsonException or
                                              InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    // Íntegra: o JSON gravado ainda é válido, tem o hash gravado e as colunas de consulta conferem com ele.
    public bool Integra => Ler() is { } configuracao && configuracao.Hash() == HashDaConfiguracao &&
        configuracao.IdProjetoOperacional == IdProjetoOperacional && configuracao.TipoDoDestinatario == TipoDoDestinatario &&
        configuracao.IdDestinatario == IdDestinatario && configuracao.Gatilho.Tipo == TipoDoGatilho;
}
