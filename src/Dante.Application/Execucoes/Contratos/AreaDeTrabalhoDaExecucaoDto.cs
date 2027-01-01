namespace Dante.Application.Execucoes;

// Área de trabalho de uma execução sem repositório (#414, AD-107): um diretório próprio da execução, fora de qualquer
// repositório e do workspace geral, gravável só pelo sandbox de SO. Caminho é o diretório do host montado gravável no
// sandbox; Entradas são as áreas de execuções anteriores declaradas como entrada, montadas só leitura. O estado é lido do
// disco no preparo, nunca informado pelo agente.
public sealed record AreaDeTrabalhoDaExecucaoDto(Guid IdExecucao, string Caminho, EstadoDaAreaDeTrabalho Estado,
    IReadOnlyList<string> Entradas, string? Motivo = null)
{
    // Cópia própria e somente leitura, feita na construção e em todo with: quem montou o DTO e alterar depois a coleção
    // dele não muda o que foi conferido, ocupado ou montado.
    private readonly IReadOnlyList<string> entradas = ColecaoFixa.Copiar(Entradas);

    public IReadOnlyList<string> Entradas
    {
        get => entradas;
        init => entradas = ColecaoFixa.Copiar(value);
    }
}

// Pronta: a escrita pode começar. EmUso: outra sessão segura a área agora. Interrompida: uma escrita anterior não terminou
// (Worker derrubado, turno que falhou ou foi cancelado); o conteúdo fica preservado e só continua com a confirmação do dono.
// AcimaDoLimite: a área passa do limite de espaço ou de arquivos.
public enum EstadoDaAreaDeTrabalho { Pronta, EmUso, Interrompida, AcimaDoLimite }

// Cópia imutável de uma coleção recebida (#414, AD-107): o que se confere é o que se usa depois, mesmo que quem entregou a
// coleção a altere no meio (durante uma consulta assíncrona, por exemplo).
internal static class ColecaoFixa
{
    internal static IReadOnlyList<T> Copiar<T>(IReadOnlyList<T> colecao)
    {
        ArgumentNullException.ThrowIfNull(colecao);
        return Array.AsReadOnly(colecao.ToArray());
    }
}
