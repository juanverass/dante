# Sandbox de SO: operação segura e ativação

Guia operacional da composição opt-in do sandbox de SO no Worker. As decisões estão na
[AD-78](../context/ARCHITECTURE_DECISIONS.md#ad-78--sandbox-de-so-para-sessões-de-agente-na-infrastructure-por-perfil-de-provider-e-sem-ativação-341),
que trata do mecanismo, e na
[AD-79](../context/ARCHITECTURE_DECISIONS.md#ad-79--escrita-como-capacidade-conferida-pelo-host-e-composição-opt-in-do-sandbox-de-so-no-worker-343),
que trata da capacidade conferida pelo host. O mecanismo de contenção está no
[contrato de contenção](contencao-de-agentes.md#sandbox-de-so-sobre-a-contenção-341-ad-78).

**Estado atual: não ativado.** O `deploy/systemd/dante.service` e o `appsettings.json` versionados não têm a seção
`SandboxDeSo`. O Worker não compõe o sandbox, e o Claude é recusado como implementador em todos os caminhos. Mesclar o
código não muda isso; o teste `ConfiguracaoVersionadaDoHomelabNaoAtivaAEscritaDoClaude` garante o comportamento.

## O que a composição faz

Com `SandboxDeSo:Habilitado=true`, o Worker, na inicialização:

1. confere Linux, a contenção estrita da AD-63, a seção `SandboxDeSo`, o bubblewrap e o Python da ponte;
2. registra o `SandboxDeSo`, e o `InteractiveAgentProcessLauncher` passa a atender pedidos com sandbox;
3. troca a capacidade de escrita padrão (só o Codex, pela própria CLI) pela que inclui os providers listados em
   `SandboxDeSo:EscritaAutorizada`;
4. reconcilia, antes de a fila reivindicar trabalho, os scopes do sandbox que um Worker anterior deixou vivos.

Qualquer falha nessas conferências impede a inicialização com a causa no log. Nunca existe fallback para execução
sem sandbox.

Com o Claude autorizado, uma etapa de escrita de agente versionado Claude (tarefa ou passo de roteiro) roda assim:
worktree reservada (AD-71), sessão reservada com `bypassPermissions` e sem servidores de ferramentas, e o processo
inteiro da CLI em bubblewrap no scope estrito. A revisão continua numa sessão Codex somente leitura. O papel que revisa
nunca escreve.

## Configuração

Variáveis de ambiente do serviço (`__` separa níveis) ou `appsettings`:

| Chave | Valor | Observação |
| --- | --- | --- |
| `SandboxDeSo__Habilitado` | `true` | Ausente ou `false`: nada é composto, mesmo com o resto da seção. |
| `SandboxDeSo__EscritaAutorizada__0` | `Claude` | Lista explícita, com o nome exato do provider. Vazia: sandbox composto, ninguém escreve por ele. `Codex` é recusado (ele confina pela própria CLI). |
| `SandboxDeSo__Provedores__Claude__PrazoMaximoMinutos` | ex.: `60` | Ao menos uma chave do provider precisa existir para o perfil ser criado. As demais (`MemoriaMaximaMiB`, `TarefasMaximas`, `Egress__N`, `OrigemDaCredencial`, `MargemDaCredencialMinutos`) partem do perfil conhecido do Claude. |
| `SandboxDeSo__Provedores__Claude__ReferenciaDoTokenDeLongaDuracao` | ausente (padrão) | Caminho absoluto da referência do token de longa duração (AD-169), sem link simbólico em nenhum componente: arquivo regular do usuário do Worker, `0600`, até 4096 bytes, com `{"token":"…","venceEm":"2027-12-21T00:00:00Z"}`. Recusada, a escrita do Claude espera e relê a cada minuto. Só o Claude aceita a chave. Com ela, a sessão de escrita recebe o token por descritor num tmpfs do próprio sandbox, sem cópia em disco (AD-170); leitura e revisão seguem com o access token do host. A referência precisa ficar fora de tudo que qualquer sandbox monta (worktrees, Git, cache do NuGet, bases, sockets) e ter um único nome (sem link físico) nem ser (ou estar sob) um bind de um caminho que algum sandbox monte; alcançável ou impossível de identificar, a sessão não abre. Ausente, vale a AD-141. |
| `SandboxDeSo__RaizDoEstado` | padrão `~/.dante/sandbox` | Curta (o socket do proxy precisa caber em 108 bytes), fora da home inteira. |
| `SandboxDeSo__Bubblewrap`, `SandboxDeSo__Python` | padrões `/usr/bin/bwrap`, `/usr/bin/python3` | O Python precisa estar sob `/usr`. |

Também é preciso `Orquestracao:Habilitada` e banco para existir qualquer execução de escrita. Isso é outra
autorização, fora deste guia.

Para vários Claude ao mesmo tempo (AD-96), o host declara as vagas e autoriza o paralelismo:

| Chave | Padrão | Observação |
| --- | --- | --- |
| `Orquestracao__Contas__Claude__SessoesSimultaneas` | 1 | Vagas da conta, somadas entre todos os projetos (máximo 16). |
| `Orquestracao__Contas__Codex__SessoesSimultaneas` | 1 | Idem, para as revisões. |
| `Orquestracao__Contas__<conta>__LimiarPercentual` | 95 | Uso a partir do qual nenhum passo novo começa. |
| `Orquestracao__Fila__Slots` | 1 | Passos simultâneos no Worker; use ao menos a soma das vagas. |
| `Orquestracao__Worktrees__LimiteGlobal`, `…LimitePorRepositorio` | 1 | Escritas simultâneas. |
| `Orquestracao__Worktrees__ParalelismoAutorizado` | `false` | Obrigatório, com contenção estrita, para limite global acima de 1. |

## Requisitos do host

- Linux com systemd de usuário e cgroup v2. O usuário do serviço cria scopes próprios (AD-63) e tem delegação dos
  controladores `memory` e `pids` ao `user@.service`.
- `bubblewrap` com `--disable-userns` (0.8 ou mais recente; validado com 0.11.1), e user namespaces liberados para o
  `bwrap` (no Ubuntu, o perfil AppArmor `bwrap-userns-restrict`).
- `python3` sob `/usr`, porque o perfil do Claude tem egress.
- Contenção estrita: `DANTE_AGENT_CONTAINMENT_MODE` ausente ou `strict`.
- Credencial OAuth do Claude no host com validade maior que o prazo máximo da sessão mais a margem. O D.A.N.T.E. não
  renova a credencial: renovar é papel do host, antes da sessão.

## Queda do Worker e scopes sobreviventes

O bubblewrap roda sem `--die-with-parent` (AD-78), então o scope de uma sessão pode sobreviver a um SIGKILL do Worker.
Três camadas tratam disso:

1. **Reconciliação do sandbox** (`SandboxDeSo.RecuperarAsync`), na inicialização e antes de cada lançamento:
   - para pelo nome exato o scope carregado cujo estado ficou sem dono, porque o kernel solta a trava quando o
     processo morre;
   - depois remove o estado sem seguir links;
   - uma sessão viva segura a trava e nunca é tocada.
2. **Recuperação do ledger** (AD-67): para os scopes registrados por sessões de um boot anterior.
3. **`RuntimeMaxSec`** do perfil: limite final de qualquer scope.

Evidência: `EscritaPorCapacidadeSandboxRealTests.ScopeQueSobreviveAQuedaDoWorkerEhParadoNaReconciliacao` mata um
Worker real com SIGKILL no meio da sessão e confere que o scope continua `active`. Depois confere que a reconciliação o
para e remove o estado, e que o host não foi alterado.

Limite conhecido: se a listagem do systemd falhar, nada é parado nessa passada. O log registra a falha, e o scope
segue limitado pelo `RuntimeMaxSec`.

## Checklist de aprovação para ativar

Ativar é decisão humana, registrada na Issue de ativação (não neste repositório). Antes:

- [ ] Issue própria de ativação aberta e aprovada pelo mantenedor, citando a AD-79 e este checklist.
- [ ] `Orquestracao:Habilitada`, migrations e banco canônico com a sua própria autorização: este checklist não as cobre.
- [ ] HEAD a implantar com CI manual verde e a suíte com PostgreSQL 17 aprovada.
- [ ] No host de produção, com o usuário do serviço:
  `DANTE_TEST_OS_SANDBOX=1 dotnet test --filter "FullyQualifiedName~SandboxDeSoIntegracaoTests|FullyQualifiedName~EscritaPorCapacidadeSandboxRealTests"`
  verde, sem `HOST` nas saídas.
- [ ] Evidência viva `DANTE_LIVE_CLAUDE_SANDBOX=1` (`LiveClaudeSandboxEvidenceTests`) recente com a versão instalada do
  Claude Code. Ela consome cota.
- [ ] Credencial do Claude no host com validade suficiente e processo de renovação definido.
- [ ] Revisão do perfil efetivo:
  - egress só `api.anthropic.com:443`;
  - prazo, memória e tarefas adequados;
  - nenhuma variável de credencial no ambiente do perfil ou do repositório.
- [ ] Repositórios que receberão escrita sem credencial no config Git (o sandbox recusa a montagem) e sem segredos
  rastreados.
- [ ] Revisor do grupo é um agente Codex (revisão confinada somente leitura). O papel implementador e o revisor são
  agentes distintos.
- [ ] Plano de reversão: remover `SandboxDeSo__Habilitado` (ou a linha de `EscritaAutorizada`) e reiniciar. Planos e
  passos ainda não iniciados passam a ser recusados. Uma sessão em andamento termina pelo cancelamento (`/cancel`) ou
  pelo prazo do scope.
- [ ] Depois de reiniciar com a configuração: o log `Sandbox de SO na inicialização` aparece, e uma tarefa de escrita
  de teste num repositório descartável confirma o fluxo, com o checkout principal intacto.

## Validação

```text
dotnet test --filter FullyQualifiedName~EscritaPorCapacidadeTests                                   # sempre
DANTE_TEST_POSTGRES=… dotnet test --filter FullyQualifiedName~TarefaPelaFilaEndToEndTests             # PostgreSQL
DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~EscritaPorCapacidadeSandboxRealTests  # bwrap real
dotnet test --filter FullyQualifiedName~FerramentasNoSandboxTests                                    # leitura isolada (AD-105)
DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~FerramentasNoSandboxRealTests        # leitura isolada, bwrap real
```
