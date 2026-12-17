# Plataforma generalista de equipes de agentes

Direção registrada na [AD-101](../../context/decisoes/AD-101.md). Epic #397. Retrato de 17/12/2026, `main` em `4c65453`.
O estado vivo das entregas está nas Issues; este documento explica o desenho e a ordem.

## O que muda

O motor da Epic #296 (ledger, fila, agentes, grupos, delegação, coordenador, gateway) não depende de código como assunto. Quem
depende são quatro pontas: o trabalho só nasce de Issue do GitHub, só se escreve em worktree, a autorização prévia é de um
repositório e o roteiro é implementar, revisar e corrigir. A evolução troca essas pontas e mantém o motor.

| Conceito | Decisão |
| --- | --- |
| Equipe | É o `GrupoDeAgentes` que já existe. Não há entidade nova. |
| Projeto operacional | Reúne equipes, repositórios (zero ou mais), planilhas e um projeto do Brain opcional. Diferente do `Projeto` do Brain e do alias de repositório. |
| Demanda | Unidade de trabalho com objetivo, aceite, dependências e prioridade. `Execucao` continua sendo a tentativa. |
| Artefato | Resultado versionado por hash. É para o trabalho sem Git o que o diff é para o código. |
| Profissão | Instruções, skills e concessões do agente. Nenhum código por profissão. |
| Conversa | Canal de entrada e histórico. Não orquestra nem substitui o Brain. |
| Issue do GitHub | Continua sendo a fila do trabalho de código, pela esteira da AD-99. Não é copiada para demandas. |

## agentes.chat × D.A.N.T.E.

Base: [pesquisa](../../research/agentes-chat/README.md), que comparava a versão de 16/11. Parcial significa que existe código, mas não
cobre o uso generalista.

### Concluído

| Capacidade | Onde |
| --- | --- |
| Execuções persistentes, fila durável, recuperação | AD-66, AD-67 |
| Cadastro versionado de agentes | AD-68 |
| Grupos de execução versionados, com revisão independente (lá, grupo é só visual) | AD-69 |
| Delegação rastreada, sem ciclo nem duplicidade | AD-70 |
| Coordenador explícito com plano validado e síntese | AD-75 |
| Aprovação por hash com execução única | AD-72 |
| Acompanhar e cancelar com motivo | AD-74 |
| Worktree por execução, contenção e sandbox de SO | AD-63, AD-71, AD-78 |
| Troca ou pausa por cota das contas | AD-84, AD-96 |
| Issue até PR com CI, contínua (lá não existe) | AD-97 a AD-99 |
| Painel de terminal | AD-100 |
| Sessões, aprovações da CLI, mídia e memória com proveniência | AD-15 a AD-65 |

Concluído quer dizer integrado na `main`. Orquestração, sandbox e esteira vêm desligados por padrão; a ativação é do dono.

### Parcial

| Capacidade | Falta | Issues |
| --- | --- | --- |
| Tarefa sem repositório | Pedido não sobrevive a reinício; só leitura; sem dependências | #399, #406, #414 |
| Várias equipes ao mesmo tempo | Vaga por conta só vale para roteiro; um projeto pode ocupar tudo | #403, #413 |
| Delegação e coordenação | Uma consulta de leitura por vez, quatro por execução | #437 |
| Autorização persistente | Só para um repositório e ações do GitHub | #419 |
| Memória compartilhada | Só abre com mensagem do Telegram no turno; concessão sem leitura × captura | #412, #421 |
| Ferramentas por agente | Lista fechada de três servidores; nenhum dentro do sandbox | #401, #412 |
| Planilhas em execução automática | Escrita fora do gateway | #430 |
| Conversa individual | Uma ativa por usuário, em memória, só no Telegram | #415 |
| Painel de terminal | Só a esteira de código; consulta repetida; um pedido por vez | #400, #424, #410, #435 |
| Um dono, várias interfaces | Execução da CLI não existe para o Telegram | #402 |
| Esteira de código | Não dispara CI manual, não corrige nem atualiza PR aberta | #416, #417, #423, #239, #240 |

### Ausente

