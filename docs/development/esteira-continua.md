# Execução contínua: configurar e ativar

O Worker escolhe Issues autorizadas, o Claude Code implementa e corrige, o host compila e testa, o Codex revisa, e a Issue termina numa
PR com CI aprovado e `status:review`. **O merge é sempre seu.** Decisões: AD-96 a AD-100, AD-141, AD-142 e AD-144.

**Estado:** implementado e testado, não ativado no homelab.

## O que cada parte exige

| Parte | Onde | Observação |
| --- | --- | --- |
| Banco | migration `AutorizacoesPrevias` | `--orquestracao migrate` com destino confirmado (AD-90) |
| Claude | login da assinatura na conta do serviço | `claude auth login`, uma vez, com o `HOME` dessa conta; o sandbox só recebe o token de acesso |
| Codex | login da conta do revisor | a revisão é somente leitura |
| Host | [`deploy/esteira/esteira.env.example`](../../deploy/esteira/esteira.env.example) | vagas, paralelismo, sandbox e esteira |
| Projeto | `<alias>.json` e `<alias>.validacao.json` no diretório das políticas | o segundo é gerado por `deploy/esteira/preparar-base.sh` em projetos .NET |
| Grupo | um agente Claude que escreve e um Codex que revisa | `continuidade=<papel do Claude>` faz a execução pausar e retomar pela cota |
| GitHub | App com escrita na conexão e CI configurado | como no piloto |

Grupo de exemplo, com o Claude em `implementar` e `corrigir`:

```text
/grupo criar engenharia-claude roteiro=implementar:dev,revisar:rev,corrigir:dev,aprovar rodadas=2 repos=@dante continuidade=dev
dev=claude-dev escrita: implementa e corrige
rev=codex-rev: revisa o diff contra a Issue
```

Vários Claude ao mesmo tempo não exigem vários agentes: cada Issue é uma execução própria, com sessão e worktree próprias, limitada pela
autorização e pelas vagas da conta. Use mais de um grupo no projeto quando quiser modelos ou instruções diferentes; a esteira escolhe o
menos ocupado.

## Ordem de ativação

1. Publicar o build com as PRs mescladas e aplicar a migration.
2. Login do Claude na conta do serviço. Conferir com `/uso` ou `dante supervisionar esteira`.
3. Provar o sandbox com o usuário do serviço (comandos no [guia do sandbox](sandbox-de-so.md#checklist-de-aprovação-para-ativar)).
4. Preparar a validação de cada projeto.
5. Criar e ativar o grupo.
6. Ligar com `LimiteGlobal=1` e uma autorização de **uma** Issue. Acompanhar por `dante tui` até a PR.
7. Só então subir vagas, paralelismo e o máximo de Issues.

Parar na hora: `autorizacao-pausar`, ou `p` no painel. Agentes em curso terminam o passo deles, e nada novo é pedido nem executado.
Desligar: `Orquestracao__Esteira__Habilitada=false` e reiniciar; o fluxo supervisionado continua disponível.

## Recuperação automática (AD-142 e AD-144)

Desligada por padrão. Com os limites no host, a esteira continua sozinha, na mesma worktree, o que parou por:

| Causa | Limite por execução |
| --- | --- |
| Rodadas de correção esgotadas, com o revisor ainda pedindo correções | `Orquestracao__Esteira__RodadasAdicionais` (0 a 10) |
| Sessão de escrita encerrada antes do fim (prazo, reinício, credencial curta) | `Orquestracao__Esteira__RetomadasDeEscrita` (0 a 5) |

Veredito "bloqueado", conteúdo alterado depois da revisão, erro desconhecido e limite atingido continuam chamando você. Execução parada
antes de ligar os limites: `esteira-retomar <E…>`.

Issue que a esteira já encerrou por fim de sessão volta sozinha, na mesma worktree, quando há vaga: autorização em vigor, Issue aberta e
em `status:in-progress`. As encerradas por outro motivo só voltam por outra autorização que as liste em refazer (abaixo). Para uma encerrada não voltar, tire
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

## Trocar a autorização com a fila andando (AD-143)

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
- Qualquer mudança de Issues, limite ou prazo: substitua a autorização. Política ou versão de grupo diferente só depois de terminar o que está em curso.
