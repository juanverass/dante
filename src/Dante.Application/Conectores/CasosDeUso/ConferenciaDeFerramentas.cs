namespace Dante.Application.Conectores;

// Conferência do que o servidor anunciou contra o que o host declarou (#404). Nega o desconhecido: só fica disponível a
// ferramenta declarada, anunciada com o mesmo nome exato e com o mesmo hash do inputSchema canônico. Uma mudança de
// schema no servidor desliga aquela ferramenta até o dono do host revisar e atualizar a declaração.
//
// O resultado só nomeia ferramentas declaradas pelo dono do host. Um nome anunciado pelo servidor e não declarado é
// texto do servidor, que não é confiável (pode carregar a credencial ecoada): entra apenas na contagem, nunca no estado.
internal static class ConferenciaDeFerramentas
{
    internal static ResultadoDaConferencia Conferir(IReadOnlyList<FerramentaDeclarada> declaradas,
        IReadOnlyList<FerramentaOferecida> oferecidas)
    {
        // Nome anunciado duas vezes é ambíguo: nenhuma das versões é aceita.
        var porNome = oferecidas.GroupBy(f => f.Nome, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single().HashDoSchema : null, StringComparer.Ordinal);
        var resultado = declaradas.Select(declarada => new FerramentaDoConectorDto(declarada.Nome, declarada.Risco,
            !porNome.TryGetValue(declarada.Nome, out var hash) ? SituacaoDaFerramenta.AusenteNoServidor
            : string.Equals(hash, declarada.HashDoSchema, StringComparison.Ordinal) ? SituacaoDaFerramenta.Disponivel
            : SituacaoDaFerramenta.SchemaDivergente)).ToArray();
        var nomesDeclarados = declaradas.Select(d => d.Nome).ToHashSet(StringComparer.Ordinal);
        return new(resultado, porNome.Keys.Count(nome => !nomesDeclarados.Contains(nome)));
    }
}

internal sealed record ResultadoDaConferencia(IReadOnlyList<FerramentaDoConectorDto> Declaradas, int NaoDeclaradas);
