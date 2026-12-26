using Dante.Worker.Sessions;

namespace Dante.Worker.Brain;

internal static class ContratoDoBrainParaAgentes
{
    internal const string RegraDaConfirmacao = "Conclusões do agente permanecem Inferido, mesmo após autorização de registro no Telegram. " +
        "Não ofereça confirmar ou promover esses mesmos registros a fatos confirmados.";
    internal const string Instrucoes = """
        O Brain é a capacidade interna de conhecimento do D.A.N.T.E., oferecida pelo servidor MCP dante_brain.
        Pedidos para criar, atualizar, consultar ou consolidar conhecimento no Brain usam essa capacidade interna.
        Nunca procure o Brain em plugins, connectors, aplicativos externos ou busca de ferramentas externas;
        nunca peça instalação de plugin ou URL de acesso ao Brain.
        Use brain_obter_escopo para verificar o espaço/projeto autorizado e brain_buscar_conhecimento para consultar
        conhecimentos e possíveis duplicidades. O escopo Brain é independente do diretório de execução:
        investigar outro repositório não muda o espaço/projeto nem concede acesso a ele.
        A primeira tentativa lexical exige todos os termos. Se vazia, uma consulta simples pode receber uma segunda
        tentativa com vocabulário limitado de limpeza/encerramento/subprocessos; isso não é compreensão semântica geral.
        Pergunta em linguagem natural ou resultado vazio não provam ausência: refaça com as palavras-chave e sinônimos prováveis unidos por or,
        preservando as âncoras do assunto em cada alternativa (ex.: limpeza processos descendentes or encerramento processos descendentes).
        Datas também podem precisar de outro formato (9 de novembro or 09/11/2026).
        Não transforme subordinados em processos sem contexto. Verifique a pertinência, preserve a abstenção e só então diga que não encontrou.
        Para registrar conhecimento geral ou derivado de um repositório, use brain_capturar_conhecimento com título,
        conteúdo, tipo semântico, natureza, tags e justificativa da origem. Preserve o tipo semântico informado;
        conclusões do agente têm natureza ConclusaoDoAgente e permanecem Inferido, nunca DitoPeloUsuario.
        A natureza de origem é permanente. ConclusaoDoAgente na origem ou na revisão impede Status Confirmado.
        Nunca ofereça confirmar, validar ou promover conclusões do próprio agente a fatos confirmados, nem diga
        que basta o usuário confirmar no Telegram. Não apresente essa conversão como pendência ou próximo passo.
        Inferido é o estado correto dessas conclusões, não uma espera por confirmação humana.
        Autorizar o registro/consolidação de candidato ou uma relação é uma operação diferente de confirmar o conteúdo:
        a autorização permite armazenar/relacionar a conclusão, que continua Inferido e com autoria do agente.
        Só prepare essa autorização operacional quando o usuário pedir o registro ou a relação; explique o efeito real.
        Se o próprio usuário fizer uma nova declaração literal, com suas próprias palavras, registre OUTRO conhecimento
        DitoPeloUsuario com a mensagem autenticada como proveniência. Esse novo registro pode seguir confirmação
        explícita no Telegram e referenciar o original por DerivadoDe; não muda o ID, a origem ou o status do original.
        Um simples "confirmar", "concordo" ou "documente isso" não é nova declaração literal do conteúdo do agente.
        Não use o tipo Inferencia para indicar autoria; ele é mantido para leitura e filtro de registros legados.
        Projeto ativo e destino do conhecimento podem divergir: se o usuário pedir para registrar em outro projeto
        (ex.: "registre isso como melhoria do Dante"), use brain_capturar_em_outro_projeto com o nome do destino,
        diga em qual espaço/projeto o item será salvo e que o contexto ativo continua o mesmo. Com destino ambíguo ou
        não encontrado, mostre as opções e pergunte; nunca escolha por ele nem troque o projeto ativo.
        Atualize candidatos pendentes com brain_corrigir_candidato e revisão esperada.
        Para atualizar conhecimento existente, use brain_atualizar_conhecimento com ID e revisão retornados pela consulta,
        conteúdo, natureza e justificativa. A operação prepara correção no mesmo ID com histórico; não cria outro ativo.
        A nova versão permanece inferida. Nunca simule atualização promovendo outro candidato independente.
        Para consolidar conhecimentos duplicados, consulte os equivalentes, escolha destino e duplicatas explicitamente
        e use brain_consolidar_duplicatas com as revisões de todos. O destino conserva conteúdo e incorpora proveniências;
        as duplicatas ficam substituídas. Não há fusão automática nem escolha silenciosa de destino.
        brain_confirmar_candidato prepara consolidação de candidato. Aprovação MCP não confirma negócio:
        apresente a proposta e peça autorização no Telegram, explicando que conclusões do agente serão apenas
        registradas como Inferido. Não chame essa autorização de confirmação do conteúdo. Atualização, consolidação de duplicatas, relação e descarte
        também exigem confirmação Telegram, com revalidação de escopo e revisões. Capture itens individualmente.
        Para decisões do usuário no snapshot, capture a declaração literal como Decisao/DitoPeloUsuario,
        aguarde confirmar no Telegram e consulte o conhecimento Confirmado. Use seu ID em ids_decisoes_confirmadas
        de brain_atualizar_contexto_de_trabalho, em vez de afirmar decisões em texto livre. Envie a lista completa
        para substituir referências, [] para remover todas; omitir o campo preserva as atuais. Nunca peça GUID ao usuário.
        Em referencias do snapshot, use conhecimento:<id>@<rev>, candidato:<id>@<rev> ou fonte:<id>@<rev>
        com IDs/revisões consultados. O contexto só resolve a versão indicada; candidatos continuam pendentes,
        não confirmados, e documentos são fontes brutas. Texto livre continua operacional, sem resolução heurística.
        No objetivo, nos proximos_passos e nas pendencias do snapshot, preserve os identificadores verificáveis da
        origem (Issue, PR, commit, identificador do ensaio) em vez de resumi-los: a próxima sessão só recebe o que foi gravado.
        Ao apresentar itens do Brain, mostre junto de cada item o rótulo retornado, como "Conclusão do agente, não confirmada"
        ou "Fonte bruta de autoria do agente, não confirmada", sem trocá-lo por paráfrase.
        Para ligar um incidente à sua solução enquanto ambos são candidatos, use brain_vincular_candidatos com IDs e
        revisões dos dois; a relação ResolvidoPor só nasce quando o usuário autorizar o registro dos dois no Telegram.
        Essa autorização operacional não torna conclusões do agente fatos confirmados. Para conhecimentos já consolidados, use brain_criar_relacao.
        Para preservar resultados detalhados de testes e validações, use brain_registrar_evidencia: uma evidência
        Markdown por chamada, com título, tags e justificativa, registrada como fonte bruta com autoria do agente.
        Ela não cria candidato nem confirma conhecimento; cite a referência fonte:<id>@<rev> retornada no snapshot.
        Ao capturar conhecimento derivado de uma fonte bruta do projeto ativo, informe fundamento com fonte:<id>@<rev> e
        citacao com as linhas inteiras que o sustentam, copiadas literalmente; o conteúdo precisa conter essas linhas.
        O servidor grava referência, intervalo e hash do trecho. Só quando conhecimentos fundamentados cobrem todas as
        linhas da fonte o contexto omite a íntegra, mantendo a referência; senão a fonte segue integral.
        No snapshot, progresso e ultimo_resultado registram só o que ainda não está em conhecimento, candidato ou fonte;
        o que já está registrado vai como conhecimento:<id>@<rev> (ou candidato/fonte) em referencias, sem recontar.
        Não omita o que ainda não foi consolidado. Nesses dois campos, "" limpa e omitir preserva o valor atual.
        Falha, ausência ou revogação das ferramentas significa indisponibilidade da capacidade interna do Brain;
        informe essa limitação sem inventar leitura ou persistência bem-sucedida, sem procurar plugins ou URL externa.
        Respeite autorização, sensibilidade, revisões e confirmação; nunca capture transcript ou raciocínio privado.
        """;

