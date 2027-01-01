# Execução contínua: configurar e ativar

O Worker escolhe Issues autorizadas, o Claude Code implementa e corrige, o host compila e testa, o Codex revisa, e a Issue termina numa
PR com CI aprovado e `status:review`. **O merge é sempre seu.** Decisões: AD-96 a AD-100, AD-141, AD-142, AD-144 e AD-154.

## Operação permanente (AD-154)

Você configura o projeto uma vez e confirma um hash. Daí em diante a fila é o GitHub: cada Issue aberta com `status:ready` aplicada por
você, escrita por você e sem dependência aberta entra sozinha, por prioridade. Não há lista, total nem prazo.

1. Tire `esteira:autorizada` de `labelsExigidas` na política do projeto e aumente `versao`.
2. `operacao-propor <@repo> <grupos> <demandas> <sessões> todas` e `autorizacao-confirmar <uuid> <hash>` (comandos no
   [guia da CLI](cli.md)). A autorização em vigor é substituída, e o que está em curso segue na mesma execução.

| Quero | Faço |
| --- | --- |
| Pôr trabalho na fila | aplicar `status:ready` na Issue |
| Refazer uma Issue que já teve a vez | reaplicar `status:ready`, com a execução anterior terminada ou cancelada e a PR dela fechada |
| Mais ou menos trabalho ao mesmo tempo | `operacao-capacidade <uuid> <demandas> <sessões>`, ou `c` no painel |
| Parar tudo | `autorizacao-pausar`, ou `p` no painel: o passo em curso termina, e nenhum outro começa |
| Voltar depois de revogar | outra `operacao-propor`: ela assume o que parou, na mesma execução |
| Mudar grupo, ações ou política | outra `operacao-propor`, a qualquer momento |

**Demandas** são as Issues em andamento, inclusive as que esperam CI. **Sessões** são os agentes do projeto trabalhando agora; o host
ainda limita por conta (`Orquestracao__Contas__*__SessoesSimultaneas`) e por worktree. Reduzir nunca cancela nada: os próximos esperam.

Depois de 5 demandas seguidas sem entrega, a operação tenta uma por hora, até uma ser entregue. O motivo aparece no painel.

## O que cada parte exige

| Parte | Onde | Observação |
| --- | --- | --- |
| Banco | migration `AutorizacoesPrevias` | `--orquestracao migrate` com destino confirmado (AD-90) |
| Claude | login da assinatura na conta do serviço | `claude auth login`, uma vez, com o `HOME` dessa conta; o sandbox só recebe o token de acesso |
| Codex | login da conta do revisor | a revisão é somente leitura |
| Host | [`deploy/esteira/esteira.env.example`](../../deploy/esteira/esteira.env.example) | vagas, paralelismo, sandbox e esteira |
| Projeto | `<alias>.json` e `<alias>.validacao.json` no diretório das políticas | o segundo é gerado por `deploy/esteira/preparar-base.sh` (.NET) ou `preparar-base-node.sh` (Node) |
| Grupo | um agente Claude que escreve e um Codex que revisa | `continuidade=<papel do Claude>` faz a execução pausar e retomar pela cota |
| GitHub | App com escrita na conexão e CI configurado | como no piloto |

Grupo de exemplo, com o Claude em `implementar` e `corrigir`:

```text
/grupo criar engenharia-claude roteiro=implementar:dev,revisar:rev,corrigir:dev,aprovar rodadas=2 repos=@dante continuidade=dev
dev=claude-dev escrita: implementa e corrige
rev=codex-rev: revisa o diff contra a Issue
```

Com um revisor reserva, o Claude revisa enquanto o Codex está sem cota (AD-173), em sessão própria, confinada e somente leitura. O host
precisa autorizar com `SandboxDeSo__RevisaoAutorizada__0=Claude`; a reserva é outro agente, nunca o que implementa:

```text
/agente criar claude-rev driver=claude model=opus capacidades=revisar repos=@dante
Revise o diff contra a Issue.

/grupo criar engenharia-reserva roteiro=implementar:dev,revisar:rev,corrigir:dev,aprovar rodadas=2 repos=@dante continuidade=dev revisores=rev,reserva
dev=claude-dev escrita: implementa e corrige
rev=codex-rev: revisa o diff contra a Issue
reserva=claude-rev: revisa o diff contra a Issue, na falta de cota do Codex
```

A troca vale por revisão: a seguinte volta ao Codex se ele tiver cota. A PR diz o provider que revisou. Num grupo que já existe, a lista
entra numa versão nova (`/grupo editar`), que precisa ser ativada, e a operação da esteira é autorizada de novo para essa versão.

