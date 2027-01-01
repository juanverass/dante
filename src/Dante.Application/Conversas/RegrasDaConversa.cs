using Dante.Application.Agentes;
using Dante.Application.Comum;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Agentes;

namespace Dante.Application.Conversas;

// Limites e recusas da conversa individual persistente (#415, AD-122), os mesmos no caso de uso e no runtime do Worker.
public static class RegrasDaConversa
{
    // Resumo para uma sessão nova: as últimas mensagens, cada uma cortada, dentro de um total.
    public const int MensagensNoResumo = 20;
    public const int TamanhoMaximoNoResumo = 2_000;
    public const int TamanhoTotalDoResumo = 12_000;
    // Mensagem do dono: o limite do que vai a um turno.
    public const int TamanhoMaximoDaMensagemDoDono = 8_000;
    public const string ConteudoProtegido = "[conteúdo protegido]";

    public const string RecusaDeComando =
        "Mensagem não enviada: o Claude executaria texto iniciado por \"/\" como comando da própria CLI (como /clear ou " +
        "/compact) e mudaria a conversa sem o D.A.N.T.E. acompanhar. Reescreva sem a barra no início.";

    // O que torna uma mensagem do dono imprópria para um turno: vale para o texto recebido, antes de gravar, e para o texto
    // já gravado que um reenvio com a mesma chave recupera, antes de enviá-lo. Credencial primeiro: nada mais é lido dela.
    public static string? RecusaDaMensagemDoDono(string? texto)
    {
        if (texto is not null && ProtecaoDeSegredos.ContemSegredo(texto))
            return "Possível credencial na mensagem. Ela não foi gravada nem enviada ao agente.";
        if (string.IsNullOrWhiteSpace(texto)) return "A mensagem está vazia.";
        if (texto.Length > TamanhoMaximoDaMensagemDoDono)
            return $"A mensagem passa de {TamanhoMaximoDaMensagemDoDono} caracteres; nada foi gravado.";
        // O Claude executaria a mensagem iniciada por "/" como comando da própria CLI (AD-32), espaços à frente ignorados.
        if (PareceComando(texto)) return RecusaDeComando;
        return null;
    }

    // Texto de fora que segue adiante (resposta do agente a gravar, histórico que vai a uma sessão nova): inspecionado inteiro,
    // normalizado para o banco e cortado sem partir um par; cada forma é inspecionada, e qualquer suspeita troca tudo pelo
    // conteúdo protegido, sem mandar ou gravar nenhum pedaço.
    public static string ParaGravarOuProtegido(string texto, int maximo)
    {
        ArgumentNullException.ThrowIfNull(texto);
        if (ProtecaoDeSegredos.ContemSegredo(texto)) return ConteudoProtegido;
        var normalizado = TextoUnicode.Persistivel(texto);
        if (ProtecaoDeSegredos.ContemSegredo(normalizado)) return ConteudoProtegido;
        var cortado = TextoUnicode.Cortar(normalizado, maximo);
        return ProtecaoDeSegredos.ContemSegredo(cortado) ? ConteudoProtegido : cortado;
    }

    public static bool PareceComando(string texto) => texto.TrimStart().StartsWith('/');

    // O agente de uma conversa, conferido ao criar e a cada sessão nova, antes de qualquer processo: registrado, ativo, Claude
    // (a sessão é a de leitura isolada da AD-105, que o Codex não tem) e sem o Brain, porque o texto da conversa não vai ao
    // Brain. Nunca cai para outro agente.
    public static string? RecusaDoAgente(ResolucaoDeAgenteDto resolucao)
    {
        ArgumentNullException.ThrowIfNull(resolucao);
        if (!resolucao.Resolvido) return resolucao.Erro ?? $"O agente {resolucao.Handle} não está disponível.";
        if (resolucao.DriverEmbutido is not null || resolucao.Versao is not { } versao || resolucao.Agente is null)
            return $"O agente {resolucao.Handle} é embutido; uma conversa persistente é com um agente registrado.";
        if (versao.Configuracao.Driver != AgentKind.Claude)
            return $"O agente {resolucao.Handle} usa {versao.Configuracao.Driver}, que não tem a sessão de leitura isolada " +
                   "exigida pela conversa; use um agente Claude.";
        if (versao.Configuracao.PermiteFerramenta(FerramentaDoDante.Brain))
            return $"O agente {resolucao.Handle} tem o Brain concedido; o texto de uma conversa não vai ao Brain.";
        return null;
    }
}
