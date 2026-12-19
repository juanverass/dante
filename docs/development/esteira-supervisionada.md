# Esteira supervisionada da Issue ao CI da PR

O exemplo usa a Issue #385 de `@dante` e o grupo `engenharia`. Substitua os
campos entre `<…>` pelos valores da operação. Consulte a
[operação supervisionada na CLI](cli.md#operação-supervisionada-no-worker-local-369)
para preparar o ambiente, repetir pedidos sem duplicá-los e recuperar o estado
após perda de conexão.

## 1. Conferir a elegibilidade e os gates de leitura

`dante supervisionar plano @dante engenharia 385` consulta a Issue sem reivindicá-la.
A label `status:ready` é obrigatória. A política
pode exigir outras labels, como `esteira:autorizada`, e sempre bloqueia `type:epic`. A seleção também
verifica a autoria da autorização e a conclusão das dependências declaradas.

Confira a leitura pela GitHub App, o grupo, a disponibilidade de cota do
implementador e do revisor independente e a configuração de CI do repositório.
Só avance com o plano em `AguardandoAutorizacaoHumana`. Guarde
`hashDaIdentidade`. As aprovações de ações e o resultado do CI continuam pendentes.

## 2. Preparar a execução

`dante supervisionar preparar @dante engenharia 385 <uuid> <hash-do-plano> '<objetivo>'`

Na primeira preparação, o Worker recalcula o plano e confere o hash, o grupo
e os participantes. Se houver divergência, consulte o plano novamente.
Guarde o código `E…` retornado. O roteiro fica na fila aguardando o claim.

## 3. Solicitar e autorizar o claim

`dante supervisionar claim <E…> @dante 385` cria um pedido. O proprietário
confere alvo, parâmetros, prazo e hash da ação antes de autorizá-la.

```text
dante supervisionar aprovar <uuid-da-acao> <hash-da-acao>
dante supervisionar executar <uuid-da-acao>
dante supervisionar acao <uuid-da-acao>
```

**Cada ação externa exige aprovação individual do proprietário.** Repita
esse ciclo também para a entrega local, a publicação e a abertura da PR,
sempre com o UUID e o hash do respectivo pedido. Confira o resultado antes
de avançar. A aprovação por si só não executa a ação.

O claim reavalia a Issue, a política e o SHA base antes de trocar
`status:ready` por `status:in-progress`. Guarde o UUID do claim executado.

## 4. Liberar a implementação na worktree isolada

`dante supervisionar iniciar <E…> <uuid-do-claim-executado>` libera o roteiro
vinculado àquela Issue. O implementador escreve apenas na worktree da execução,
sem commit nem push. Acompanhe com `dante supervisionar estado <E…>` e anote
a branch da worktree principal do roteiro.

## 5. Conferir a revisão independente

O revisor lê a mesma worktree em modo somente leitura. Ele registra o veredito
para o hash do diff pela ferramenta `entregar_resultado` de `dante_coordenacao`.
Os resultados possíveis são `aprovado`, `requer_correcoes` e `bloqueado`.
Uma resposta em texto livre não registra o veredito.

Quando o roteiro prevê correções, o implementador ajusta a mesma worktree e
o revisor examina o novo diff, respeitando o limite de rodadas. Se a execução
chegar a `Falhou`, **o estado é terminal**. O comando `iniciar` não a reabre.

Há uma exceção: o revisor terminou sem registrar o veredito. `estado` mostra o
diagnóstico em `revisoesSemVeredito` (causa, contagens e hash do artefato, sem
texto do agente). Confira o conteúdo da worktree, calcule ou leia o hash completo
e peça só a revisão de novo:

`dante supervisionar revisao-refazer <E…> <hash-completo-do-artefato>`

A implementação, o claim e o histórico são mantidos. O comando recusa conteúdo
com outro hash, commit além da base ou qualquer outra falha, e vale no máximo
duas vezes por execução. Ele não aprova nada: a revisão, a decisão humana e as
ações do gateway continuam obrigatórias.

## 6. Decidir sobre o artefato revisado

Confira o veredito e o hash revisado em `dante supervisionar estado <E…>`.
Na etapa de decisão humana, o proprietário aprova aquele conteúdo com
`dante supervisionar artefato-aprovar <E…> <hash-do-artefato>`.
Se o conteúdo mudou, solicite nova revisão com
`dante supervisionar artefato-revisar <E…>`. A [CLI](cli.md#operação-supervisionada-no-worker-local-369)
também descreve como pedir correção ou recusar o artefato.

## 7. Entregar o commit local

`dante supervisionar entrega <E…>` solicita a criação do commit local.
Aplique o ciclo da etapa 3. A aprovação do artefato não autoriza o commit,
e a entrega executada ainda deixa a branch apenas local.

## 8. Publicar a branch

`dante supervisionar publicar <E…> @dante 385 <branch>` exige o claim e a
entrega executados. Use a branch anotada na etapa 4. Confira o SHA do commit
no pedido, autorize e execute a publicação. Guarde o SHA completo publicado.

## 9. Abrir a PR

`dante supervisionar pr <E…> @dante 385 <branch>` solicita a abertura da PR.
Confira a branch publicada e o mesmo SHA antes de aprovar e executar esse
novo pedido. Anote o número da PR.

## 10. Disparar e consultar o CI no SHA exato

Dispare manualmente o [DANTE CI](../../.github/workflows/dante-ci.yml)
por `workflow_dispatch` na branch da PR. O comando abaixo apenas consulta o CI.

```text
dante supervisionar ci @dante <numero-da-pr> <sha-completo-da-publicacao>
```

A CLI retorna zero somente se o head da PR e o SHA consultado pelo check
coincidirem com o SHA informado e o check estiver completo e bem-sucedido.
Se o head mudar, o resultado anterior não vale para o novo commit.
**O merge é sempre humano.**
