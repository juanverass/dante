# Contenção nativa de sessões interativas

A contenção pertence a `Dante.Infrastructure.Agentes`; o domínio e a aplicação não
recebem referências a systemd, cgroups ou Win32. Substitui a garantia baseada em
observação da AD-17. Não altera os executores one-shot nem o Brain.

## Contrato e disponibilidade

- Padrão: **estrito**. Cada CLI só executa depois de estar associada à contenção.
  Falha de criação/associação impede o lançamento. Falha de observação/encerramento
  ou prazo excedido faz `Completion` falhar. Sucesso exige raiz encerrada e grupo vazio.
- `DANTE_AGENT_CONTAINMENT_MODE=compatibility` é a única seleção por ambiente do
  caminho legado. A API aceita também opções explícitas, úteis para testes de protocolo.
  Não há detecção que degrade automaticamente. Valor desconhecido recusa lançamento.
- Compatibilidade publica aviso no log e em `AvisoDeContencao`, com
  `ContencaoNativa=false`. Só confirma a saída dos descendentes observados;
  filhos criados/reparentados entre snapshots podem sobreviver.
- O prazo de limpeza continua compartilhado (5 segundos). Cancelamento do lançamento
  impede liberar o bootstrap e tenta limpar a unidade exclusiva. Cancelamento de uma
  escrita não encerra a sessão. Stop/Dispose/Kill repetidos compartilham a limpeza nativa.

A configuração é uma proposta de código para revisão, não uma mudança aplicada ao
serviço ativo. Não executar instalador, daemon-reload ou migração operacional para
experimentar esta funcionalidade.

## Linux: escopo transitório de usuário por agente

`systemd-run --user --scope` associa seu próprio processo à unidade antes de `exec`.
Uma unidade aleatória `dante-agent-<guid>.scope` é criada por lançamento, com descrição
fixa, KillMode=control-group, SendSIGKILL=yes e TimeoutStopSec=3s.

O bootstrap usa um script fixo com `/usr/bin/bash -p`, que ignora `BASH_ENV` e funções
exportadas. Executável e argumentos são encaminhados literalmente. O bootstrap anuncia
`identificador-aleatório:PID` antes de iniciar o protocolo do agente. O lançador consome essa
linha, confere a identidade do processo original e compara o campo `Pid` em `/proc/self/fdinfo`
com o PID anunciado.

