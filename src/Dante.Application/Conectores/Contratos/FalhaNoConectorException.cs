namespace Dante.Application.Conectores;

// Falha ao conversar com um conector (#404), com mensagem escrita pelo D.A.N.T.E.: nunca carrega texto do servidor,
// credencial, cabeçalho, argumento nem saída do processo, porque tudo isso pode conter a credencial.
public sealed class FalhaNoConectorException(string message) : Exception(message);
