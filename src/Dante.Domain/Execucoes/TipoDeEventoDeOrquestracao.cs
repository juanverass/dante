namespace Dante.Domain.Execucoes;

// Eventos-chave do ledger. Deltas de mensagem, textos de resposta e descrições de comandos nunca são eventos.
public enum TipoDeEventoDeOrquestracao
{
    ExecucaoCriada,
    ExecucaoTransitou,
    EtapaTransitou,
    SessaoCriada,
    SessaoTransitou,
    TurnoIniciado,
    TurnoConcluido,
    FerramentaIniciada,
    FerramentaConcluida,
    AprovacaoSolicitada,
    EntradaSolicitada,
    SolicitacaoResolvida,
    SolicitacaoEncerrada,
    // Pedido de cancelamento do dono (#305): append-only, com autor e motivo. É a fonte durável do pedido; quem tem a
    // posse do trabalho o honra e grava Cancelada. Não muda estado por si.
    CancelamentoSolicitado,
    // Worktrees de execução de escrita (#307, AD-71). Dados: alias, branch e estado; nunca caminho nem conteúdo.
    WorktreeReservada,
    WorktreeCriada,
    WorktreeLiberada,
    WorktreeRemovida,
    WorktreePreservada,
    WorktreeFalhou,
    // Gate humano de um Roteiro (#308): a reserva sai da capacidade sem deixar de ser da execução, e volta a ela.
    WorktreeAguardandoDecisao,
    WorktreeReadquirida,
    // Delegação rastreada (#309, AD-70), sempre na execução de origem. Dados: delegação, subordinada (E…), destinatário,
    // contrato e, nas transições, de/para e motivo curto; nunca a entrada, o objetivo nem o resultado.
    DelegacaoSolicitada,
    DelegacaoTransitou,
    // Marco do executor da subordinada (sessão aberta, turno enviado, resultado recebido): só o marco, nunca conteúdo.
    DelegacaoProgrediu,
    // A origem saiu da espera: uma etapa nova entrega os desfechos das delegações da etapa anterior. Dados: etapa de
    // origem e quantidade de delegações; a nova etapa é a referência.
    OrigemRetomada,
    // Coordenação (#310, AD-75): a proposta do coordenador foi recusada pela validação do plano. Dados: a tentativa e os
    // motivos com a unidade; nunca o conteúdo proposto. Contado por etapa de planejamento: é a correção única do ledger.
    PlanoRecusado,
    // Coordenação (#310, AD-75, D7): a síntese do coordenador foi recusada pela validação estrutural. Dados: a tentativa
    // e os motivos com a referência; nunca o conteúdo. Contado por etapa de síntese: é a correção única do ledger.
    SinteseRecusada,
    // A síntese validada foi gravada. Dados: o hash (12) e as quantidades de conclusões, divergências e inconclusivos.
    SinteseRegistrada,
    // Continuidade por cota de um Roteiro (#344). Dados: papéis, número do checkpoint, motivo curto e o instante da
    // reconsulta; nunca transcript, saída do agente nem conteúdo da worktree.
    TrocaDeImplementadorPendente,
    ImplementadorTransferido,
    AguardandoCota,
    ContinuidadeRetomada,
    ContinuidadeBloqueada,
    RoteiroLiberadoAposClaim,
    // Revisão encerrada sem veredito (#369, AD-95): diagnóstico só com metadados, nunca texto do agente.
    RevisaoSemVeredito,
    // Decisão do dono de refazer a revisão de um artefato, com o hash completo autorizado; a etapa é a nova revisão.
    RevisaoReaberta,
    // Build e testes do artefato no sandbox do host (#369, AD-98). Dados: hash do artefato e da configuração, situação, etapa e
    // tentativa; nunca a saída, que é texto do código do agente.
    ArtefatoValidado,
    // Recuperação pela esteira sob autorização prévia (#450, AD-142); a etapa é a que continua o trabalho. Dados: autorização, rodada,
    // contagem, limite e causa, nunca texto do agente.
    RodadaAdicionalConcedida,
    EscritaRetomada,
    // Entrega de uma demanda (#406, AD-108), gravada com a conclusão da etapa sob posse, uma por execução. Dados: código da
    // demanda, hash do resultado, hash do documento, quantidade de partes e se todos os critérios foram atendidos. O
    // documento (resultado do agente e conclusão por critério de aceite) vai nos eventos TrechoDoResultadoDaDemanda da
    // mesma transação. É a única exceção à regra de que texto de resposta não vira evento: o resultado é o produto da
    // demanda e não tem outra tabela (sem migration). Texto que pareça credencial nunca entra.
    ResultadoDaDemandaRegistrado,
    // Uma parte do documento do ResultadoDaDemandaRegistrado (#406, AD-108), para caber no limite dos dados do evento.
    // Dados: hash do documento, número da parte e o trecho.
    TrechoDoResultadoDaDemanda,
    // Recusa da credencial pelo provider na sessão da etapa (#511, AD-168): a etapa voltou a pronta e a execução espera a conta, sem
    // falhar. Dados: só o motivo da espera (conta, sessão, instantes), nunca texto do provider nem credencial.
    CredencialRecusada,
    // Atualização da PR atrasada em relação à branch principal (#423, AD-134): cada passo dela (integração, rodada, revisão,
    // validação, conclusão, parada). Dados: a fase, PR, head, principal, árvore, commit e hashes, situação, aprovação e motivo
    // curto do D.A.N.T.E.; nunca texto do agente nem conteúdo. É o registro durável que prova o merge a publicar e conta o limite.
    AtualizacaoDaPr,
    // A esteira decidiu interromper a correção de uma PR devolvida pela revisão humana (#240, AD-165). Dados: o motivo, já redigido. A
    // partir dele, a vez só devolve a Issue a status:review e termina: nada mais é escrito nem publicado, mesmo que a recusa que a parou
    // desapareça depois. Acrescentado no fim: o tipo é gravado como número.
    CorrecaoInterrompida,
    // A revisão passou a outro revisor da lista do grupo por cota (#518, AD-173), antes de abrir sessão; a etapa é a nova, com o papel e o
    // agente que revisam. Dados: papéis e providers de quem saiu e de quem assumiu, a etapa substituída, o motivo e o reset conhecido.
    RevisorTrocado
}