| Capacidade | Issues |
| --- | --- |
| Conversa em grupo com menções | #422 |
| Artefatos versionados | #425 |
| Revisão de trabalho que não é código | #432 |
| Skills da plataforma | #408 |
| Conectores MCP externos | #404, #420, #426 |
| Rotinas agendadas, contínuas e por evento | #409, #427, #433, #438 |
| Mensagens externas, prospecção e atendimento | #429, #434, #439 |
| Modelos de equipe | #440 |
| Interface web em tempo real | #405 a #441, na Epic #312 |

### Obsoleto ou descartado

| Item | Motivo |
| --- | --- |
| Roadmap da pesquisa e o de 11 etapas | Etapas 1 a 9 entregues; a 10 e a 11 viraram as Epics #312 e #313 |
| Roteador por modelo, coordenador implícito, agente "braço direito" | O endereçamento continua explícito; o concorrente também recuou do coordenador implícito |
| Orçamento em dinheiro | As contas são por assinatura; valem vaga e cota |
| Computador remoto, navegador e desktop do agente, voz, aplicativos, SaaS | Fora do propósito atual |
| Wiki e quadro de tarefas próprios para código | O Brain e o GitHub Issues cobrem |
| Código, textos ou catálogo do concorrente | Licença AGPL; só ideias ([LICENCAS](../../research/agentes-chat/LICENCAS.md)) |

## Segurança