A liberação usa um pipe dedicado por lançamento (#381, AD-93). As duas pontas nascem com
`O_CLOEXEC` e a escrita é atômica e não bloqueante. O bootstrap abre a ponta de leitura por
`/proc/<lançador>/fd/<n>` como fd 3. O lançador confirma o inode, a identidade por pidfd e
o cgroup do scope e repete as conferências imediatamente antes de escrever a autorização.
Só o SHA-256 da mensagem vai no argv. A mensagem contém um segredo aleatório de 256 bits que
o lançador escreve somente após concluir as verificações. O bootstrap confere o resumo com
`/usr/bin/sha256sum`, exige EOF após a mensagem e fecha o fd 3 antes do exec. O verificador
também executa com o fd 3 fechado. Os fluxos do agente não transportam a autorização.

EOF antes de uma mensagem completa, dados adicionais, pipe inacessível, falha de verificação
ou prazo esgotado fazem o bootstrap sair sem executar o alvo. O lançador tem cinco segundos
para autorizar e fecha o pipe antes da limpeza em caso de falha. O bootstrap também limita
suas leituras para evitar espera indefinida, inclusive se outra ponta de escrita ficar aberta.
O processo que consegue abrir o pipe por `/proc` pode causar recusa ou atraso, mas o resumo
público não concede autorização. O mecanismo pressupõe que o sistema protege a memória do
lançador e a integridade dos executáveis.

A barreira independe de SIGSTOP/SIGCONT e do estado reportado pelo kernel. Sob ptrace, a
barreira anterior esperava `T` e abortava quando o kernel reportava `t (tracing stop)`.

Em `--scope`, a implementação upstream de systemd-run v259 chama `execvpe` depois de
StartTransientUnit e de aguardar a ativação; diferentemente de `--service`, não delega
esse exec ao manager. Os PIDs do processo iniciado e do bootstrap coincidem na versão
avaliada (systemd 259), mas essa igualdade agora é **medida pelo handshake**, não inferida de Process.Id.
A versão que anunciar PID distinto é recusada explicitamente antes da liberação, pois o
monitor usa o processo original do scope; não se tenta adaptar por polling ou liberar
um comando cuja identidade não foi confirmada.
A CLI e todos os filhos criados diretamente por fork/exec nascem nesse grupo, mesmo
com setsid, duplo fork ou saída do pai entre snapshots. Não existe migração posterior
do processo de agente. O PID se conserva no exec. Isto acrescenta um bootstrap shell
interno à AD-17; comandos da CLI continuam em ArgumentList, nunca viram código shell.

XDG_RUNTIME_DIR e DBUS_SESSION_BUS_ADDRESS adicionados para conectar o bootstrap ao
manager são removidos antes de exec, quando não faziam parte do ambiente autorizado
da CLI. Segredos não são passados em --setenv nem em descrições de unidade.
`--expand-environment=no` preserva argumentos literais com `$`.

Ao sair o principal, ou em Kill, a infraestrutura solicita stop **somente dessa unidade**.
O manager encerra o grupo inteiro, inclusive filhos reparentados, e aguarda a parada.
A confirmação lê `cgroup.events: populated 0`; remoção do diretório do escopo numa
hierarquia ainda acessível também demonstra que ficou vazio. Enviar sinal sozinho não
constitui confirmação. Estado desconhecido e falhas de leitura não equivalem a vazio.

Em falhas de inicialização, a limpeza tem três etapas independentes, sempre tentadas:
encerrar/aguardar o bootstrap, parar a unidade e confirmar raiz encerrada + contenção
vazia. Cada etapa tem até 5s e token próprio, independente do lançamento cancelado.
Timeout/sinal recusado não pula stop; falha/timeout de stop não pula confirmação.
A falha original e todos os erros de limpeza são agregados, sem declarar sucesso.
Quando o caminho do cgroup ainda não foi capturado, a confirmação consulta LoadState,
ActiveState e ControlGroup da unidade exclusiva. Unidade ausente só é aceita com
resposta positiva do manager e saída da raiz confirmada; erro genérico não equivale
a unidade inexistente. No encerramento normal, o prazo compartilhado de Completion
permanece 5s. A limpeza de inicialização pode consumir até três prazos separados;
liberar recursos dos subprocessos de controle também tem espera limitada.

O orquestrador limita a espera, não interrompe à força uma Task que ignore o token.
Os delegates de produção devem cooperar com cancelamento; os subprocessos de controle
possuem encerramento/liberação próprios. O teste com delegate não cooperativo comprova
que a etapa seguinte é tentada, não que a Task anterior tenha sido abortada. Não
acrescentar delegate não cooperativo sem estratégia própria de encerramento.

Requisitos: cgroups v2, systemd-run com `--expand-environment=no` (systemd >=254),
user manager acessível, `/bin/sh`, `/proc` e libc com pidfd_open/pidfd_send_signal.
Não exige Delegate=yes no Worker, porque a unidade é criada pelo manager fora de seu
cgroup. Não escreve no cgroup do Worker e não usa cgroup.kill compartilhado.

O usuário do serviço precisa poder criar escopos próprios. O código não instala,
reinicia ou modifica unidade persistente. Testes reais usam apenas suas próprias
unidades transitórias. Outro manager/namespace requer acesso explícito no laboratório.

## Sandbox de SO sobre a contenção (#341, AD-78)

A contenção acima é ciclo de vida, não sandbox. Uma sessão que pede `AgentProcessRequest.Sandbox` recebe, além dela, um
sandbox de sistema operacional aplicado de fora ao processo inteiro da CLI: o comando entregue à `ContencaoSystemd` é o
`bwrap`, com todos os namespaces, `--disable-userns`, `/usr` só leitura, `/etc` sintético, HOME novo e as raízes da
sessão como únicas montagens graváveis (só em escrita). O `.git` da worktree e o diretório Git comum ficam só leitura, e
`/`, `/home` e `/run` são remontados só leitura depois das montagens. O scope recebe `RuntimeMaxSec`, `MemoryMax`,
`MemorySwapMax=0`, `TasksMax`, `CollectMode=inactive-or-failed` e `OOMPolicy=continue` (systemd 253 ou mais novo), todos de formato
fixo e validado. No estouro de memória morre só o processo que o kernel escolheu, e o comando volta ao agente com o código 137 (AD-156).

- A rede sai só pelo proxy CONNECT do Worker, com a allowlist exata do perfil do provider, por um socket Unix 0600
  montado só leitura. Uma ponte fixa dentro do sandbox apenas repassa bytes.
- A credencial do Claude é só o access token (sem refresh), e a sessão é recusada se ele vence antes do prazo dela.
- O ambiente é montado do zero e chega pelo processo, nunca pelo argv.
- O estado da sessão (`<raiz>/<id>`, 0700) é removido sem seguir links depois de o scope ficar vazio. Se algo falhar,
  a limpeza de órfãos antes de cada lançamento o remove. Sem `--die-with-parent`, o scope pode sobreviver à queda do
  Worker: a reconciliação (#343) para o scope cujo estado ficou sem dono e só então remove o estado.
- Sem `SandboxDeSo` composto, em compatibilidade ou por qualquer outra porta (executor one-shot), o pedido é recusado.

O Worker só compõe o `SandboxDeSo` com `SandboxDeSo:Habilitado=true` explícito (AD-79, #343). A escrita do Claude exige
ainda o Claude em `SandboxDeSo:EscritaAutorizada`. A configuração atual não liga nenhum dos dois. Operação, requisitos e
checklist de ativação: [sandbox-de-so.md](sandbox-de-so.md). Validação:

```text
dotnet test --filter FullyQualifiedName~SandboxDeSoTests                                  # sempre (sem bwrap)
DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~SandboxDeSoIntegracaoTests # bwrap + systemd de usuário
DANTE_TEST_OS_SANDBOX=1 DANTE_TEST_SANDBOX_TOOLCHAIN=1 dotnet test --filter FullyQualifiedName~SandboxDeSoToolchainTests
DANTE_LIVE_CLAUDE_SANDBOX=1 dotnet test --filter FullyQualifiedName~LiveClaudeSandboxEvidenceTests  # Claude real, consome cota
```

Requisitos: os da contenção mais `bubblewrap` com `--disable-userns` (0.8 ou mais recente; validado com 0.11.1), user
namespaces liberados para o `bwrap` (no Ubuntu, perfil AppArmor `bwrap-userns-restrict`), `python3` sob `/usr` quando
o perfil tem egress, e a delegação dos controladores `memory` e `pids` ao `user@.service`.

## Escopo Linux; Windows retirado

Por decisão do mantenedor, o backend Windows/Job Objects e seu teste nativo foram
removidos desta entrega. O modo estrito é recusado explicitamente fora do Linux,
antes de iniciar qualquer backend, sem fallback automático. Homologar Windows deixou
de ser critério de integração desta PR Linux; eventual retomada exige nova autorização
e testes em runner Windows. Compilação não serve como homologação.

O modo de compatibilidade continua sendo o legado, somente por opção explícita e com
aviso de garantia inferior; não é uma oferta de contenção nativa Windows nem motivo
para divulgar suporte multiplataforma. Referências históricas a WSL (kernel Linux)
e rotinas legadas não representam reintrodução do backend removido.

## Compatibilidade e limites

Claude stream-json e Codex app-server já usam stdin/stdout sem terminal. Mantêm
executable, cwd, argumentos, ambiente filtrado e pipes. Shells/auxiliares normais
herdam a contenção. Processos existentes não são retroativamente incorporados.

Isto é gerenciamento de ciclo de vida, **não sandbox contra código malicioso**:
processos com o mesmo usuário podem solicitar a outros serviços que executem tarefas
fora da árvore; WMI/serviços Windows e criação de unidades Linux externas não são
filhos diretos. Não prometer contenção de brokers nem de processos que deliberadamente
alterem associação com privilégios do host. CLIs reais requerem homologação separada,
incluindo uso de shells, sandbox próprio do Codex, autenticação e MCP; `--version` e
probes/fakes não equivalem a homologação funcional de uma sessão autenticada.

## Validação reproduzível

`DANTE_TEST_NATIVE_CONTAINMENT=1 dotnet test tests/Dante.Tests --filter FullyQualifiedName~ContencaoNativaTests`

Sem opt-in, integração nativa gera skip explícito. Com opt-in, indisponibilidade é falha,
não skip. Os testes de contrato com contenção falsa executam sempre, cobrindo ordem de
Completion, falha de observação e timeout. Testes de protocolo existentes selecionam
compatibilidade explicitamente; não se confundem com evidência de contenção nativa.

O teste da barreira registra PID inicial, PID anunciado, PID do pidfd, horário de início,
unidade, caminho do cgroup e o pipe da barreira no TRX. Um arquivo marcador, escrito somente pela
CLI simulada, está ausente durante a barreira e só aparece após a liberação. A semântica do script
(liberação, EOF, linhas inválidas, escritor sem token, pipe inacessível, fd 3 fechado no alvo) roda
sem systemd em qualquer Linux; a leitura de cota real da composição com o fake codex roda com e sem
strace (`BarreiraDoBootstrapTests`). Outro teste
cria dois forks com setsid, aguarda a saída do intermediário, comprova associação dos
filhos reparentados ao mesmo scope e verifica limpeza após morte inesperada da raiz.
Os registros não incluem variáveis de ambiente, argumentos de tarefas ou segredos.

Cobrir filhos após EOF, quatro níveis, saída abrupta, parada forçada, concorrência,
argumentos/ambiente, indisponibilidade do manager, executável ausente e shell com setsid.
Repetir cenários críticos 100 vezes e três suítes completas com PostgreSQL descartável.
Não declarar suporte Windows ou determinismo global com base nesta entrega Linux. Não mascarar falhas
preexistentes de Telegram/continuidade.

Fontes primárias:

- [systemd-run: ordem de criação de scope e exec](https://github.com/systemd/systemd/blob/v259/src/run/run.c).
- [systemd-run: scopes e expansão de ambiente](https://man7.org/linux/man-pages/man1/systemd-run.1.html).
- [cgroups v2: herança e populated](https://docs.kernel.org/admin-guide/cgroup-v2.html).

Evidência de execução: [validação Linux da PR #283](evidencias/contencao-linux-pr283.md).

Escopo final e comparação com a base: [fechamento Linux da PR #283](evidencias/fechamento-linux-pr283.md).
