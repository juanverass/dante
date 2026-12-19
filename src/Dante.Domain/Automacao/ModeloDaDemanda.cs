namespace Dante.Domain.Automacao;

// O texto da demanda que cada ocorrência cria (AD-118). Normalizado e limitado por ConfiguracaoDaRotina; a recusa de
// credencial é da Application, que conhece a proteção de segredos.
public sealed record ModeloDaDemanda(string Titulo, string Instrucoes);
