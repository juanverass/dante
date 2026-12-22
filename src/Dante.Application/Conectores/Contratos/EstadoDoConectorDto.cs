namespace Dante.Application.Conectores;

// Estado de um conector para consulta (#404). Mostra a referência da credencial (secret://host/NOME), se ela está
// definida no host e o destino declarado; nunca o valor da credencial nem texto devolvido pelo servidor (nem nome de
// ferramenta não declarada).
public sealed record EstadoDoConectorDto
{
    public required string Id { get; init; }
    public required SituacaoDoConector Situacao { get; init; }
    public string? Motivo { get; init; }
    public string? HashDoArquivo { get; init; }
    public int? Versao { get; init; }
    public TransporteDoConector? Transporte { get; init; }
    public string? Destino { get; init; }
    public string? ReferenciaDaCredencial { get; init; }
    public bool? CredencialDefinida { get; init; }
    public IReadOnlyList<FerramentaDoConectorDto> Ferramentas { get; init; } = [];

    // Quantas ferramentas o servidor anunciou sem declaração no host. Os nomes delas são texto do servidor e não aparecem.
    public int? FerramentasNaoDeclaradas { get; init; }

    public IEnumerable<string> FerramentasDisponiveis => Situacao == SituacaoDoConector.Disponivel
        ? Ferramentas.Where(f => f.Situacao == SituacaoDaFerramenta.Disponivel).Select(f => f.Nome)
        : [];
}