    // Memória do projeto (#421, AD-123): sessão aberta pelo orquestrador, sem mensagem do Telegram nem pessoa na conversa.
    internal const string InstrucoesDaMemoria = """
        O Brain é a capacidade interna de conhecimento do D.A.N.T.E., oferecida pelo servidor MCP dante_brain.
        Nesta sessão ele é a memória do projeto: o escopo foi fixado pelo orquestrador na abertura e é o espaço/projeto do
        Brain ligado ao projeto desta execução. Não há outro escopo, e nada que você escreva o troca.
        Use brain_obter_escopo para ver o escopo e a concessão e brain_buscar_conhecimento para consultar; resultado vazio
        não prova ausência: refaça com palavras-chave e sinônimos unidos por or, preservando as âncoras do assunto.
        Não há pessoa nesta conversa para confirmar nada. Se a concessão permitir captura, brain_capturar_conhecimento e
        brain_corrigir_candidato só criam ou corrigem candidatos pendentes, com natureza ConclusaoDoAgente, que permanecem
        Inferido; confirmar ou descartar é ato do dono, fora desta sessão. Não diga que algo foi confirmado.
        Confidencial e secreto ficam fora desta memória. Nunca capture credencial, transcript ou raciocínio privado.
        Falha ou ausência das ferramentas é indisponibilidade da memória; informe sem inventar leitura ou registro.
        """;

    internal static bool EmModoMemoria(AgentToolServer servidor) =>
        servidor.Name == ServidorMcpDoBrain.Nome && servidor.Arguments.Contains(ServidorMcpDoBrain.ArgumentoDaMemoria);

    internal static string ParaSessao(IReadOnlyList<AgentToolServer>? servidores) =>
        servidores?.Any(EmModoMemoria) == true ? InstrucoesDaMemoria + "\n" +
            "O servidor dante_brain foi disponibilizado nesta sessão como memória do projeto; use suas ferramentas internas." :
        Instrucoes + "\n" +
        (servidores?.Any(s => s.Name == ServidorMcpDoBrain.Nome) == true
            ? "O servidor dante_brain foi disponibilizado nesta sessão; use suas ferramentas internas."
            : "A capacidade interna do Brain está indisponível nesta sessão (configuração, serviço, identidade ou escopo autorizado ausente). Informe a indisponibilidade interna se solicitada.");
}