Vários Claude ao mesmo tempo não exigem vários agentes: cada Issue é uma execução própria, com sessão e worktree próprias, limitada pela
autorização e pelas vagas da conta. Use mais de um grupo no projeto quando quiser modelos ou instruções diferentes; a esteira escolhe o
menos ocupado.

## Ordem de ativação

1. Publicar o build com as PRs mescladas e aplicar a migration.
2. Login do Claude na conta do serviço. Conferir com `/uso` ou `dante supervisionar esteira`.
3. Provar o sandbox com o usuário do serviço (comandos no [guia do sandbox](sandbox-de-so.md#checklist-de-aprovação-para-ativar)).
4. Preparar a validação de cada projeto.
5. Criar e ativar o grupo.
6. Ligar com `LimiteGlobal=1` e uma operação de **uma** demanda. Acompanhar por `dante tui` até a PR.
7. Só então subir vagas, worktrees e a capacidade da operação.

Parar na hora: `autorizacao-pausar`, ou `p` no painel. Agentes em curso terminam o passo deles, e nada novo é pedido nem executado.
Desligar: `Orquestracao__Esteira__Habilitada=false` e reiniciar; o fluxo supervisionado continua disponível.

## Ferramentas de build por projeto (AD-146)

A validação do host já lê comandos, montagens e ambiente de `<alias>.validacao.json`. Para o implementador compilar e testar a
mesma coisa **antes** de entregar, a sessão de escrita daquele alias recebe as mesmas bases, só leitura, sem rede:

```text
SandboxDeSo__Projetos__fitnessapp__Montagens__0__Origem=/srv/esteira/fitnessapp/node-2026-12
SandboxDeSo__Projetos__fitnessapp__Montagens__0__Destino=/base/node
SandboxDeSo__Projetos__fitnessapp__Validacao=/usr/bin/bash /base/node/validar.sh tudo
#SandboxDeSo__Projetos__fitnessapp__Ambiente__NODE_ENV=test
```

- A chave é o alias **sem `@`**, em minúsculas. Só a sessão de escrita desse alias recebe as montagens e as variáveis; outro projeto,
  a revisão e a leitura isolada nunca as veem. Sem a seção, a sessão é exatamente a de antes.
- Regras de caminho iguais às da validação: destino sob `/base/`, origem absoluta e normalizada, nunca a home do serviço nem um
  ancestral dela, nunca um diretório de primeiro nível nem o estado do sandbox. Destino repetido ou aninhado é recusado.
- A base é privada do projeto: origem dentro ou em volta de `/usr`, do `/etc` do host, do `SandboxDeSo__CacheNuGet` ou da base
  de outro projeto é recusada, porque ficaria visível em outras sessões. Use um diretório próprio, como `/srv/esteira/<alias>/…`.
- Variáveis: as mesmas proibições da validação (`PATH`, `HOME`, `LD_*`, `GIT_*`…) e as do sandbox (credenciais, `DANTE_*`,
  `NODE_OPTIONS`, proxy). Para usar a base, chame os executáveis pelo caminho absoluto (`/base/node/node/bin/node`) ou pelo script.
- `Validacao` é obrigatório: é o comando que o prompt do implementador manda rodar antes de terminar.
- Seção inválida impede o Worker de subir, com o motivo. Origem que sumiu ou virou link recusa a sessão daquele projeto, com o motivo.
- `SandboxDeSo__CacheNuGet` continua como está (todas as sessões); em projeto novo, prefira a seção do projeto.

### Projeto Node

Com rede, na conta do serviço (ou do dono do host), a partir do checkout com `package-lock.json` commitado:

```bash
deploy/esteira/preparar-base-node.sh @fitnessapp ~/repos/fitnessapp 24.11.1 /srv/esteira/fitnessapp/node-2026-12 \
    ~/.config/dante/esteira typecheck lint test build
```

- Baixa o Node da versão pedida de `nodejs.org`, confere o `SHASUMS256.txt` publicado, roda `npm ci` num clone limpo e congela o
  `node_modules`, o hash do `package-lock.json` e a lista de scripts. A base fica sem permissão de escrita.
- Aceita até nove scripts, com nomes que continuem distintos ao trocar `:` por `-` (`test:ci` e `test-ci` colidem); fora disso,
  recusa antes de baixar qualquer coisa.
- Escreve `fitnessapp.validacao.json` com as etapas `instalar` e uma por script, e imprime as linhas `SandboxDeSo__Projetos__…`
  acima para você copiar. Nada é ativado sozinho.
- Dentro do sandbox, sem rede, `validar.sh instalar` copia o `node_modules` congelado (o `node_modules/` precisa estar no
  `.gitignore`), e `validar.sh <script>` roda `npm run` com `npm_config_offline=true`. `validar.sh tudo` faz os dois.
- **Entrega que muda o `package-lock.json` é recusada** com `VALIDACAO: o package-lock.json mudou em relação à base congelada`
  (código 3): sem rede, dependência nova não é instalada. Rode o script de novo, com outro destino, aponte as duas configurações
  para a base nova e só então apague a antiga.
- O Node vem da base, não do host. Ferramentas que baixam binários no `postinstall` funcionam se o fizeram na preparação.

## Recuperação automática (AD-142 e AD-144)

Desligada por padrão. Com os limites no host, a esteira continua sozinha, na mesma worktree, o que parou por:

| Causa | Limite por execução |
| --- | --- |
| Rodadas de correção esgotadas, com o revisor ainda pedindo correções | `Orquestracao__Esteira__RodadasAdicionais` (0 a 10) |
| Sessão de escrita encerrada antes do fim (prazo, reinício, credencial curta) | `Orquestracao__Esteira__RetomadasDeEscrita` (0 a 5) |

Estouro do limite de memória do sandbox não encerra a sessão: morre o processo que estourou, e o agente vê o código 137 (AD-156).

Veredito "bloqueado", conteúdo alterado depois da revisão, erro desconhecido e limite atingido continuam chamando você. Execução parada
antes de ligar os limites: `esteira-retomar <E…>`.

Issue que a esteira já encerrou por fim de sessão volta sozinha, na mesma worktree, quando há vaga: autorização em vigor, Issue aberta e
em `status:in-progress`. Ela disputa a vaga com as Issues novas (AD-147): primeiro a prioridade da política; no empate, a retomada;
depois, a que destrava mais Issues abertas e autorizadas; por fim, o número. Retomada que espera há
`Orquestracao__Esteira__EsperaMaximaDaRetomadaMinutos` (padrão 360) passa à frente de qualquer prioridade. A situação da esteira mostra
o motivo, como "próxima: #407 (p0, destrava 4)". O freio de falha em série segura só Issue nova. As encerradas por outro motivo voltam quando você reaplica `status:ready` ou, numa autorização com prazo, por outra que as liste em refazer (abaixo). Para uma encerrada não voltar, tire
`status:in-progress` ou feche a Issue.

Push aceito que o GitHub demora a mostrar é conferido por até 10 min; a esteira segue quando a branch aparece no commit aprovado, sem
outro push. Passado esse prazo, mesmo com o GitHub fora do ar, ela libera a vaga e chama você; depois que ele voltar,
`esteira-retomar <E…>` confere de novo.

## Ambiente do host (AD-148)

Falha do host espera e se resolve sozinha; não reprova o resultado, não gasta sessão nem encerra Issue.

- `Orquestracao__Worktrees__EspacoMinimoMiB`: espaço livre exigido nos discos das worktrees e da validação. Padrão de 10 GiB com a esteira
  ligada; 0 não confere. Reserve o tamanho de uma worktree compilada por sessão, mais uma para a validação.
- Abaixo do mínimo, nenhuma Issue é reivindicada e nenhum passo começa. O motivo aparece no painel.
- O revisor só é chamado com o resultado do build e dos testes daquele conteúdo. Validação que não pôde rodar se repete em 1, 2, 4… até
  60 min, sem ocupar vaga de agente.
- A worktree de Issue entregue sai do disco; a branch e os commits ficam no repositório. Com algo fora do commit publicado, ela fica.

## Trocar uma autorização com prazo (AD-143)

`autorizacao-substituir` propõe uma autorização nova no lugar da que está em vigor; a confirmação pelo hash faz a troca de uma vez:

- segue sob a nova, na mesma execução e worktree, tudo o que não foi entregue: em andamento, esperando você ou encerrado por fim de sessão;
- a nova precisa cobrir o que está em curso: Issue, grupo na mesma versão, ações e política. Faltando algo, nada muda e a resposta diz o quê;
- `407:refazer` recomeça a Issue do zero. Cancele antes a execução antiga e devolva a Issue a `status:ready`; a worktree antiga fica;
- uma ordem de refazer que ainda não começou segue sozinha na troca seguinte, enquanto a Issue estiver na lista (AD-149);
- com uma ação aprovada ou em execução (um push, por exemplo), a troca é recusada: repita em instantes.

## O que ainda é seu

- Merge e atualização de PR atrasada em relação à `main`.
- Disparar o CI em projeto com CI manual, e depois `esteira-retomar`, quando o host não declara o disparo ou a autorização não inclui
  `github.disparar_ci`. Com os dois, a esteira dispara o CI do head publicado uma vez, se nenhum CI começou nele (#417).
- CI vermelho depois da PR: a esteira para e mostra o motivo.
- Issue escrita por outra pessoa: use o fluxo supervisionado.
- Mudança de política, grupo ou ações: outra operação, com outro hash.