- Agente que lê conteúdo de fora roda confinado também na leitura (#401). Vem antes de conector e de e-mail.
- Texto externo, inclusive o de outro agente, é dado: não muda concessão, destinatário nem autorização.
- Autorização persistente responde só a "aprova este pedido?". Payload, hash, releitura e execução única não mudam.
- Texto livre para terceiros pede aprovação individual. Modelo aprovado por hash pode usar autorização com limite.
- Rotina não tem autoridade própria: vale a de quem a ativou, dentro da autorização em vigor.

## Ordem e paralelismo

| Onda | Issue | Entrega | Prioridade | Depende de | Migration |
| --- | --- | --- | --- | --- | --- |
| 1 | #398 | módulos de persistência independentes para automação, conversas, catálogo e comunicação | P1 | nenhuma | módulos novos |
| 1 | #400 | comandos por módulo e leituras concorrentes no socket local | P0 | nenhuma |  |
| 1 | #401 | ferramentas do D.A.N.T.E. disponíveis em sessão confinada | P1 | nenhuma |  |
| 1 | #402 | um dono com várias interfaces (Telegram, CLI e web) | P1 | nenhuma |  |
| 1 | #403 | vagas e cota por conta em todo tipo de execução, com partilha justa | P0 | nenhuma |  |
| 1 | #404 | catálogo de servidores MCP externos declarado no host | P2 | nenhuma |  |
| 1 | #405 | autenticação do dono com sessão revogável | P2 | nenhuma |  |
| 1 | #407 | contratos das novas ações protegidas (mensagem, conector, planilha, CI e atualização de branch) | P0 | nenhuma | orquestracao |
| 2 | #399 | projeto operacional e demanda persistente, independentes de repositório Git | P1 | #407 | orquestracao |
| 2 | #408 | catálogo de skills versionadas, só com instruções | P2 | #398 | catalogo |
| 2 | #409 | rotinas versionadas e cálculo de agenda | P2 | #398 | automacao |
| 2 | #410 | eventos ao vivo para o painel de terminal | P0 | #400 |  |
| 2 | #416 | publicar correção na branch da própria PR sem reescrever histórico | P0 | #407 |  |
| 2 | #417 | disparar o CI manual da PR pelo gateway | P0 | #407 |  |
| 3 | #406 | executar demanda com um agente, com retomada depois de reinício | P1 | #399, #401 |  |
| 3 | #411 | consulta de projetos, equipes, demandas e execuções | P2 | #405, #399, #402 |  |
| 3 | #412 | versão do agente concede skills, conectores e escopo de memória | P1 | #399 | orquestracao |
| 3 | #418 | eventos em tempo real com retomada | P2 | #405, #402, #410 |  |
| 3 | #423 | atualizar PR atrasada em relação à branch principal | P0 | #416, #417 |  |
| 4 | #413 | despacho contínuo por prioridade, dependência e capacidade | P1 | #406, #403, #402 |  |
| 4 | #414 | área de trabalho isolada para escrita sem Git | P2 | #401, #406 |  |
| 4 | #415 | conversa individual persistente com um agente | P2 | #398, #402, #406 | conversas |
| 4 | #419 | autorização persistente por projeto, equipe e tipo de ação | P1 | #412 | orquestracao |
| 4 | #420 | ferramentas externas de leitura pelo gateway, por concessão do agente | P2 | #404, #412, #401 |  |
| 4 | #421 | memória compartilhada por projeto e equipe em execuções sem mensagem do Telegram | P2 | #412, #406 |  |
| 5 | #422 | conversa em grupo com equipe e criação de demandas | P2 | #415 | conversas |
| 5 | #424 | projetos, equipes e demandas no painel de terminal | P2 | #400, #413 |  |
| 5 | #425 | artefatos versionados de execuções, com hash e entrega | P1 | #406, #419 | orquestracao |
| 5 | #426 | ferramentas externas com efeito por aprovação ou autorização prévia | P3 | #420, #419 |  |
| 5 | #427 | disparo durável de rotinas como demandas | P2 | #409, #413, #419 | automacao |
| 5 | #429 | mensagens externas com modelo aprovado, supressão e limites | P2 | #398, #419 | comunicacao |
| 5 | #430 | planilhas em execuções automáticas pelo gateway | P2 | #419, #401 |  |
| 5 | #431 | comandos e aprovações pela web, executados pelo Worker | P3 | #411, #419, #413 |  |
| 6 | #428 | conversas, demandas e projetos pelo Telegram | P2 | #422, #413 |  |
| 6 | #432 | roteiro de equipe para trabalho sem Git, com revisão opcional | P2 | #425 | orquestracao |
| 6 | #433 | rotinas disparadas por eventos internos | P2 | #427 | automacao |
| 6 | #434 | adaptador de envio por e-mail | P2 | #429 |  |
| 6 | #435 | conversas, rotinas e autorizações no painel de terminal | P3 | #424, #410, #422, #427 |  |
| 6 | #436 | painel de equipes e demandas | P3 | #411, #418, #431 |  |
| 7 | #437 | consultas em paralelo e unidades de produção no plano do coordenador | P2 | #432, #403 | orquestracao |
| 7 | #438 | entrada de eventos externos assinados | P3 | #433, #405 | automacao |
| 7 | #439 | e-mails recebidos como demandas de atendimento | P3 | #434, #433 | comunicacao |
| 7 | #440 | modelos de equipe prontos para uso | P2 | #408, #412, #432 |  |
| 7 | #441 | chat individual e em grupo | P3 | #436, #422 |  |
| 8 | #442 | homologar engenharia e operação comercial ao mesmo tempo | P2 | #413, #440, #427, #434, #430, #417 |  |

Três escolhas reduzem conflito entre PRs paralelas:

1. **Migrations.** O schema `orquestracao` tem uma fila, já expressa nas dependências. Automação, conversas, catálogo e comunicação têm
   contexto e histórico próprios (#398).
2. **Decisões.** Cada AD nova é um arquivo em `docs/context/decisoes/`, com número reservado na Issue.
3. **Composição e comandos.** Cada módulo registra os seus (#398, #400).

Caminho crítico: #407 → #399 → #412 → #419 → #425 → #432 → #440 → #442.

Prioridade: P0 é o motor (disparo de CI, atualização de PR, eventos ao vivo e partilha de vagas), para que o resto do backlog já rode nele.
P1 é a fundação da execução geral, P2 as capacidades das equipes e P3 o que completa.

## Como o D.A.N.T.E. executa este backlog

As 45 Issues são liberadas de uma vez, por uma autorização prévia que as lista. Nenhuma pede decisão própria para começar. Em cada vaga
livre, a esteira escolhe, por prioridade e número, a primeira cujas dependências estão fechadas.

- Vagas iniciais: três sessões de Claude e uma revisão do Codex por vez, sobre as cotas compartilhadas das contas (AD-96).
- A política precisa declarar `prioridades` e `maximoDeCandidatasAvaliadas` acima do número de Issues liberadas: com mais Issues do que
  esse máximo, a seleção é dada como incompleta e nenhuma é escolhida.
- O dono faz o merge. Fechar a Issue pelo merge libera as que dependem dela.
- Enquanto #417 não existir, um vigia fora do Worker dispara o CI manual das PRs da esteira, uma vez por commit.
- `AguardandoPessoa` para só a Issue em questão. As outras seguem.
