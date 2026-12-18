namespace Dante.Application.Execucoes;

// Erro de um passo de escrita que diz respeito à sessão, não ao trabalho (#450, AD-142): o processo da CLI acabou no meio do turno (o
// prazo do sandbox o encerra com o código 143) ou a credencial do host ficou curta para abrir a próxima sessão do passo. Lista
// fechada: recusa de perímetro, worktree inválida, versão adulterada e qualquer texto desconhecido continuam falha definitiva. Limite
// do provider tem tratamento próprio (continuidade e conta).
public static class FimDeSessaoRecuperavel
{
    private static readonly string[] Textos =
    [
        "encerrou inesperadamente", "Turno interrompido.", "O access token do Claude vence em"
    ];

    public static bool Parece(string? erro) =>
        erro is not null && !ErroDeLimiteDoProvedor.Parece(erro) && Textos.Any(t => erro.Contains(t, StringComparison.Ordinal));
}
