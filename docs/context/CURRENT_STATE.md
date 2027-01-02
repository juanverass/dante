# Estado atual

Retrato **substituível** do D.A.N.T.E. em `main`. Descreve o HEAD, não uma sessão: quem
muda o estado do projeto reescreve a parte afetada em vez de acrescentar entradas. O
histórico consolidado fica em [DEVELOPMENT_HISTORY](DEVELOPMENT_HISTORY.md).

Estado de Issues em andamento (worker, branch, handoff) **não** vive aqui: vive nas
próprias Issues e PRs do GitHub. Para o estado vivo do backlog, consulte o GitHub.

Última revisão: 2026-10-07, com isolamento (#150), fontes (#158), auditoria/exportação (#149), construção seletiva de contexto (#140), Brain por conversa natural (#157), continuidade do Brain nas sessões (#145) e métricas de continuidade (#148), e estrutura física da Infrastructure (#196), e convenção feature-first da Application (#203), e mappings da Application por feature (#204), e validação de entrada da Application (#205), e decomposição da conversa Brain (#206), e políticas puras de qualidade/contexto/métricas (#207), e administração de banco/migrations (#199), e composição modular da Infrastructure (#200), e ownership da composição na Application (#208), e regras arquiteturais executáveis da Application (#209), e Google Sheets como ferramenta genérica de planilhas (#224).

## Marcos

| Marco | Situação |
| --- | --- |
| MVP 1 — Telegram → D.A.N.T.E. → Claude/Codex → Telegram (Epic #1) | concluído |
| MVP 2 — Context-aware orchestration (Epic #18) | concluído |
| Agent Harness v1 (Epic #40) | concluído |
| MVP 3 — Conversational Context (Epic #32) | concluído (#33–#38); fechamento da Epic por decisão humana |
| Interactive Agent Sessions (Epic #60) | concluído |
| Mídias no Telegram (Epic #92) | em andamento: spike #93, recebimento #94, imagens aos agentes #95, áudio e vídeo #96, artefatos #97 e imagem para LinkedIn #98 entregues; #99 pendente |
| Cotas de uso pelo `/uso` (Epic #114) | entregue: spike #115 (AD-31), `/uso` com Codex (#116) e Claude (#117); fechamento da Epic por decisão humana |
| Limpar e compactar contexto (Epic #118) | entregue: spike #119 (AD-32), `/clear` (#120) e `/compact` (#121); fechamento da Epic por decisão humana |

## Funcionalidades disponíveis

- bot Telegram por long polling com allowlist de usuários; o `HttpClient` exclusivo do Telegram conecta com Happy
  Eyeballs (RFC 8305: famílias intercaladas, nova tentativa a cada 250 ms, perdedoras canceladas e descartadas), de
  modo que um IPv6 que não responde ao SYN não impede o IPv4 antes do `HttpClient.Timeout` de 100 s; polling e conexão
  registram duração, status, versão HTTP, família, tipos de exceção e origem do cancelamento, sem token, URL ou conteúdo;
- `/ping`;
- `/uso claude|codex` (#116, #117, AD-31): percentual usado da janela de sessão do provedor e da semana, e tempo até a
  janela de sessão renovar, da conta autenticada na CLI (inclusive uso fora do D.A.N.T.E.). Consulta num processo
  efêmero da CLI no workspace geral, sem sessão, turno ou cache: Codex por `account/rateLimits/read` (janelas
  reconhecidas pela duração, outros buckets à parte), Claude pelo `get_usage` experimental do stream-json (`five_hour`
  e `seven_day`, semanas por modelo à parte). Métrica ausente é "indisponível", reset vencido não é renovação, e erros
  de login, API key/provedor de nuvem, CLI antiga, timeout (20 s) e serviço são acionáveis;
- `/help` mostra comandos por categoria com descrições, exemplos fictícios e escopo das
  preferências/sessões/jobs; `/help comando` ou `/help /comando` detalha a sintaxe sem consultar
  dados locais; comandos desconhecidos orientam para `/help` (#106);
- `/claude [@alias] <prompt>` e `/codex [@alias] <prompt>`;
- General Mode em workspace isolado e Repository Mode por `@alias`;
- `/repos` e `/repo add|show|remove`;
- repositórios vinculados (#232, AD-58): `/repo link|unlink|links` cadastram vínculos direcionais e diretos entre
  aliases; execuções no principal (one-shot e sessões, Claude e Codex) dão acesso de leitura e escrita aos checkouts
  vinculados, congelados no início, só com o ambiente do principal e com o contrato multirrepositório de entrega
  (branch e PR por repositório, referência cruzada, relato por repositório em falha parcial). Vínculo inválido
  recusa a execução; `/repo remove` remove os vínculos para o alias; `/status` mostra `@principal + @vinculado`.
  Sobreposição é verificada no caminho físico (symlinks/junctions, sem diferenciar maiúsculas). O fim de cada job e o
  `/status` de sessões vivas mostram, por repositório, branch, arquivos sem commit e commits não enviados;
  `unlink`/`remove` listam sessões e jobs que ainda acessam o vinculado e como encerrá-los;
- `/repo env set|bind|list|remove` com segredos por referência ao host;
- `/status` com contexto de cada job e `/cancel <jobId>`, ambos só com os jobs do próprio usuário (#305);
- `/ci [@alias] <PR>` e a pergunta natural "como está o CI do PR 12 do @alias?" (#238, AD-77): estado do CI do commit
  atual do PR, por workflow, com links do PR e das execuções, sob demanda; exige conexão de CI no host para o alias;
- configurações do assistente em `~/.dante/settings.json` (agente padrão, Claude quando
  não configurado; repositório ativo, modo padrão, modelos e esforço por usuário);
- `/agent` e `/agent set claude|codex` para consultar e alterar o agente padrão; com sessão ativa, `/agent` e
  `/use` mostram também a sessão (agente e contexto) que recebe as mensagens comuns (#38);
- `/model` e `/model claude|codex [<modelo>|default]`: preferência persistida por usuário
  e agente, validada no catálogo das CLIs (cache de dez minutos), usada nas novas sessões
  e nos one-shot explícitos; `/session start ... model=<modelo>` permite override local
  e `model=default` retorna ao padrão da CLI naquela sessão. Modelo fica fixo e visível
  em `/status`; preferência indisponível recusa novas execuções e orienta nova escolha
  ou retorno ao default, sem troca silenciosa (AD-25);
- `/effort` e `/effort claude|codex [<nível>|default]`: preferência por usuário/agente
  validada nos níveis anunciados pela CLI para o modelo escolhido, aplicada às novas
  sessões e one-shot; override `effort=<nível>|default` em `/session start`, esforço
  fixo entre turnos e visível em `/status`, independente de permissões (AD-26);
- conversa session-first (AD-23): mensagem sem slash command abre uma sessão interativa do
  agente padrão no contexto atual, ou continua a sessão ativa, e mostra essencialmente a
  resposta do agente, com progresso curto e indicador "digitando…"; `/claude` e `/codex`
  seguem como execução one-shot com Job ID; slash command desconhecido responde erro e não
  inicia agente;
- recebimento de imagens (#94, AD-29): fotos, prints como arquivo e álbuns de usuários autorizados são
  baixados com limite de tamanho e tempo, validados pelo conteúdo (JPEG/PNG/GIF/WebP, 7 MB, 8000 px) e guardados
  como pendentes em `~/.dante/attachments`, por usuário e contexto, com uma confirmação por álbum, linha em
  `/status`, descarte na troca de contexto, expiração em 10 min e limpeza de sobras na inicialização; áudio,
  vídeo e outros arquivos são recusados sem download;
- imagens aos agentes (#95, AD-29): a legenda é o pedido (turno da conversa, fila durante turno ativo, ou one-shot
  com `/claude`/`/codex`), e sem legenda o próximo texto (mensagem, `/steer`, `/claude`, `/codex`) leva todos os
  pendentes, na ordem; Claude recebe blocos `image` na sessão e `Read` + `--add-dir` no one-shot, Codex recebe
  `localImage` no turno e no steer e `-i` no one-shot; anexos sem suporte são recusados antes do agente; os arquivos
  ficam no diretório da sessão ou do job e são apagados quando ela ou ele termina;
- áudio e vídeo aos agentes (#96, AD-29): voz, áudio, vídeo e video note são baixados (até 20 MB, contêiner conferido
  pelo conteúdo) e ficam pendentes como as imagens, ou são recusados antes do download quando faltam as ferramentas
  locais (`ffmpeg`/`ffprobe`, `whisper-cli` e o modelo `~/.dante/models/ggml-small.bin` ou `DANTE_WHISPER_MODEL`).
  Antes de o turno chegar ao agente, o D.A.N.T.E. transcreve a fala com timestamps (whisper.cpp) e amostra até 6
  quadros por vídeo, enviados como imagens; o texto declara a proveniência e o que não foi analisado (além de 10 min,
  entre quadros, sem trilha de áudio). Na sessão, a preparação roda dentro do turno já aberto: a fila mantém a ordem,
  `/session stop` cancela as ferramentas e falha encerra só aquele turno; no one-shot, roda dentro do job, e `/cancel`
  a interrompe. `/steer` não leva áudio nem vídeo e aceita só texto durante a preparação; limite de 10 min de processamento por mensagem;
- arquivos produzidos (#97, AD-29): imagem gerada pela sessão do Codex (`imageGeneration.savedPath`) é enviada sozinha,
  e `/send <caminho>` envia um arquivo do diretório da sessão ativa; caminho real validado contra a raiz do canal
  (symlinks resolvidos), até 50 MB, sem nomes de credencial, e nunca de sessão com segredos vinculados; imagem vai
  como foto e documento original, o resto como documento; cópia privada para retry, `/resend F000001` e `/status`;
- imagem para LinkedIn (#98, AD-29): `/vitrine <pedido>` (ou como legenda dos prints) abre um turno da conversa em que o
  agente responde só textos e arranjo num JSON validado (formato, título, subtítulo, cor, etiquetas, destaque, rodapé); o
  D.A.N.T.E. monta o PNG localmente com `ffmpeg`, colando os prints sem alteração (cantos arredondados, sombra,
  etiquetas), e o envia pelo canal de arquivos da #97. Ajustes são novos `/vitrine` na mesma conversa e geram versões
  `vitrine-T…-vN.png`; exige sessão ociosa; sem `ffmpeg`, recusa antes do agente; fonte Inter quando instalada, senão
  DejaVu Sans;
- planilhas (#224, AD-55): `/google connect|status|disconnect` conecta uma conta Google por OAuth local (callback
  loopback no WSL, PKCE, credencial cifrada, renovação automática, revogação) e `/planilha add|show|remove` e
  `/planilhas` cadastram planilhas por URL/ID com alias. Sessões iniciadas com a conta conectada recebem o servidor MCP
  `dante_planilhas` (Claude e Codex), com ferramentas genéricas para descrever, ler intervalos A1, buscar texto,
  atualizar células/intervalos, escrever por referência e acrescentar linhas; leitura sem aprovação, escrita pelo modo
  da sessão, alvo ambíguo/fórmula/mesclagem/limpeza em massa recusados, valor anterior e auditoria local por célula;
  XLSX existente no Drive tem caminho opcional por ID, sem conversão: habilitar API Drive,
  `Google__PermitirXlsxNoDrive=true` e reconectar. Mantém formato/ID/estilos e partes não
  alteradas, com versão esperada e ETag/If-Match; leitura bruta e cache de fórmulas, sem cálculo local;
- `/use @alias`, `/use general` e `/use`: repositório ativo por usuário, persistido em
  `~/.dante/settings.json` e usado por toda execução sem `@alias` explícito (AD-14);
- resolvedor único de agente e contexto (AD-27): `/claude`/`/codex` → agente padrão;
  `@alias` explícito → repositório ativo → General. Overrides valem para uma execução e
  não alteram preferências; alias desconhecido, ativo inválido e prompt vazio recusam sem
  iniciar agente. O início de um one-shot cujo agente ou `@alias` difere do padrão avisa que o override vale só
  para aquela execução (#38).
- `/session start|list|select|stop|close` e `/steer`, com fila durante o turno e eventos
  agrupados no Telegram em linhas inteiras; `/agent set` e `/use` avisam quando a sessão ativa
  continua com outro agente ou contexto; numa sessão Claude, texto de usuário iniciado por `/` (inclusive em
  `/steer` e com anexos) é recusado antes de interromper, enfileirar, levar anexos ou escrever ao processo, porque a
  CLI o executaria como comando (#128, AD-32); no Codex segue como texto;
- `/clear` (#120, AD-32): limpa a conversa da sessão ativa ociosa mantendo sessão, agente, contexto, modo, modelo e
  esforço — Claude pelo `/clear` interno do driver (confirmado por `conversation_reset`, novo `session_id`), Codex por
  thread nova no mesmo processo, trocada só após confirmação; recusa mantém a conversa anterior, confirmação incerta
  encerra a sessão; anexos pendentes e imagens da conversa anterior são descartados;
- `/compact` (#121, AD-32): compacta a conversa da sessão ativa ociosa com ao menos uma resposta, mantendo sessão, id
  upstream e configurações — Claude pelo `/compact` interno (confirmado por `compact_boundary`, com tokens antes/depois
  exibidos), Codex por `thread/compact/start` (turno próprio da CLI, sem métrica). Roda em segundo plano com aviso de
  início e de fim; enquanto isso a sessão recusa mensagens, `/clear` e troca de modo, `/status` mostra "compactando" e
  `/session stop` cancela (histórico mantido); limite de 10 min; confirmação incerta encerra a sessão;
- entrega de resultados de jobs e eventos de sessão com retry/backoff, estado independente
  da execução em `/status` e recuperação de partes pendentes por `/resend` (AD-21).
- `/mode` consulta e escolhe o modo de trabalho das novas sessões — `manual` (aprovação), `auto`
  (automático) ou `plan` (planejamento) —, com padrão por usuário persistido em
  `~/.dante/settings.json`; `/session start` aceita modo explícito. `/mode session <modo>` (#108)
  troca somente na sessão ativa ociosa: Claude confirma via controle, Codex aplica no próximo
  turno da mesma thread e exige confirmação das políticas; `/status` e `/mode` distinguem
  perfil efetivo e troca pendente. Turno ativo/fila/requests pendentes recusam sem interrupção
  automática; recusa mantém modo anterior, confirmação incerta encerra a sessão com erro.
  `/status`, `/mode` e `/session start` mostram o modo, sem aviso na abertura implícita, e
  modo não suportado pelo agente é recusado antes de iniciar (AD-24). `/permissions` segue como interface de baixo nível do mesmo
  padrão. `/approve`, `/approve-session`, `/deny` e `/input` respondem a
  solicitações correlacionadas por sessão, turno e request, com expiração em cinco minutos
  e estado pendente em `/status` (AD-22).
- Codex em sessão `auto` usa `on-request` + `auto_review`: pedidos de acesso são avaliados
  automaticamente pela CLI, como no `/codex`; recusas continuam possíveis. O driver exige
  confirmação do revisor pela CLI e a configuração vale para novas sessões; evidência real
  na CLI 0.159.3 criou uma branch Git e consultou o GitHub sem aprovação humana.
- input humano por botões e Reply (#105, AD-30): uma pergunta com até dez opções curtas
  oferece botões; texto livre, opções extensas e múltiplas perguntas usam Reply à mensagem
  original, correlacionada por usuário/chat/message_id e validada pelo registry; várias respostas
  seguem a ordem das perguntas, separadas por `|`. `/input` continua aceito e aparece como
  instrução somente nos transportes sem suporte; segredos ocultam perguntas e opções. A mensagem
  é atualizada após resposta, expiração, interrupção ou fechamento; Reply incorreto/tardio é
  recusado sem abrir novo turno. Mensagens comuns sem Reply continuam na conversa, sem adivinhação;

- respostas técnicas renderizam blocos fenced Markdown como código nativo do Telegram,
  com linguagem, escape de HTML e divisão em partes válidas; comandos multiline/extensos
  usam blocos `bash`, com fallback para texto simples em rejeição de markup e recuperação
  por retry e `/resend` sem reexecutar agentes (#81); comandos respeitam a ordem da prosa
  anterior e aguardam a liberação segura de caudas de segredo retidas;
- aprovações oferecem botões inline com validação de dono, turno, request e expiração;
  `/approve`, `/approve-session` e `/deny` seguem aceitos manualmente, mas as instruções só
  aparecem na mensagem quando o transporte não suporta os botões (#104), inclusive com
  detalhes ocultos por segredos; o botão e o comando de aprovação na sessão dependem do suporte do agente;
- execução como serviço systemd do usuário no WSL (`deploy/dante-service.sh`), com restart em
  falha, stop gracioso, logs no journald e distro iniciada no logon do Windows por tarefa agendada
  (AD-28);

Detalhes de uso: [README](../../README.md).

## Limitações atuais

- jobs e sessões vivem em memória e se perdem ao reiniciar; com o ledger ligado (`Orquestracao:Habilitada`, AD-66), o histórico e os códigos `J…`/`S…` persistem, e os jobs passam pela fila durável (AD-67): um por vez, recusados sem banco, e após reinício o job interrompido não é repetido (o pedido não é guardado); o mesmo vale para `/tarefa` (somente leitura, cancelada com aviso depois de um reinício); sessões continuam espelhadas best-effort e não são retomadas;
- `/uso claude` depende do `get_usage` **experimental** do Claude Code (pode mudar a cada versão; formato desconhecido
  vira "CLI sem suporte") e a CLI pode responder com leitura própria de até 1 min, ou até 1 h quando o serviço falha,
  sem informar a idade; contas por API key ou provedor de nuvem não têm cota de assinatura nas duas CLIs (AD-31);
- como serviço, o D.A.N.T.E. fica disponível a partir do logon no Windows, não do boot (AD-28);
- tarefa de escrita (`/tarefa … escrever`, AD-71):
  - só com agente cujo confinamento o host confere (AD-79): na configuração atual, só o Codex;
  - numa worktree por execução, uma por vez por padrão; mais de uma só com paralelismo autorizado e contenção estrita (AD-96);
  - deixa alterações não commitadas, sem commit, push ou PR pelo D.A.N.T.E. ou pelo agente.

  A escrita via Claude exige a composição opt-in do sandbox de SO (`SandboxDeSo:Habilitado=true`, AD-78) e o Claude
  em `SandboxDeSo:EscritaAutorizada`. O mecanismo está pronto e testado com bubblewrap real, mas não está ativado no
  homelab: ativar depende do [checklist](../development/sandbox-de-so.md#checklist-de-aprovação-para-ativar) e de
  decisão humana. Tudo isso, como a fila durável (AD-67), só funciona com `Orquestracao:Habilitada`, que não está ativa
  no homelab;
- repositórios vinculados (AD-58): o D.A.N.T.E. não executa `git`/`gh` de escrita; branches, PRs e referências
  cruzadas são do agente, guiado pelo contrato multirrepositório, e só o estado local de cada checkout é observado (a
  existência real dos PRs não é rastreada). Sessões e jobs em andamento mantêm o acesso após `unlink`/`remove` até
  serem encerrados. Não há concessão de variáveis do vinculado, bloqueio de checkout nem `/send` de arquivos do
  vinculado; junctions do Windows seguem a resolução de links do .NET e não foram exercitadas em teste. O cenário real front + back com as CLIs e PRs no GitHub não foi exercitado:
  os testes usam as CLIs simuladas, e a confirmação de `writableRoots` do `app-server` foi conferida na codex-cli
  0.159.3;
- sessões interativas e resultados recentes de entrega ficam apenas em memória; ao
  reiniciar o Worker, sessões e saídas pendentes não podem ser recuperadas;
- perfil `full` não é oferecido, pois não há mapeamento comum validado entre as CLIs;
- input humano do Codex só aparece no perfil `plan` (limitação do `app-server`, AD-19);
- streaming longo ainda chega em várias mensagens (uma por lote de linhas); editar uma única
  mensagem progressivamente não está implementado;
- a validação real foi feita contra as CLIs instaladas com a API do Telegram simulada; o
  dogfooding pelo Telegram real depende do bot do usuário;
- leitura de Issues/PRs e seleção de candidatas da esteira (#346, AD-80): mecanismo pronto e testado contra o GitHub
  simulado, mas **sem App, chave, política nem consumidor no homelab**. Nada chama a seleção, e sem conexão ela
  responde `NaoConfigurado` sem rede. A permissão `Contents: read` da App ainda precisa ser confirmada numa instalação
  real;
- escrita no GitHub pelo gateway da AD-72 (#350, AD-82; consumidor #352, AD-83): claim, publicação de branch, PR,
  comentário de revisão e `status:in-progress → status:review` como ações protegidas, pedidas pelo dono em `/github`,
  aprovadas em `/acoes` e executadas uma vez pelo consumidor, testadas contra o GitHub simulado, Git real e
  PostgreSQL 17, mas **sem escrita na conexão e sem App com escrita no homelab**: um pedido lê e é recusado, e nenhuma
  execução escreve. A esteira não pede mutações (só o dono). Sem merge pelo D.A.N.T.E.;
- plano Sombra da esteira (#359, AD-85): caso de uso somente leitura que monta o plano auditável (Issue e SHA base,
  agentes, cotas, etapas, gates a–h), testado contra o GitHub simulado e PostgreSQL 17. O único consumidor é a CLI
  `dante esteira plano`, em modo local (#361, AD-86) ou remoto (#362, AD-87); nenhum comando do Telegram. No homelab, sem App, política nem
  grupo, o plano sai `Bloqueado` com os gates não configurados;
- CLI `dante` (#361, AD-86): modo local (no próprio host, com a configuração de quem executa) e **modo remoto
  implementado sem ativação** (#362, AD-87): o endpoint autenticado da WebApi vem desabilitado, a WebApi não roda
  como serviço no homelab e nenhuma porta, certificado, Tailscale ou firewall foi configurado. Usar a CLI no Windows
  contra o homelab exige, com autorização operacional: subir a WebApi com a configuração do plano, habilitar
  `CliRemota`, declarar o hash do cliente e expor o host com TLS, seguindo o
  [checklist de ativação](../development/cli-remota-ativacao.md) (#365, AD-88). Antes do primeiro uso, a #365 pôs
  limite por origem antes de autenticar, endureceu o cofre (link simbólico, diretório alheio, blob do Gerenciador de
  Credenciais) e criou o smoke do cliente em Bash e PowerShell (`deploy/cli-remota/`). O smoke Bash rodou no homelab;
  a CLI, o Gerenciador de Credenciais e o smoke PowerShell **não foram executados num Windows real** (CI só Linux);
- cadastro administrativo local pela CLI (#373, AD-89): `dante cadastro agente criar`, `grupo criar`, `grupo ativar` e
  `listar`, sobre os AppServices do Telegram, só no host (sem `--modo`, sem rota na WebApi), conexão só pelo ambiente,
  `--banco` conferido contra a conexão e `CadastroLocal:BancosPermitidos`, porta 5432 sempre recusada, autor de
  `CadastroLocal:Autores` presente em `CadastroLocal:ProprietariosPermitidos` (com fallback legado para
  `Telegram:AllowedUserIds`), sem migrar, com auditoria local `cli-local` (700/600)
  e recusa do domínio no código 7. Testado com PostgreSQL 17 descartável; **não executado em banco real ou
  laboratório** e a CLI não foi publicada no homelab. O mesmo agente como implementador e revisor é recusado pelo domínio (#374) e sai 7 sem gravar;
- migração da orquestração com destino confirmado (#369, AD-90): `--orquestracao migrate` exige `--destino`,
  `--usuario` e `--cluster`, conexão só pelo ambiente e sem `PG*`, recusa a porta 5432 e confere database, usuário e
  `cluster_name` na mesma sessão que migra, antes de qualquer DDL (código 2 na recusa). A forma sem argumentos deixou de
  migrar. Testado com PostgreSQL 17 descartável; **nenhuma migration real executada** (nem no laboratório);
- CI no GitHub só por disparo manual (`dante-ci.yml`, `workflow_dispatch`, #337): runner self-hosted persistente do
  homelab, checkout com histórico completo e PostgreSQL 17 descartável do próprio job
  (`.github/scripts/postgres-efemero.sh`, binários pgdg fixados, sem Docker nem root); não roda em PR até o runner ser
  isolado (Epic #334, D5), então a validação de PR continua local; testes opt-in de CLI real, laboratório e embedding
  continuam ignorados no CI. `Internal CLR error (0x80131506)` (#355): o .NET do pacote Ubuntu desenrola exceções
  pela libunwind do sistema (dotnet/runtime#130577), que falha sob as exceções concorrentes do MSBuild ao conectar nós
  novos (todo job do runner começa sem nós). **Mitigação no workflow** (#357): `dante-ci.yml` passa `-m:1` explícito
  na linha de comando de `dotnet restore`, `build` e `test`, que assim não criam nós MSBuild out-of-proc e não
  disparam o gatilho; `Directory.Build.rsp` não serve, porque os nós continuam nascendo. **A causa continua no host**:
  o SDK do pacote Ubuntu não foi trocado, e qualquer `dotnet` fora do workflow sem `-m:1` (validação local, outros
  repositórios no mesmo runner) segue sujeito ao abort; corrigir exige trocar o SDK ou a libunwind do host, decisão
  à parte. Um abort no CI agora é falha a investigar, não repetição automática;
- planilhas (#224): só Google Sheets; o servidor MCP só entra em sessões iniciadas depois de conectar a conta; one-shot
  (`/claude`, `/codex`) não recebe as ferramentas; o link de `/google connect` só funciona no navegador do próprio
  computador; sem exclusão de linhas/abas, formatação, gráficos ou descoberta pelo Drive; a validação real com a conta e a
  planilha de treino do usuário é o `LivePlanilhasEvidenceTests`, opt-in (`DANTE_LIVE_GOOGLE=1`), ainda não executado;
- áudio e vídeo chegam ao agente só como transcrição e quadros amostrados (nenhuma CLI recebe o arquivo); a
  transcrição é automática e local, e o vídeo é visto só nos quadros amostrados; animações (GIF) são recusadas;
- one-shot (`/claude`, `/codex`) não envia arquivos gerados: o `codex exec` não informa onde salvou a imagem;
  registros e cópias de arquivos enviados não sobrevivem ao reinício do Worker;
- a evidência de áudio e vídeo com as ferramentas reais é o `LiveMediaEvidenceTests`, opt-in por `DANTE_LIVE_MEDIA=1`
  (e `DANTE_LIVE_CLI=1` para os agentes), executado em 2026-10-02 com ffmpeg 8.0.1, whisper.cpp 1.8.3 (modelo
  `small`), Claude Code 2.1.287 e codex-cli 0.159.3: voz sintética (TTS do Windows, en-US, em OGG/Opus) transcrita
  e respondida pela sessão do Claude, e vídeo sintético (vermelho, depois azul) amostrado e descrito na ordem pela
  sessão do Codex; o bot do Telegram real não foi exercitado;
- a evidência da `/vitrine` com as ferramentas reais é o `LiveShowcaseEvidenceTests`, opt-in por `DANTE_LIVE_MEDIA=1`
  (e `DANTE_LIVE_CLI=1` para os agentes), executado em 2026-10-02 com ffmpeg 8.0.1, Claude Code 2.1.287 e codex-cli
  0.159.3: prints sintéticos viraram PNGs de celular e desktop, e as sessões dos dois agentes responderam o JSON
  válido destacando o print de alto contraste; o bot do Telegram real não foi exercitado;
- a interpretação de imagens pelas CLIs reais foi validada no spike #93; na #95, os testes automáticos usam as CLIs
  simuladas do `Dante.ProcessProbe`, e a evidência com as CLIs reais é o `LiveImageEvidenceTests`, opt-in por
  `DANTE_LIVE_CLI=1`, executado em 2026-10-02 com Claude Code 2.1.287 e codex-cli 0.159.3: os quatro caminhos
  (sessão e one-shot de cada CLI) identificaram a imagem sintética; o bot do Telegram real não foi exercitado.

## Direção de armazenamento do Brain

A #135 formaliza a AD-34: [PostgreSQL canônico](../brain/POSTGRESQL_STORAGE.md),
full-text lexical, pgvector derivado, originais em filesystem quando apropriado e
export Markdown/JSON. Há estratégia de migrations, backup/restore consistente com
fontes e roteiro preparatório para WSL. A persistência opcional EF/PostgreSQL foi entregue pela #160 na Infrastructure;
o Worker oferece operações Brain por conversa natural (#157); a WebApi continua sem endpoints funcionais Brain.
O roteiro de banco não foi executado nesta entrega; Docker não está acessível na
distro utilizada. Não é necessário instalar PostgreSQL para rodar o produto atual.

## Fundação hexagonal (#165)

Solution com Dante.Domain, Dante.Application, Dante.Infrastructure, Dante.Worker
e Dante.WebApi em .NET 10. Referências para o núcleo e dependências do Domain/
Application são verificadas por testes arquiteturais. Hosts compartilham
AddApplication/AddInfrastructure; Program do Worker delega a composição legada a
AddWorker, sem alteração funcional. WebApi oferece host independente com health,
ProblemDetails e OpenAPI em Development (#170).

AD-35/AD-36 formalizam a migração incremental, Guid Id via EntidadeBase (base a
implementar na #171), FKs com Id no início e vocabulário PT-BR. A fundação precedeu as entidades
Brain, EF, CRUD e Mapster, hoje descritos nas entregas abaixo. A PR #163 segue em revisão, reestruturada pela #160.

## Extração do núcleo (#166)

Primeiro lote do legado fora do Worker, sem mudança de comportamento (AD-38):
AgentKind e AssistantSettings no Domain; AgentContextResolver, JobExecutionContext
e ResolvedRepositoryEnvironment na Application, sobre as portas PT-BR
IWorkspaceGeral, ICatalogoDeRepositorios (RepositorioCadastrado) e
IPreferenciasDoAssistente, implementadas por adapters hoje na Infrastructure (#167). O Domain não
carrega caminho, GitHub, variável do host nem ambiente; RepositoryDefinition segue
no adapter. Nomes legados em inglês ficam como exceção temporária explícita, e
`<Using>` globais no Worker/testes evitam big-bang. Testes arquiteturais cobrem
referências do núcleo compilado, ausência de TId, de IO no núcleo e de conceitos
operacionais no modelo do Domain. Sessões, jobs, drivers e Telegram seguem no
Worker; adapters externos foram migrados em parte pela #167.

## Host HTTP (#170)

Dante.WebApi compõe Application/Infrastructure, sem referência ao Worker/Telegram.
GET /health operacional retorna DTO PT-BR; falhas/status HTTP têm ProblemDetails
neutro com traceId. OpenAPI apenas em Development. Nenhum endpoint Brain, regra de
negócio, EF ou repository foi introduzido. Oito testes HTTP cobrem inicialização,
health/503, 404/405, sanitização e ambientes. [Operação HTTP](../maintainer/WEBAPI.md).

## Em andamento

- **Epic #92 — Mídias no Telegram**: spike #93 (AD-29), recebimento (#94), imagens aos agentes (#95), áudio e vídeo (#96), artefatos (#97) e imagem para LinkedIn (#98) entregues; validação final (#99) pendente.
- **Epic #114 — Cotas de uso pelo `/uso`**: spike #115 (AD-31, [`docs/spikes/usage-quotas`](../spikes/usage-quotas/README.md)), Codex (#116) e Claude (#117) entregues; aguarda revisão e fechamento humano.
- **Epic #118 — Limpar e compactar contexto**: o spike #119 comprovou, nas duas CLIs reais, compactação e limpeza no mesmo processo da sessão — Claude por `/compact`/`/clear` no stream-json, Codex por `thread/compact/start` e nova thread — e definiu contrato e regras (AD-32, [`docs/spikes/clear-compact`](../spikes/clear-compact/README.md)); `/clear` (#120) e `/compact` (#121) entregues; aguarda revisão e fechamento humano.

- **Epic #296 — Plataforma multiagente**: proposta aprovada (#297, PR #298); ledger de execuções (#299, AD-66)
  integrado; fila durável e recuperação após reinício (#300, AD-67) integrada; cadastro de agentes e `/tarefa` pela
  fila (#301, AD-68) integrado; acompanhamento e cancelamento de execuções (#305, AD-74) integrado; worktrees por
  execução de escrita e limites de concorrência (#307, AD-71) integradas; grupos versionados com roteiro
  determinístico e gate humano (#308, AD-69) integrados em três PRs (cadastro, gate durável e executor com a fundação
  do `dante_coordenacao`); delegação rastreada (#309, AD-70) integrada em três PRs (domínio e persistência;
  Application, fila e executor; ferramentas MCP no `dante_coordenacao`); coordenação por papel (#310, AD-75) integrada
  em três PRs (#321, #322, #323); gateway de aprovações vinculadas a hash (#311, AD-72) em andamento: domínio e
  persistência no PR 1 (#324, integrado), gateway na Application e adaptador do Telegram no PR 2 (#325, integrado), e
  entrega do artefato do roteiro por commit local no PR 3 (em revisão).

- **Epic #334 — Esteira de entrega segura**: integrados o spike do sandbox do Claude (#335, PR #336), o CI manual
  confiável (#337), a evidência viva da revisão Codex (#338), o sandbox de SO na Infrastructure (#341, PR #342, AD-78) e
  a governança da escrita como capacidade conferida pelo host (#343, PR #345, AD-79), **sem ativação**, e a porta
  somente leitura de Issues/PRs com GitHub App e a seleção de candidatas por política externa com hash (#346, PR #347,
  AD-80), também sem ativação, e o ambiente dos agentes por allowlist explícita, com as credenciais do Worker
  reservadas (#348, PR #349, AD-81), e as mutações no GitHub pelo gateway da AD-72 (#350, PR #351, AD-82). O pedido
  das mutações pelo dono no Telegram, o consumidor da aprovada e a transição para `status:review` (#352, AD-83) estão
  integrados, sem ativação. A continuidade por cota bidirecional nos passos de escrita do roteiro (#344, PR #354,
  AD-84) e a estabilização do CI manual (#355/#357, PRs #356/#358, `-m:1`) estão integradas. O plano Sombra da esteira
  (#359, PR #360, AD-85), que conecta a seleção aos agentes, à revisão, às cotas, às mutações e ao CI sem nenhum efeito,
  está integrado. A CLI nativa com `dante esteira plano` (#361, AD-86), primeiro consumidor do plano e primeira
  interface fora do Telegram, está integrada (PR #363); o transporte remoto autenticado e somente leitura da CLI
  (#362, AD-87) está integrado (PR #364), sem ativação; o endurecimento antes do primeiro uso (#365, AD-88: limite
  por origem antes de autenticar, cofre, smoke Bash/PowerShell e checklist de ativação) está integrado (PR #366). O
  cadastro administrativo local de agentes e grupos pela CLI (#373, AD-89) está em revisão. A credencial da App no host, a ativação do endpoint remoto e a
  exposição do host, a esteira como solicitante, CI de PR automático e merge automatizado seguem pendentes.

- **Epic #234 — Integração de CI**: contratos neutros da porta de CI (#236, AD-76), adapter GitHub Actions somente leitura
  (#237), correlação PR/commit com consulta pelo Telegram (#238, AD-77), diagnóstico (#239, AD-155), disparo do CI manual
  (#417, AD-132) e devolução à correção pela revisão humana (#240, AD-165) integrados. Validação ponta a ponta contra a API
  simulada, guia de uso e liberação por estágios (#242, AD-174) em revisão; o cenário com o GitHub real espera o ambiente de
  teste.

Para saber quem está trabalhando em qual Issue, consulte os comentários de turno na
própria Issue.

## Build e testes

Estado conhecido após a extração do núcleo #166:

```text
dotnet build Dante.sln   sucesso, 3 avisos CA1416 nos testes de deploy
dotnet test Dante.sln    784 testes aprovados, 18 pulados (evidência com CLIs e ferramentas reais, opt-in)
```

`LocalServiceDeploymentTests.InstallWithoutTokenLeavesTheServiceDisabled` falhou no baseline da #166, antes de
qualquer mudança, e segue falhando na mesma working tree; a causa (provavelmente ambiental) não foi
investigada nesta Issue.

`LiveSessionModeEvidenceTests` (#108), opt-in com `DANTE_LIVE_CLI=1`, passou para Claude Code
2.1.287 e Codex 0.159.3 nas seis transições dirigidas entre modos, mantendo conversa e esforço
`high` no mesmo processo/session/thread.

`LiveUsageEvidenceTests` (#116, #117), opt-in com `DANTE_LIVE_CLI=1`, passou em 2026-10-02 com codex-cli 0.159.3
(login ChatGPT, plano Plus) e Claude Code 2.1.287 (login claude.ai, plano Pro): janela de sessão de 5 h, semana de
7 dias e reset lidos pelo leitor de produção nas duas CLIs, sem turno.

`LiveContextEvidenceTests` (#120, #121), opt-in com `DANTE_LIVE_CLI=1`, passou em 2026-10-03 com Claude Code 2.1.287 e
codex-cli 0.159.3: com os drivers de produção (General, modo plan), o marcador dito antes do `/clear` não foi
recuperado depois ("UNKNOWN") e o id upstream mudou nas duas CLIs; depois do `/compact`, marcador e instrução
(maiúsculas) seguiram válidos nas duas, com 6517 → 1837 tokens informados pelo Claude e nenhuma métrica do Codex.

`LiveClaudeSandboxEvidenceTests` (#341, AD-78), opt-in com `DANTE_LIVE_CLAUDE_SANDBOX=1`, passou em 2026-11-30 com
Claude Code 2.1.332 (sonnet), pelo `ClaudeSessionDriver` real em escrita confinada no sandbox de SO:
- o modelo criou o arquivo pedido na worktree;
- escrever no checkout e na home do host, `git commit` e `echo > .git` deram `Read-only file system`;
- a credencial do host ficou inacessível, e a do sandbox não tinha `refreshToken`;
- o proxy permitiu só `api.anthropic.com:443` e negou `api.github.com`;
- a conferência do host (alvos sensíveis, checkout, estado da sessão e scope) não acusou nada.

`SandboxDeSoIntegracaoTests` (`DANTE_TEST_OS_SANDBOX=1`) cobre o mesmo sandbox com sondas adversariais, prazo,
cancelamento, `TasksMax`, `MemoryMax` e limpeza de órfãos.
`EscritaPorCapacidadeSandboxRealTests` (#343, `DANTE_TEST_OS_SANDBOX=1`) passa pela composição opt-in do Worker com
bubblewrap real. Um Claude simulado escreve só na worktree, e oito tentativas de fuga são negadas. Um Worker morto por
SIGKILL deixa o scope ativo, que a reconciliação para e cujo estado remove.

`InteractiveSessionEndToEndTests` exercita o caminho interativo completo (Telegram →
`SessionRegistry` → drivers reais → CLIs simuladas do `Dante.ProcessProbe`).

`InteractiveAgentProcess.Completion` aguarda a saída dos descendentes identificados após o encerramento
do principal, com prazo compartilhado de 5 segundos, identidade PID/início preservada e falha explícita
em timeout. O monitor para e aguarda o rastreamento antes de congelar a captura final; descoberta e
publicação são serializadas com essa captura. Identidade inicial ausente ou falha de observação
impedem declarar limpeza confirmada. A identidade da raiz é revalidada antes e depois de cada snapshot;
PID reciclado encerra a observação com falha, sem percorrer a nova árvore. Dispose libera os leitores
e recursos também em falhas. Em modo compatibilidade a garantia limita-se aos descendentes observados: filhos criados
e reparentados entre ciclos podem escapar ao polling. O lançamento estrito da AD-63,
em implementação isolada, usa scopes systemd/cgroup v2 somente no Linux; o backend
Windows foi removido e o modo estrito recusa outras plataformas. Completion exige contenção vazia. O bootstrap Linux anuncia seu PID por
handshake; identidade, pidfd, cgroup e a barreira (pipe de liberação explícita do lançamento, sem SIGSTOP, #381/AD-93)
são confirmados antes de liberar a CLI, também sob ptrace.
A leitura de cota do Codex emite metadados RPC de esquema fechado (#383). O
[plano de evidência D2](../development/d2-evidencia-rpc.md) descreve a correlação com
a cadeia contida e as lacunas que exigem decisão antes da janela operacional.
Falhas de inicialização sempre tentam encerrar o bootstrap, parar a unidade e confirmar
vazio, com prazos independentes e agregação da falha original e dos erros de limpeza. Não há fallback automático e o modo de
compatibilidade requer configuração explícita. Homelab permanece sem migração operacional.
Isso corrige a corrida histórica de
`GracefulExitDoesNotLeaveOrphanedChildProcess` entre enviar SIGKILL e observar a saída efetiva.
`TelegramBotApiTests.OrdinarySessionReplyReachesTelegramAsHtmlWithoutKeyboard` também falhou uma vez na suíte
completa durante a #94 e de novo no baseline da #95; passa isolado e nas execuções seguintes. Na #96 falhou no baseline
(antes de qualquer mudança) e em duas de três execuções completas, sempre passando isolado.

## Próximos marcos

A Epic #133 tem [arquitetura alvo documentada](../maintainer/ARCHITECTURE.md#16-arquitetura-alvo-do-dante-brain-133-134)
(AD-33, #134). O Brain é opcional no runtime; Knowledge Core existe em Domain/Application
(#138); persistência, busca, snapshot, Context Pack e a continuidade nas sessões (#145) foram
entregues depois, assim como as métricas de continuidade (#148). Resta a validação E2E go/no-go (#147).
A arquitetura separa conhecimento, memória de trabalho e histórico; não altera
persistência ou permissões do Worker atual.

1. mídias no Telegram (#92): validação final (#99).

## Mapper compartilhado da Application (#169)

Mapster registrado por AddApplication via IMapsterTypeAdapter, com configurações
centralizadas, expressões explícitas por par/direção e sem automapping de campos
sensíveis/identidade ou atualização direta de entidades existentes. Domain continua
sem Mapster. AppServices podem receber o adapter; hosts não duplicam mappings.
Seis testes novos cobrem contratos/invariantes/DI/concurrency. Guia e convenções:
[mappings da Application](../development/mapping.md). Nenhum DTO/entidade funcional
Brain ou base CRUD foi antecipado.


## Base CRUD (#171)

EntidadeBase (Guid Id gerado pelo domínio, setter protegido) no Domain e
IRepository, IUnitOfWork, ICrudBasicoAppService e CrudBasicoAppService na
Application, sem TId (AD-39). Criação pelo mapping explícito com constructor do
domínio, atualização por métodos do domínio no AppService específico e pesquisa
por consulta do repository específico. Onze testes cobrem as operações sobre
consumidores fictícios em PT-BR e a convenção de nomes por reflexão; suíte com
790 aprovados e 18 pulados; LocalServiceDeploymentTests.InstallWithoutTokenLeavesTheServiceDisabled
já falhava no baseline, antes de qualquer mudança, e não foi investigado. Guia: [base CRUD](../development/crud.md). Nenhuma entidade
funcional, implementação EF de repository/unit of work (#168) ou registro DI foi
antecipado.

## Espaços de Conhecimento (#152)

EspacoDeConhecimento no Domain (proprietário IdUsuario imutável, nome/descrição de
apresentação, estado Ativo/Arquivado, arquivado somente leitura até reativar) e
IEspacoDeConhecimentoRepository, IEspacoDeConhecimentoAppService,
EspacoDeConhecimentoAppService, EspacoDeConhecimentoDto e EspacoDeConhecimentoSearchDto
na Application, sobre a base CRUD, com arquivar/reativar e pesquisa sempre escopada ao
proprietário (AD-40). Mappings registrados em AddApplication. Vinte e três testes de
Domain/Application, sem banco; suíte com 820 aprovados e 18 pulados. Sem persistência
concreta (#160), registro DI do AppService, Projeto, tenant ou autorização (#150).

## Adapters na Infrastructure (#167)

Workspace geral, catálogo de repositórios, preferências persistidas, execução das CLIs
(one-shot, processo interativo, catálogo de modelos) e leitura de cotas saíram do Worker
para Dante.Infrastructure, compostos por AddInfrastructure e portanto disponíveis aos dois
hosts (AD-41). Portas usadas pelo Worker (runners, catálogo, cotas, anexo neutro) estão na
Application, assim como a seleção de modelo; o Domain recebe só o perfil de permissão, e
os nomes/rótulos dos modos seguem no Worker como apresentação. Comportamento inalterado:
suíte com 800 aprovados e 18 pulados. Sessões/drivers, jobs, mídia, artefatos e Telegram seguem no
Worker; EF Core/PostgreSQL é a #168.

## Projetos (#136)

Projeto no Domain, preso a um EspacoDeConhecimento (fixo na criação), com nome e
descrição/objetivo de apresentação, estado Ativo/Arquivado (arquivado somente leitura até
reativar) e repositório cadastrado como associação opcional por alias, nunca identidade.
IProjetoRepository, IProjetoAppService, ProjetoAppService, ProjetoDto e ProjetoSearchDto na
Application, sobre a base CRUD: criação só em espaço existente e ativo, associação validada
pelo catálogo de repositórios, arquivar/reativar e pesquisa sempre escopada ao espaço
(AD-42). Mappings registrados em AddApplication. Vinte e cinco testes de Domain/Application,
sem banco; suíte com 848 aprovados e 18 pulados. Repository Mode e /use não mudam. Persistência/DI foram entregues na #160, autorização na #150 e seleção
de projeto Brain na conversa na #157.

## Fundação EF Core + PostgreSQL (#168)

Persistência opcional via ConnectionStrings:Dante em AddInfrastructure: DanteDbContext,
Repository<TEntity>, UnitOfWork scoped e configuração base Guid/xmin. Migration EF
inicial prepara schemas, sem mapear entidades funcionais Brain nem alterar stores JSON.
Conflitos são traduzidos em exception da Application; commit transacional e conexões
fora do checkout/ambiente dos agentes. Guia: [persistência](../development/persistence.md).
Persistência funcional está na #160; full-text/pgvector seguem na #154.

## Núcleo de Conhecimento (#138)

Conhecimento no Domain com escopo espaço/projeto, tipos/status/sensibilidade PT-BR,
proveniência, autoria, validade, tags, conteúdo/JSON e revisões imutáveis. Confirmar,
Corrigir, Invalidar e Substituir preservam evidência e exigem revisão esperada;
inferência não vira confirmação por confiança e correção de confirmado exige nova
confirmação (AD-44). ConhecimentoAppService e ports/DTOs na Application sobre CRUD,
com validação de escopo ativo, pesquisa limitada e mappings explícitos. DI/repositories/EF estão na #160, captura na #139 e relações na #153.
Autorização central (#150) protege os canais; a política de sensibilidade da #155 já protege as saídas específicas do Brain. 49 testes novos sem banco com fakes;
build aprovado e suíte final com 903 aprovados, 19 pulados e zero falhas.
Guia: [núcleo de Conhecimento](../development/knowledge.md).

## Persistência EF do Brain (#160)

Infrastructure mapeia EspacoDeConhecimento, Projeto e Conhecimento com migrations EF,
repositories específicos e DI scoped de AppServices. Histórico/proveniência e estado
canônico transacionais, FKs compostas e xmin; health e backup/restore explícitos nos
dois hosts. PR #163 reestruturada na mesma branch; modelo genérico/SQL manual removido.
Banco permanece opcional. Busca, fontes e identidade Telegram são compostas pelas
entregas #154/#158/#150, sem acoplar o storage ao canal.
Os grants do runtime cobrem `brain_index`, cujos triggers de derivados rodam com os privilégios de
quem escreve; um teste PostgreSQL aplica os grants publicados a uma conta runtime e cobre captura,
índices derivados, consulta e ausência de privilégios elevados, CREATE ou ownership (#244).
Guia: [operação local](../brain/LOCAL_STORAGE.md).

## Relações de Conhecimento (#153)

RelacaoDeConhecimento no Domain e AppService/ports/DTOs na Application, com EF e
migration específica na Infrastructure. Nove tipos explícitos, proveniência,
deduplicação simétrica, FKs e substituição integrada ao histórico transacional.
Vizinhança escopada com BFS, profundidade/custo limitados e sinal de truncamento.
Guia: [relações](../development/relations.md). Policy, busca/expansão e UX Telegram são compostas por #150/#140/#157.

## Captura de Conhecimento (#139)

Pipeline neutro selecionado → CandidatoDeConhecimento → correção/decisão explícita →
Conhecimento, com natureza de origem, evidência/justificativa, auditoria por revisão,
deduplicação conservadora e confirmação transacional. Sugestões permanecem pendentes;
inferências não viram fatos por confirmação. EF/migration de candidatos e consolidação
Incidente/Solucao/Aprendizado com relações na mesma transação. Guia: [captura](../development/capture.md).
Sem observador de transcripts/turnos; adapter natural Telegram e policy foram
compostos pelas #157/#150.

## Política de sensibilidade (#155)

Leitura protegida valida proprietário/escopo, limita Confidencial e impede Secreto em contexto automático, exportação e embeddings externos. Redaction centralizada e defesa de captura/correção rejeitam credenciais óbvias, incluindo evidências; referências secret://host/NOME não resolvem valores. Classificação corrigível com histórico; adapters futuros devem consumir a projeção protegida. Guia: [sensibilidade](../development/sensitivity.md).

## Contexto de trabalho (#156)

Snapshot persistente por espaço/projeto, com campos operacionais selecionados e 8.000 caracteres. Atualização substitui versão ativa, conserva apenas metadados da revisão anterior e usa xmin. Retomada valida proprietário, sensibilidade e expiração; não cria Conhecimento ou guarda transcript/raciocínio privado. /clear e /compact continuam limitados à conversa upstream e não alteram snapshots. Guia: [contexto de trabalho](../development/working-context.md).


## Busca do Brain (#154)

Busca full-text PostgreSQL com fallback lexical, filtros de escopo/sensibilidade/validade e paginação. Semântica pgvector exata e ranking híbrido por modelo/revisão; índices derivados com pendências duráveis e reindexação explícita, embeddings HTTP opcionais sem presumir assinatura das CLIs. Secreto não entra no índice lexical ou vetorial; reclassificação remove derivados, migration corretiva limpa índices antigos e rebuild respeita a política, inclusive sob concorrência. Consulta por ID preserva apenas metadados permitidos sem depender do índice lexical. Fontes brutas rastreáveis participam da busca pela #158. Guia: [busca](../development/search.md).

Avaliação da #258: o conjunto versionado `tests/Dante.Tests/ConsultasDeReferencia/busca-brain.json` (27 consultas) é
medido pelo harness opt-in `ConsultasDeReferenciaDaBuscaTests`, só em banco descartável, nos dois modos. Com Ollama
local e `bge-m3` (1024 dimensões, na GPU, endpoint loopback):

- acerto@5 vai de 0,227 para 1 e o MRR de 0,227 para 0,883; paráfrases e consultas em outro idioma saem de 0 para 1;
- as consultas literais não perdem acerto;
- sem corte de relevância, o pacote automático enche até 12 itens: os tokens vão de cerca de 593 para 1861, a
  precisão do pacote cai de 0,323 para 0,102 e as consultas sem resposta passam a trazer itens.

Corte de relevância (#280, AD-62): a busca híbrida só usa a parte semântica com `DANTE_BRAIN_EMBEDDING_MIN_SIMILARITY`
vinculado ao modelo calibrado por `DANTE_BRAIN_EMBEDDING_MIN_SIMILARITY_MODEL` (`provedor|nome|versão|dimensão`).
É fail-closed: sem limiar, ou com vínculo a outro modelo, a busca é lexical. O corte é aplicado antes do RRF, a busca pode retornar vazio e,
no canal automático, a correspondência lexical só parcial dos termos em OR exige apoio semântico (a integral é
verificada com `plainto_tsquery`). A correspondência
completa, o canal agente e o modo lexical não mudam. Em banco descartável, com τ = 0,52 calibrado com leave-one-out
nas 27 consultas e uma validação final com 12 consultas separadas, escritas antes da medição:

- calibração: literal 1; paráfrase e outro idioma 0,941; zero pacotes sem resposta; precisão do pacote 0,543; 298
  tokens;
- validação: literal 1; paráfrase e outro idioma **0,5**; zero pacotes sem resposta; precisão do pacote 0,5; 123
  tokens.

**Decisão:** a instância do homelab segue em modo lexical, porque as paráfrases reprovaram no critério de 80% na
validação. Com o `bge-m3`, paráfrases legítimas e ruído próximo do domínio ocupam a mesma faixa de similaridade. O
limiar `0.6` das fontes brutas não mudou. Relatórios: [avaliação lexical × híbrida](../brain/avaliacao-busca-hibrida/README.md)
e [corte de relevância](../brain/avaliacao-busca-hibrida/corte-280/README.md).

## Qualidade do Brain (#159)

Revisão manual limitada detecta duplicatas/contradições potenciais, órfãos, fontes sem referência e validade/confirmação. Consolidação explícita preserva todas as proveniências e substitui originais transacionalmente. CONTRADIZ tem resolução auditável; conflitos abertos, histórico inativo/substituído e itens fora de validade não entram na seleção neutra para contexto. Inferência não substitui confirmação automaticamente. Guia: [qualidade](../development/quality.md).
## Isolamento do Brain (#150)

Operações compostas por DI exigem identidade e escopo scoped, estabelecidos pelo adapter
antes do acesso. Ausência de identidade falha fechado. Tenant/proprietário do espaço
são imutáveis; filtros EF e validação de escrita cobrem espaços, projetos, conhecimento,
candidatos, relações e snapshot. Busca e manutenção validam o mesmo contexto antes de
consultas SQL. Telegram autorizado recebe identidade Guid determinística por tenant e
ID numérico, estável após reinício; nomes e prompts não definem identidade/permissões.
O tenant local é o padrão, com DANTE_BRAIN_TENANT opcional. Contextos construídos
diretamente são administrativos (migrations/backup/fixtures), não uma porta de usuário.
WebApi não oferece login nem endpoints Brain. Fontes e Context Builder reutilizam
essa policy nas implementações #158/#140.

## Fontes brutas rastreáveis (#158)

DocumentoFonte aceita notas, Markdown e texto local selecionado sob raiz explícita,
com hash/revisão/escopo e isolamento da #150. Trechos Unicode reconstruíveis vivem em
brain_index, com full-text e embeddings opcionais, e aparecem em BuscaDoBrain como
FonteBruta. Selecionar um trecho cria candidato com citação exata; confirmação é
separada. Reimportação exige revisão, invalida derivados e não muda conhecimento
confirmado. Remoção limpa texto/índices, preservando citações já consolidadas.
[Contrato e operação](../development/fontes.md).

## Inspeção e exportação do Brain (#149)

InspecaoDoBrainAppService oferece auditoria paginada por tipo/status/origem/tag e
exportação Markdown/JSON versionada, preservando IDs, relações, provas e revisões
permitidas. Auditoria de espaço inclui projetos, inclusive sem projeto; projeto
selecionado é restrito. Snapshot repeatable-read, Secret excluído de export, redaction
nos dois formatos e omissão explícita de itens obsoletos/removidos. Os comandos locais
--brain inspect/export são fallback; export não sobrescreve arquivos e usa 0600 no
Unix. [Política, formato e limites](../development/auditoria-brain.md).

## Construção seletiva de contexto (#140)

ConstrutorDeContextoAppService monta PacoteDeContexto neutro com busca lexical/híbrida,
expansão controlada de relações, snapshot ativo, rerank, deduplicação e orçamento de
itens/tokens estimados. Exclui obsoletos, Secret e conflitos abertos, inclusive quando
a outra ponta é protegida. IDs/revisões/origens e motivos de descarte são rastreáveis;
construção e confirmação de injeção são etapas distintas. Não usa transcript completo.
Formato compacto (#147): JSON por linha sem nulos/ID duplicado, snapshot com campos
nomeados (deduplicação só por igualdade normalizada), relações entre itens e fonte bruta
omitida só com prova de consolidação por trecho e cobertura contínua do documento; redução estimada offline de ~17–21% nas retomadas medidas, sem atingir o critério
de razão ≤ 0,5 da #147 (NO-GO). Evolução da captura (#147, AD-64): cabeçalho enxuto e
título em chave própria (C1, −66 B nos pacotes restaurados); captura com `fundamento`
grava proveniência por trecho (intervalo e hash do texto citado), e a prova aceita a
união de intervalos por linha; snapshot com Progresso/UltimoResultado opcionais, citando o
já registrado por referência tipada. Estimativa offline do caso curto montado pelo
contrato novo: razão ≈ 0,51–0,53, ainda acima de 0,5; a #147 segue NO-GO.
Legenda do pacote (#147, AD-65): cobertura `ConsolidadaEm` implícita (só quando cobre todos os conhecimentos) e
omissão da fonte por chave `Omitida`, explicadas uma vez no cabeçalho, sem perda. O rótulo fica em cada item,
como no contrato dos agentes. A seleção conta o custo da forma omitida e da explicação, e o pacote não passa do
orçamento. Economia sobre os mesmos estados: −0,5% no curto do roteiro com fundamento e 0 nas retomadas de 15/11.
Não é medição de tokens.
A integração às sessões da conversa natural é a #145; [contrato](../development/context-builder.md).

## Brain por conversa natural (#157)

Worker roteia intenções naturais de consulta/experiência/captura/correção/invalidação/
relação/origem ao núcleo, com identidade da allowlist e seleção de espaço/projeto por
nome. Captura explícita cria candidato, confirmação consolida; alterações ambíguas ou
destrutivas pedem alvo inequívoco e confirmação com revisão. Estado transitório isolado
por usuário/chat/tópico/escopo, com expiração e consumo único. IDs internos não são a
UX principal. Sem banco ou em mensagens não Brain, fluxo legado continua disponível.
[Exemplos e regras](../development/conversa-brain.md).

## Continuidade do Brain nas sessões (#145)

Mensagens comuns às sessões levam o PacoteDeContexto do escopo selecionado no chat/tópico
como dado citado antes do pedido: bootstrap no primeiro envio de cada conversa upstream
(2048 tokens estimados) e refresh só com chaves novas ou revisadas (1024). Só o aceito pela
sessão conta como injetado; `/clear`, `/compact` concluído e troca de espaço/projeto
reiniciam o bootstrap sem alterar Brain ou snapshot. Sessão nova, com Claude ou Codex,
retoma pelo Brain, sem transcript. ContextoDeTrabalho é atualizado e consultado por
conversa (`atualize o contexto de trabalho: ...`), Reply a uma resposta com `documente
isso` cria candidato só do trecho citado, e `/status` mostra escopo e custo do último envio.
Estado de injeção em memória; `/steer`, `/vitrine` e one-shot não recebem pacote (AD-46).
[Continuidade](../development/continuidade-brain.md).

## Métricas de continuidade do Brain (#148)

Envios aceitos (recuperados/selecionados/injetados/descartados, custo do pacote e do
snapshot, pedido sem pacote, conhecimento armazenado), fins de turno (resposta estimada e
uso informado pelas CLIs, agora no `TurnCompletedEvent`) e avaliações humanas vão para
`~/.dante/brain/metricas.jsonl`, sem conteúdo. `métricas do Brain` compara cada retomada
com o histórico bruto das sessões anteriores do escopo e indica ganho, neutralidade,
regressão ou dados insuficientes por limiares fixos, com alertas de qualidade de
`avalie a retomada: ...`. Dado ausente fica indisponível (AD-47). Os dados alimentam a
#147. [Métricas](../development/metricas-brain.md).

## Estrutura física da Infrastructure (#196, #197)

A antiga pasta `Persistencia` foi desfeita: DbContext/factory em `Data`, migrations e
snapshot em `Data/Migrations`, Repository/UnitOfWork/EntidadeConfiguration em
`Persistence`, administração do PostgreSQL em `Banco` e a consulta de qualidade em
`QualidadeDoBrain` (AD-48). Cada entidade persistente tem `<Entidade>DbMapping` e
repository específico em `Modulos/<Modulo>`, com o nome do módulo do Domain e namespace
igual à pasta (AD-50); um teste recusa mapping/repository fora do módulo ou tipo
específico em `Persistence`. Só nomes de classe, namespaces e usings mudaram: as dez
migrations seguem reconhecidas e aplicadas, sem mudança de modelo nem migration nova.
DbContext, administração e DI seguem nas #198–#201 (Epic #195).

## Convenção de módulos da Application (#203, #204)

Features da Application seguem convenção documentada para módulos simples e
complexos (AD-49, [guia](../development/application.md)): um tipo público por
arquivo e namespace da feature mesmo em subpastas. Os agregadores `ContratosDe*.cs`
e os DTOs/ports declarados em arquivos de AppService ou de política foram separados;
Auditoria, Busca, Conversa, Fontes e Qualidade usam `Contratos/` e `Portas/`. Sem
mudança funcional nem de namespace; um teste arquitetural novo recusa namespaces
abaixo da feature. Mappings Mapster ficam em `<Entidade>Mapping` de cada feature, e
`MapeamentosDaApplication` só compõe a lista explícita (AD-51,
[mappings](../development/mapping.md)); pares, direções e payloads não mudaram.
Validação, decomposição, DI e regras executáveis vieram nas #205–#209 (Epic #202).

## Regras arquiteturais da Application (#209)

As fronteiras e a organização da Application são verificadas por testes:
`ApplicationArchitectureTests` recusa referência além de Domain/Mapster/abstrações de
DI, Domain com interface/mapper/validator/repository/DTO, porta declarada fora da
Application, repository da Infrastructure sem a porta da feature homônima, arquivo
fora da estrutura de módulo simples/complexo, tabela de classificação divergente do
[guia](../development/application.md), validator/mapping fora da feature e host
com AppService, validator, mapping, repository ou port implementada.
`ApplicationCompositionTests` resolve todos os serviços de `AddApplication` com fakes
dos ports, sem Infrastructure, e fixa idempotência e lifetimes. O guia documenta
responsabilidade por camada, quando criar AppService/fachada ou extrair caso de uso
e o roteiro de um módulo novo. Sem mudança de código de produção.

## Validação de entrada da Application (#205)

Checks estruturais de entrada (IDs obrigatórios, limites/paginação, tamanhos, enums,
formato e combinação de campos) saíram dos AppServices para `<Conceito>Validator`
estáticos por feature e para o helper `Comum/ValidacaoDeEntrada` (AD-52,
[guia](../development/application.md)). Regras que dependem de repository/estado
continuam no AppService e invariantes no Domain. Mensagens, tipos de exceção e
`ParamName` foram preservados, e o check segue no mesmo ponto do fluxo. A Application
passa a expor internals a `Dante.Tests`, como Infrastructure e Worker, para testar os
validators isoladamente. `MetricasDoBrain` mantém seu check inline.

## Isolamento técnico do DbContext (#198)

DanteDbContext delega filtros automáticos a FiltrosDoBrain e validação de escrita
a ValidacaoDeEscritaDoBrain, em Data. Escopo/sensibilidade compartilhados usam
expressões EF parametrizadas pelo contexto atual; snapshots continuam sem Secreto.
SaveChanges síncrono/assíncrono preserva validação fail-closed e modo administrativo
explícito, sem mudar mappings ou migrations. Testes verificam parâmetros por contexto,
ausência de identidade, escrita cross-user/tenant e isolamento espaço/projeto.

## Casos de uso da conversa Brain (#206)

ConversaDoBrainAppService preserva a entrada do Worker e orquestra intenções,
validação de acesso, estado pendente e consumo único da confirmação. Consulta,
captura, fontes, alterações confirmadas, inspeção, contexto de trabalho e avaliação
ficam em casos coesos em CasosDeUso, com dependências próprias e namespace da feature.
ContextoDaConversa existe por chamada e compartilha chave/estado/proveniência sem
service locator; o store continua responsável pelo consumo atômico e expiração.
Respostas e regras de revisão/sensibilidade são preservadas. Testes diretos dos casos
cobrem captura citada, inferência, proteção, preparação de correção e entrada inválida.
O registro scoped acompanha a fachada em AddApplication (#208).

## Políticas de qualidade, contexto e métricas (#207)

ManutencaoDoBrainAppService mantém acesso, consultas e transações; AnaliseDeQualidade
recebe o instante e dados já autorizados para analisar duplicatas, contradições,
validade e truncamento sem alterar entidades. ConstrutorDeContextoAppService delega
filtros a ElegibilidadeDeContexto e precedência/deduplicação/sobreposição/orçamento
à SelecaoDeContexto. AgregacaoDeMetricas e ApresentacaoDeMetricas separam cálculo e
texto do acesso autenticado ao registro, mantendo os métodos estáticos existentes.
Casos puros ficam em CasosDeUso com namespace da feature; os contratos de Contexto
e Métricas seguem a organização de módulo complexo. Sem alteração de provider,
limiares, mensagens ou transações; testes isolados cobrem os algoritmos.

## Ledger de execuções (#299, AD-66)

Schema `orquestracao` no PostgreSQL do Brain com `OrquestracaoDbContext` próprio (sem as políticas do Brain):
execuções, etapas, dependências, eventos-chave com sequência global e registros de sessão, transições validadas no
domínio e `xmin`. `JobRegistry` e `SessionRegistry` espelham jobs (execução `Avulsa`, código `J…`) e sessões
(`S…`) quando `Orquestracao:Habilitada=true` e há banco; códigos vêm de sequências e não se repetem após reinício.
O runtime continua em memória e o espelho nunca bloqueia nem falha job ou sessão. Migration só por
`--orquestracao migrate`. Desligado por padrão; não ativado no homelab. Consultas e cancelamento pelo dono: ver
[Acompanhamento de execuções](#acompanhamento-e-cancelamento-de-execuções-305-ad-74).

## Fila durável e recuperação (#300, AD-67)

Com `Orquestracao:Habilitada=true`, `orquestracao.trabalhos_da_fila` é o outbox dos jobs: `/claude` e `/codex` gravam
execução e trabalho antes do "iniciado" (chave `telegram:<chat>:<mensagem>`), e o `ProcessadorDaFila` reivindica com
`FOR UPDATE SKIP LOCKED`, lease 60 s, heartbeat 20 s, fencing por geração, backoff e `disponivel_em`, acordado por
`LISTEN dante_fila` com polling de 5 s (configuráveis em `Orquestracao:Fila`), um job por vez. Nenhuma transação fica
aberta durante a CLI; resultado gravado sob posse antes da entrega. Na inicialização, para só os scopes
`dante-agent-*` registrados por sessões de boot anterior (desconhecidos só relatados), interrompe as sessões desse boot
e devolve os trabalhos; a etapa interrompida segue a política (`Automatica`, `ComConfirmacao`, `Nunca`). Migration
`FilaDuravel` só por `--orquestracao migrate`; não aplicada no banco canônico nem ativada no homelab. Sem a chave, o
Worker compõe exatamente o legado. O limite de tentativas vale antes de executar ou retomar, inclusive depois de um
lease vencido; esgotado, a política da etapa decide o estado terminal. Além dos jobs, a fila executa as tarefas da
`/tarefa` (#301).

## Cadastro de agentes (#301, AD-68)

`Agente` (handle imutável, único e nunca reutilizado; ativo/desativado/arquivado) e `VersaoDoAgente` imutável com
hash SHA-256 da configuração canônica, no schema `orquestracao` (migration `CadastroDeAgentes`, triggers de
imutabilidade). `claude`/`codex` continuam embutidos, materializados das preferências. Telegram: `/agentes`,
`/agente criar|ver|editar|nome|descricao|desativar|reativar|arquivar`, `/session start <handle>` (versão
congelada; perfil, repositórios, ferramentas e sessões simultâneas limitados pela versão) e `/tarefa <handle>
[@alias] <texto>`, que grava uma execução `Tarefa` somente leitura (perfil `plan`, sem etapa de escrita, versão do
agente congelada) e o seu trabalho numa transação e responde "Tarefa E… enfileirada". O `ProcessadorDaFila` a executa
numa sessão reservada (não vira a ativa, não recebe comandos, eventos só para o executor, aprovações negadas) depois
de conferir guarda de escrita, versão, agente ativo e catálogo; o resultado é gravado sob posse antes de ser entregue.
Deduplicada pela mensagem do Telegram; um pedido por vez (slot da fila). Depois de um reinício, a tarefa pendente é
cancelada com aviso (o pedido não é guardado). Exige banco e `Orquestracao:Habilitada`; desligado no homelab. Sessões
registram handle, hash e versão do agente no ledger.

## Acompanhamento e cancelamento de execuções (#305, AD-74)

Casos de uso na Application, neutros de interface (`IAcompanhamentoDeExecucoesAppService`,
`IControleDeExecucoesAppService`), sempre filtrados pelo proprietário (canal + usuário): execução de outro dono é
indistinguível de inexistente. O Telegram é o primeiro adaptador: `/execucoes [todas]` (ativas e últimas encerradas:
código, tipo, agente `handle vN` ou driver, estado, etapa, idade), `/execucao <J…|E…>` (etapas, tentativa, agente,
modelo/esforço, contexto só por `@alias`, objetivo/motivo/erro redigidos e cortados; sem saída do agente),
`/aguardando` (na fila, aguardando nova tentativa, interrompida, bloqueada; sem posição numérica) e uma linha em
`/status`. `/cancel <E…> [motivo]`: tarefa sem posse (na fila, interrompida, bloqueada) é cancelada na hora, sem
processo; tarefa em execução recebe o pedido durável (evento `CancelamentoSolicitado`, autor e motivo), que só quem tem
a posse honra (antes de iniciar, no heartbeat, na conclusão), encerrando a sessão reservada e gravando `Cancelada` sob
fencing, sem reexecução; o sinal em memória só acelera. No máximo um aviso por transição, sem garantia de entrega (sem
outbox). Sem pausa nem retomada. Sem `Orquestracao:Habilitada`, os comandos novos respondem que não estão habilitados.
A etapa da Tarefa grava, sob posse e antes do turno, a sessão reservada que a executa, e o detalhe mostra esse `S…`.
Motivos e erros são redigidos sobre o texto integral antes de normalizar e cortar. Sem migration nova.

## Cadastro de grupos de agentes (#308, AD-69 — primeira entrega)

`GrupoDeAgentes` (nome imutável, único e nunca reutilizado; ativo/desativado/arquivado), `VersaoDoGrupo` imutável com
participantes (agente registrado, papel, responsabilidades, escrita), roteiro de forma fechada (implementar, revisar,
corrigir opcional, aprovação humana), política (rodadas de correção, paralelismo 1, repositórios, duração) e hash
SHA-256 canônico, no schema `orquestracao` (migration `GruposDeAgentes`, triggers de imutabilidade). Participantes
conferidos contra a versão atual de cada agente ao salvar, ativar e resolver: implementar/corrigir exigem Codex com
escrita e `implementar`; revisar exige Codex sem escrita e `revisar`; e o agente que revisa nunca é o mesmo de um papel
que escreve (implementar, corrigir ou continuidade), conferido pelo `IdAgente` e não pelo papel (#374). Versão nova só vale depois de `/grupo ativar
<nome> v<N> <hash>`, decisão humana gravada com o hash aprovado e conferida pelo banco. Telegram: `/grupos`,
`/grupo criar|ver|editar|ativar|descricao|desativar|reativar|arquivar`. Ainda não há execução de grupo: o roteiro, o
gate final e o `dante_coordenacao` vêm nas próximas entregas da #308. Exige banco e `Orquestracao:Habilitada`;
desligado no homelab; migration não aplicada no banco canônico.

## Gate durável do roteiro (#308, AD-69 — segunda entrega)

Execução `Roteiro` com a versão ativa do grupo congelada, snapshot imutável dos participantes (versão e hash de cada
agente) e hash do snapshot conferido antes de decidir ou continuar. Objetivo nunca gravado bruto: redigido, com flag
de alteração e SHA-256 do original; depois de um reinício, se a redação o alterou, a execução pede um objetivo
sanitizado (`/execucao objetivo E… <tarefa>`). Progressão fixa implementar → revisar → corrigir (rodadas limitadas)
→ aprovação humana; esgotar as rodadas bloqueia. O gate é linha do ledger (`pedidos_de_aprovacao`) vinculada ao hash
do artefato revisado e sobrevive a reinício; decisão única do dono por `/execucao aprovar|corrigir|recusar`, que só
vale se o conteúdo atual da worktree, recalculado dentro da transação da decisão (antes e depois de gravá-la), ainda
for o revisado; senão nada é decidido e `/execucao revisar` pede uma nova revisão. No gate,
a worktree fica `AguardandoDecisao` (exclusiva, sem limpeza, fora da capacidade): o slot de escrita fica livre e é
readquirido sob a trava na correção. Aprovar encerra sem commit, push ou PR e preserva a worktree alterada. Migration
`GateDoRoteiro` não aplicada no banco canônico.

## Executor do roteiro e dante_coordenacao (#308, AD-69 — terceira entrega)

`/grupo <nome> @alias <tarefa>` enfileira o roteiro; o `ExecutorDeRoteirosDaFila` roda um passo por trabalho, cada um
numa sessão Codex reservada e separada: implementar e corrigir com escrita confinada na worktree; revisar com um perfil
de permissões do Codex imposto pelo sandbox do SO (lê só a worktree, o mínimo de runtime e o executável do Codex; sem
escrita, rede, conectores, imagens, subagentes, busca nem escalonamento; comandos sem nenhuma variável herdada do
processo, por `shell_environment_policy` imposta e conferida em `config/read`), confirmado pelo `thread/start`, e o diff da
worktree no prompt, com hash canônico. O veredito só vale registrado pela ferramenta `entregar_resultado`, num canal por
sessão (pipe exclusivo, token da sessão, escopo fixado pelo orquestrador), no caso de uso confiável: um por etapa,
imutável, idempotente, sem credencial. Sem veredito, um lembrete e depois falha. O gate abre com o hash revisado e a
pessoa decide no `/execucao`. Um repositório por roteiro (vinculados recusados). Evidência opt-in com o Codex real num
turno real (modelo de teste local): arquivos fora da worktree não existem no sandbox, escalonamento e escrita são
negados, e o veredito chega pela ferramenta. Migration `VereditosDeRevisao` não aplicada no banco canônico.

## Continuidade por cota do roteiro (#344, AD-84)

Um grupo Roteiro pode declarar `continuidade=<papel>,<papel>[,…] [limiar=98]`: os papéis com escrita, em ordem de
preferência, que podem executar implementar e corrigir. Na fronteira de cada passo de escrita, o executor lê a cota de
cada implementador capaz (AD-31) e decide de forma determinística, a mesma regra para Claude e Codex: o ativo continua
abaixo do limiar; no limiar (qualquer janela) ou com erro real de limite, o próximo elegível assume a mesma worktree a
partir de um checkpoint imutável (arquivos alterados, branch, SHA base, hash, próxima ação); sem ninguém elegível, o
roteiro pausa sem processo e sem consumir tentativas até o reset informado ou a reconsulta, e retoma sozinho, inclusive
depois de um reinício. Leitura indisponível nunca autoriza escrita; histerese e um máximo de trocas evitam alternância
sem fim. Durante o passo, a leitura só marca a troca para a próxima fronteira. A revisão continua de outro papel,
somente leitura. `/execucao E…` mostra o ativo, a pausa e o último checkpoint. Migration `ContinuidadePorCota` não
aplicada no banco canônico; nada é ativado.

## Delegação rastreada (#309, AD-70 — domínio, persistência, Application, fila e executor)

O ledger representa árvores de execução: toda execução tem raiz, pai e profundidade, e a `Delegada` nasce só de uma
`Delegacao`, filha da origem, com a autoridade e o contexto dela; o banco confere a hierarquia na inserção e a mantém
imutável. A `Delegacao` liga origem, etapa, subordinada e as versões congeladas do solicitante e do destinatário, com
contrato tipado do catálogo fechado (`consulta.v1`, `revisao.v1`, validados no servidor e gravados na forma canônica),
objetivo redigido, prazo e duração, estados com transições conferidas no domínio e no banco, resultado gravado uma vez
pelo autor congelado e imutável, e nenhuma exclusão. As regras (sem escrita, sem autodelegação nem ciclo,
profundidade, fan-out, orçamento da raiz, destinatário concedido e ativo, capacidade, repositórios na interseção,
limites) são aplicadas antes de gravar. Teto global: profundidade 1, 4 delegações, 30 min para iniciar, 60 min de
duração, paralelismo 1. A versão do agente ganha `coordenacao`, `PodeConsultar` e limites, com o JSON canônico do
formato 1 preservado quando a delegação não é definida (hashes antigos e de grupos inalterados). A mesma unidade de
trabalho é uma só delegação, em qualquer estado (índice único, conferido com gravações concorrentes reais): repetir para o
mesmo agente devolve a original como está, mesmo terminal, e outro agente é recusado.

Ciclo operacional (PR 2): o caso de uso interno `IDelegacoesAppService` solicita e aceita numa transação serializada
pela raiz (trava da raiz e da origem antes de contar e inserir; duas chaves simultâneas nunca passam do orçamento),
gravando a subordinada, a delegação, os eventos e o trabalho da fila durável, tudo ou nada. O
`ExecutorDeDelegacoesDaFila` confere a delegação antes de qualquer processo (destinatário ativo na versão congelada e
íntegra, concessão, contrato, entrada, autoridade, raiz, capacidade, só leitura, prazos), abre uma sessão reservada em
plan no contexto congelado da origem, sem o ambiente do Worker e só com o `dante_coordenacao` no perfil `delegacao`, e
grava sob posse o resultado entregue pela ferramenta `entregar_resultado` (validado no servidor, com evidências de
arquivo existentes; recusado, o agente corrige e entrega de novo), só da sessão vinculada à etapa; texto livre nunca
é resultado (um lembrete e, sem entrega, falha). A origem que conclui a etapa com delegações abertas espera
(`AguardandoDelegacoes`) e é retomada, na transação que encerra a última delegação, com uma etapa nova de leitura que
o executor da Tarefa monta do ledger (desfechos como dado não confiável) e responde ao dono. Prazo para iniciar e
duração expiram a delegação; falha, tentativas esgotadas e cancelamento (da delegação ou da origem, pelo evento
durável do #305) também a encerram e retomam a origem que espera; a recuperação na inicialização retoma origens
prontas sem executar a filha de novo.

Ferramentas (PR 3): no mesmo `dante_coordenacao` da #308 (servidor, pipe, token e limite), com catálogo por perfil
fixado no canal da sessão. A etapa de leitura da `/tarefa` cuja versão concede `coordenacao` e pode consultar alguém
recebe `consultar_agente` (só `consulta.v1`; gravada sob a posse da etapa e só pela sessão vinculada a ela, do mesmo
dono: sem vínculo, outra sessão, posse antiga ou etapa concluída, nada é criado) e `estado_da_execucao` (delegações
desta execução com estado, último marco de progresso e resultado estruturado). As duas, e a `entregar_resultado` da
subordinada, rodam sem pedir aprovação em plan (Claude: `--allowedTools`; Codex: só essas ferramentas do
`dante_coordenacao`, na thread da sessão). A retomada da origem não recebe o servidor. `revisao.v1` é recusado até
existir artefato verificável. Exige banco e
`Orquestracao:Habilitada` (desligado no homelab). Migration `Delegacoes` não aplicada no banco canônico.

## Coordenação por papel (#310, AD-75 — domínio, persistência, execução, MCP, síntese e interface)

Etapa 8 da Epic #296, em três entregas (PR 1: domínio e persistência; PR 2: casos de uso, fila e executor; PR 3:
ferramentas do coordenador no `dante_coordenacao`, síntese validada, cadastro, comandos e avisos). Exige banco e
`Orquestracao:Habilitada`, desligado no homelab: em produção, nada cria uma coordenação enquanto a chave não for
ativada. Um grupo pode ter o modo `Coordenador` (papel do coordenador indicado, sem roteiro e
sem participante com escrita; o hash do modo Roteiro continua byte a byte o mesmo). A execução `Coordenada` aponta para
a versão do grupo e para a versão congelada do coordenador, com snapshot imutável (`CoordenacaoDaExecucao` +
participantes) que é a autoridade da execução: mudanças posteriores no cadastro não a ampliam.

O plano proposto é validado por `ValidacaoDoPlano`, pura e determinística, antes de qualquer delegação: forma fechada,
papéis do snapshot, coordenador sem unidade, só `consulta.v1` com a capacidade da versão congelada, entrada canônica do
contrato, tamanhos, dependências sem ciclo e no máximo 4 unidades (o teto de delegações por execução, que vale também
entre revisões). Escrita é recusada com `RequerGateway` (depende da #311). Todas as recusas voltam com motivo e
unidade. O plano gravado (`PlanoDaCoordenacao`) é a forma canônica com SHA-256 calculado pelo D.A.N.T.E.; a aprovação
reutiliza o gate (`PedidoDeAprovacao` com finalidade `PlanoSomenteLeitura`, vinculado ao hash) e autoriza só aquele
plano somente leitura. Aprovado, o plano vira etapas `UnidadeDoPlano` + `DependenciaDeEtapa` em ordem topológica; cada
unidade é despachada por `Delegacao.CriarDoPlano` (autorização só do plano aprovado e do snapshot, sem `PodeConsultar`).
Replanejar cria a revisão seguinte (máximo 3 versões), só por unidade sem resposta ou correção pedida no gate,
marcando a anterior `Substituido` e só as etapas pendentes dela `Ignorada` com motivo.

O banco confere de novo: hash = SHA-256 do conteúdo, plano e snapshot imutáveis, plano `Aprovado` só com a decisão do
gate sobre o mesmo hash (no commit), unidade só de plano aprovado e de participante do snapshot que não é o
coordenador, dependência em ordem topológica, despacho de Coordenada só de unidade de plano aprovado para o
participante do papel (versão e hash do snapshot), por `consulta.v1` e com a capacidade. Migration
`CoordenacaoPorPapel`, não aplicada no banco canônico; exige banco e `Orquestracao:Habilitada` (desligado no homelab).
Paralelismo continua 1.

Execução (PR 2, `ICoordenacoesAppService` e `ExecutorDeCoordenacoesDaFila`):
- **Planejamento:** sessão reservada da versão congelada do coordenador, em `plan`, no contexto congelado, sem o
  ambiente do Worker e vinculada à etapa. A proposta chega pela ferramenta `propor_plano` (PR 3), gravada na hora sob
  a posse da etapa; o turno que termina sem ela conta como recusa. O servidor valida e:
  - se o plano é válido, grava a revisão e abre o gate;
  - se é inválido, devolve as recusas uma vez, na mesma sessão (contadas pelo evento `PlanoRecusado`);
  - se é inválido de novo, encerra sem plano, filhos nem trabalhos.
- **Gate do plano:** aprovar (pelo hash) materializa as unidades. Corrigir abre uma revisão `PedidoHumano`, com
  planejamento próprio. Recusar cancela.
- **Despacho:** uma etapa mecânica de avanço despacha uma unidade por vez como delegação `consulta.v1`, executada pelo
  `ExecutorDeDelegacoesDaFila`. A conferência da subordinada de uma Coordenada é pelo plano aprovado e pelo snapshot,
  não por `PodeConsultar`.
- **Retomada:** a retomada da origem conclui a unidade pelo desfecho da delegação e despacha a seguinte.
- **Fim da execução:**
  - nada a despachar e unidade sem resposta: replanejamento `UnidadeSemResposta`, com gate próprio, se couber revisão
    e orçamento;
  - senão, com ao menos uma unidade respondida, a síntese do coordenador (PR 3); sem nenhuma, o fim direto;
  - o estado final vem das unidades: todas respondidas, `Concluida`; senão, `Falhou`, com as dependentes `Ignorada`.
- **Cancelamento e qualquer fim:** encerram o plano em espera e as etapas abertas; as subordinadas recebem o pedido
  durável.
- **Consolidação mecânica:** trilha do ledger com todas as unidades de todas as revisões, com agente, versão, sessão,
  resultado, hash e desfecho. É validação estrutural: não avalia mérito nem infere consenso.

MCP, síntese e interface (PR 3):
- **Ferramentas do coordenador:** dois perfis novos no mesmo `dante_coordenacao` (servidor, pipe, token e limite),
  um por etapa: `planejamento` (`propor_plano`) e `sintese` (`entregar_sintese`). O perfil é o da etapa que o
  orquestrador abriu, só em `plan`, e não exige concessão no agente (é o único canal de saída da etapa, de mundo
  fechado). Recusas voltam na resposta da ferramenta; a correção única continua contada no ledger.
- **Síntese validada (D7):** `ValidacaoDaSintese`, pura, confere a síntese contra a trilha mecânica recalculada do
  ledger: todas as unidades de todas as revisões citadas; conclusão e divergência só com unidade respondida, citada
  pelo hash do resultado persistido; divergência com ao menos duas unidades; unidade sem resposta só em inconclusivo;
  sem campo desconhecido nem credencial. Forma canônica e SHA-256 do servidor, gravadas em `sinteses_da_coordenacao`
  (uma por execução, imutável; o trigger só aceita com a execução aberta, a etapa de síntese em execução e a sessão
  desta execução e do coordenador congelado, mesmo por SQL direto; migration `SinteseDaCoordenacao`, não aplicada no
  banco canônico). Uma correção; inválida de novo ou não entregue, a etapa de síntese falha e a execução termina pelas
  unidades, só com a trilha. A etapa de síntese é um turno do coordenador com o papel e a versão do snapshot.
- **Cadastro:** `/grupo criar <nome> coordenador=<papel>` (sem roteiro, sem escrita, alguém além do coordenador com
  capacidade para `consulta.v1`); a edição mantém o modo.
- **Comandos:** `/grupo <nome> @alias <tarefa>` cria a Coordenada quando a versão ativa é do modo coordenador;
  `/execucao E…` mostra plano, unidades e gate; `/execucao aprovar|corrigir|recusar E… <hash>` decide o plano;
  `/execucao consolidacao E…` mostra a trilha mecânica e, à parte, a síntese, cada uma com o seu alcance.
- **Avisos ao dono:** plano aguardando aprovação (unidades, hash e comandos), planejamento sem plano, fim (estado,
  contagens e síntese) e cancelamento.

Limitações:
- Limite de provider (D9) chega como falha do turno, com o texto do provider preservado. Os drivers não expõem
  classificação nem `Retry-After`, e a unidade consome a vaga do orçamento (decisão pendente).
- Não há replanejamento humano fora do gate (decisão pendente).
- A síntese é validação estrutural: não avalia o mérito, não resolve divergência e não prova consenso.
- A consolidação no Telegram corta resultados e textos longos para caber numa mensagem; o ledger guarda tudo.

## Aprovação de ação protegida (#311, AD-72 — domínio, persistência, gateway, decisão e entrega)

As três entregas do gateway (etapa 9 da Epic #296):
- PR 1 (#324): domínio e persistência;
- PR 2 (#325): o gateway na Application com o adaptador de decisão do Telegram;
- PR 3: o primeiro consumidor, a entrega do artefato aprovado do roteiro por commit local.

- **Entrega do artefato do roteiro** (`/execucao entregar E… [mensagem]`, `IEntregaDoArtefatoAppService`): depois do
  gate do roteiro aprovado, o dono pede a entrega, que vira um pedido no gateway. Ela só existe com a worktree deste
  host na base e com o conteúdo igual ao aprovado no gate.

  O payload leva o hash do gate, o HEAD como base, a branch, a mensagem e o autor configurado. A aprovação é a do
  `/acoes`, e o adaptador executa logo depois de aprovar. O gateway remonta o payload com o conteúdo, o HEAD e o autor
  de agora: qualquer diferença cancela.

  O commit é feito pelo Git fechado do `GerenciadorDeWorktreesGit`:
  - nenhum processo Git da entrega lê arquivo da worktree. O D.A.N.T.E. lê os bytes, grava os blobs pela entrada
    padrão sem filtro e monta a árvore num index privado. Assim, filtros de conteúdo (comandos externos como o do
    Git LFS) nunca rodam, mesmo que a configuração mude durante a operação;
  - a leitura dos bytes é confinada pelo kernel à worktree (`openat2` a partir de um handle da raiz, sem link em
    nenhum componente e com o mesmo inode na leitura). Um arquivo ou diretório trocado por link, ou um hard link, é
    recusado. Todos os caminhos são lidos e validados antes de o primeiro blob ser gravado;
  - a raiz é aberta antes da validação, e a validação roda sobre o handle. Todo processo Git da entrega, inclusive
    os que gravam, roda no handle com `GIT_DIR` fixo no diretório Git da worktree registrada. Uma worktree trocada
    por outro diretório no mesmo caminho é recusada antes do primeiro blob e antes do `update-ref`;
  - o estado observado de um `Incerto` (no momento ou na recuperação depois de um reinício) usa a mesma identidade
    conferida no handle; sem ela, é dito ilegível, sem consultar o diretório que ocupa o caminho;
  - a configuração com filtros é recusada no começo, com o motivo;
  - o hash é conferido a partir da árvore montada, que é exatamente o que o commit recebe;
  - `commit-tree` cria o commit com o autor configurado;
  - a branch da worktree passa da base para o commit por `update-ref` com o valor antigo (compare-and-swap).

  Resultado: exatamente um commit, sem push, sem hooks e sem tocar o checkout principal. O SHA fica no resultado da
  aprovação no ledger e a worktree e a branch são preservadas.

  Desfechos:
  - falha antes de mover a branch é `Falhou`, sem tocar no index nem na branch; um pedido novo pode ser feito;
  - depois do commit conferido, o index da worktree passa a ser a árvore gravada;
  - depois, só o estado real da branch decide entre `Executada` e `Incerto`;
  - num `Incerto`, inclusive por reinício no meio, o estado observado (HEAD, commits além da base, index contra o
    HEAD, sem ler os arquivos) vai ao ledger e ao aviso, e nada é repetido.

  Uma entrega por execução, com a execução travada do exame dos pedidos à gravação: pedidos simultâneos criam um
  só. A executada é informada; a incerta ou em execução recusa um pedido novo.
- **Identidade Git** (`Orquestracao:Entrega:AutorNome` e `AutorEmail`): explícita e obrigatória, nunca herdada do Git
  do host. Sem ela, ou inválida, a entrega é recusada com o motivo e nada é pedido; o resto do Worker não muda.

- **Gateway das ferramentas de sessão** (`GatewayDeFerramentas`, Application): toda chamada do `dante_coordenacao`
  passa por ele, na ordem identidade (sessão e perfil do canal exclusivo, nunca do agente), catálogo fechado,
  concessão do perfil, schema da ferramenta e política. As cinco ferramentas têm política `Nunca` e fazem exatamente o
  que faziam, com as mesmas mensagens; ferramenta desconhecida ou não concedida recebe a mesma recusa; ação protegida
  nunca executa por chamada direta. Sem gateway, o canal responde indisponível e nada executa (fail-closed). O Worker
  registra no log ferramenta, perfil, sessão e desfecho, sem argumentos; o efeito de cada ferramenta continua no
  ledger pelo caso de uso dela.
- **Caso de uso das aprovações** (`IAprovacoesDeAcaoAppService`): pedido pelo catálogo (fora dele ou sem proteção, é
  recusado) com o solicitante identificado pelo comando do dono ou pela etapa da sessão (versão congelada); o mesmo
  payload vigente devolve o pedido existente. Decisão só do dono da raiz, com o hash exibido, uma vez (decisões
  simultâneas: uma vale). Agente desativado ou com outra versão entre o pedido e a decisão ou a execução cancela.
  Execução única pelo consumidor da ação: payload remontado e comparado pelo hash, início gravado sob `xmin` (de
  tentativas simultâneas, uma executa), exceção ou interrupção no meio vira `Incerto`, nunca repetido. Motivos e
  resultados são redigidos; os parâmetros aparecem redigidos e cortados, nunca o payload bruto.
- **Expiração e recuperação**: na partida do Worker, antes do polling, o que estava `EmExecucao` vira `Incerto` e o
  vencido expira; depois, a cada minuto, os vencidos expiram. O dono é avisado no Telegram. Pressupõe um Worker por
  banco (paralelismo 1).
- **Telegram** (`/acoes`, `TelegramAprovacoesDeAcao`): lista os pedidos em aberto do ledger com resumo redigido, hash
  curto, prazo e botões Aprovar/Recusar (ou os comandos `/acoes aprovar|recusar <id>`). O botão leva só o pedido e o
  hash exibido; dono, prazo, hash e revogação são conferidos pela Application. Botões de antes de um reinício
  continuam valendo só se a Application aceitar a decisão.

- **Catálogo fechado** (`CatalogoDeAcoes`): nome, risco (`Leitura`, `EscritaInterna`, `EfeitoExterno`), política
  (`Nunca`, `ConformeModo`, `Sempre`), repositório alvo e parâmetros tipados. As cinco ferramentas do
  `dante_coordenacao` entram com política `Nunca`. A única ação protegida é `dante.entregar_artefato_do_roteiro`
  (commit local do artefato aprovado no gate, com identidade explícita do autor), consumida no PR 3.
- **Payload canônico** (`PayloadDaAcao`): ação, alvo, capacidades, escopo, execução, etapa, parâmetros e solicitante
  (o dono da raiz ou a versão congelada de um agente), em JSON de chaves ordenadas e texto normalizado, com SHA-256
  calculado pelo servidor. Campo desconhecido, repetido, ausente ou fora da forma é recusado com o motivo.
- **Aprovação** (`AprovacaoDeAcao`, tabela `aprovacoes_de_acao`), entidade própria, separada do gate de etapa:
  - escopo `UmaVez` e validade obrigatória (24 h por padrão);
  - decisão única só do dono da raiz, com o hash exibido (12+ caracteres) e antes do prazo;
  - execução única: o payload é remontado com os fatos atuais, um hash diferente cancela e um prazo vencido expira, e
    a transição para `EmExecucao` sob o `xmin` é o CAS;
  - desfecho `Executada`, `Falhou` ou `Incerto`, este terminal e sem repetição automática.
- **Banco:** confere o hash pelo SHA-256 do payload e prende o payload às colunas. Também confere a ação e o risco do
  catálogo e a etapa da própria execução. O trigger `proteger_aprovacao_de_acao` cobre o dono da raiz, o solicitante
  (o dono da raiz, sem versão nem hash, ou a versão referenciada com o hash da configuração gravado nela, com tipo
  explícito e sem chave a mais), as transições, o decisor, os prazos e a imutabilidade. Um índice único parcial recusa replay por pedido
  novo do mesmo payload vigente, executado ou incerto.
- Migration `AprovacoesDeAcao`, não aplicada no banco canônico. Exige banco e `Orquestracao:Habilitada`, desligado no
  homelab: sem a chave, `/acoes` responde que não está habilitado e a manutenção não roda.

Limitações:
- A política `ConformeModo` continua sem uso; nenhuma ação é pedida por agente.
- Push, PR e merge pelo D.A.N.T.E. continuam fora (Issue própria, com credencial por repositório). Brain e planilhas
  ainda não passam pelo gateway.
- Repositórios com filtros de conteúdo configurados (`clean`/`smudge`/`process`, como o do Git LFS) não são
  entregues: a entrega é recusada com o motivo. O filtro nunca roda na entrega, nem se for configurado durante
  ela, porque nenhum processo Git da entrega lê arquivo da worktree. Conversões sem processo (fim de linha,
  `ident`) também não são aplicadas: se o gate viu os arquivos convertidos, o hash difere e a entrega fica sem
  efeito, com o motivo.
- A entrega exige Linux 5.6+ (`openat2`), x86_64 ou arm64; em outro sistema, é recusada com o motivo.
- Fora da entrega, leituras do Git contra a worktree ainda rodam filtros configurados. São elas:
  - a leitura do diff para o revisor e para a decisão do gate (#308, `ResumirAlteracoesAsync`);
  - o `status` da limpeza de worktrees (AD-71, `RemoverSePossivelAsync`).

  A mesma leitura da #308 também calcula o hash dos arquivos novos abrindo-os pelo nome, sem o confinamento da
  entrega. Ela não grava blob, e o hash dela só serve para comparar com o da entrega.

  Isso está registrado para uma Issue própria.
- Um roteiro tem uma worktree principal. A entrega cobre só ela, como o gate, porque roteiros não têm repositórios
  vinculados.

## Worktrees por execução de escrita (#307, AD-71)

`/tarefa <handle> @alias escrever <texto>` cria uma execução `Tarefa` com etapa de escrita (retomada só com
confirmação), no perfil padrão da versão (acima de `plan`, sem escalonamento), para agente com `implementar` e driver
com confinamento conferido pelo host (AD-79; na configuração atual, Codex). Antes da sessão, o executor planeja uma
worktree por repositório (principal e vinculados), reserva todas
atomicamente sob posse (`reservas_de_worktree`, migration `ReservasDeWorktree`, trava transacional e índices únicos),
cria ou adota cada uma com o `GerenciadorDeWorktreesGit` (conjunto fechado de comandos, sem `--force`, caminho real,
diretório Git comum, branch) e só então abre a sessão reservada confinada: Codex com sandbox `workspace-write` só nas
worktrees, sem `/tmp`, rede, aprovação interativa nem ferramentas, política conferida no `thread/start`. Claude é
recusado, salvo com a composição opt-in do sandbox de SO e a autorização do host (AD-79), que não estão ativas. Limites global (por host) e por repositório no banco, global = 1 (a composição recusa mais); sem
capacidade, o trabalho volta à fila sem contar tentativa. Transições terminais liberam as reservas; a limpeza remove
a worktree limpa e preserva com motivo a alterada, sem apagar branch; diretórios desconhecidos são só relatados.
Evidência opt-in com o Codex real (`DANTE_LIVE_CODEX_SANDBOX=1`): escrever fora das worktrees, no checkout, no
diretório Git comum, em `/tmp`, commit e `update-ref` são negados pelo SO. Exige banco e `Orquestracao:Habilitada`;
desligado no homelab; migration não aplicada no banco canônico.

## Administração de banco e migrations (#199)

ComandosDoBrain preserva a interface local --brain nos dois hosts e separa
importação/auditoria/busca de Banco/ComandosDoBanco. Apenas administração explícita
resolve AdministracaoDoBanco; startup normal não migra. Migrations e snapshot
continuam em Data/Migrations, histórico em brain_meta e canônico em brain_data,
sem migration nova ou projeto Migrator. Fluxo único de geração/listagem/validação
e aplicação documentado no [guia](../development/persistence.md). Health, backup,
restore e códigos 0/1 preservados.

## Composição modular da Infrastructure (#200, #201)

`AddInfrastructure` mantém a API pública e delega a extensões internas em
`Composicao/`: banco/EF e administração, repositories e adapters do Brain,
contexto local e execução de agentes. A classe pública `DependencyInjection` e seu
namespace permanecem compatíveis. Sem conexão não há registros de banco/adapters Brain;
adapters locais continuam disponíveis. A #208 transfere os 22 registros próprios
da Application para `AddApplication`, preservando lifetimes e a API dos hosts.
Testes validam ausência de conexão, unicidade
de registros, validação de DI e isolamento scoped/compartilhamento singleton.

## Proteções da Infrastructure (#201)

Guia [Infrastructure](../development/infrastructure.md) consolida estrutura, novas
entidades/mappings/repositories, migrations e administração explícita sem Migrator.
Testes arquiteturais impedem persistência/migrations nos hosts e migração no startup.
Cobertura administrativa valida migrate idempotente, health pendente/histórico
desconhecido e mensagem de falha sem credenciais; complementa os testes existentes
de filtros, sensibilidade, UoW, concorrência e backup/restore em PostgreSQL real.

## Ownership da composição na Application (#208)

`AddApplication` registra autorização, AppServices e casos da conversa por lista
explícita, além de mapping/policy. Serviços dependentes de ports usam factories
scoped para conservar a inicialização sem banco; port ausente falha na resolução.
Infrastructure registra apenas adapters técnicos. Validators/policies estáticos
continuam puros. DI do DbContext exige autorização, sem fallback administrativo
quando AddApplication é omitido. Testes de composição resolvem a lista integral
com adapters e um CRUD com fakes sem Infrastructure (AD-54).

## Integração de CI (#236, #237, #238, AD-76, AD-77)

Feature `IntegracaoDeCi` na Application, sem Domain nem persistência: porta `IProvedorDeCi` somente leitura, identidade
imutável (alias cadastrado, conexão por referência `secret://host/NOME`, nome e ID do repositório, workflow, execução,
tentativa, job e SHA completo), check agregado por head SHA separado de job e tentativa, transições monotônicas, falha
classificada só com evidência e sanitização de texto do CI como dado não confiável.

O provedor registrado é o GitHub Actions (`ProvedorDeCiGitHubActions`, #237), só com GET na API REST: execuções do
SHA com tentativa e jobs da tentativa, uma tentativa específica e o final sanitizado do log de um job. Só consulta
conexão configurada no host (`IntegracaoDeCi__Conexoes__<id>`) para aliases liberados nela e cadastrados com o mesmo
`dono/repo`; sem isso responde `NaoConfigurada`/`NaoAutorizada` sem rede. Hosted e self-hosted saem pela mesma forma
neutra.

O andamento do CI de um PR (#238, AD-77) é quem chama a porta, sob demanda e sem polling: `/ci [@alias] <número>` ou a
pergunta natural "como está o CI do PR 12 do @alias?" (gramática fechada no `TelegramCi`, antes do Brain e da sessão).
O repositório é o alias explícito, o da sessão ativa ou o ativo; a identidade de CI é o `dono/repo` do cadastro com a
única conexão que libera o alias (vinculado não herda a do principal). O PR é lido na hora (`ObterPullRequestAsync`,
só GET, sem cache) para obter o head SHA atual, e só execuções desse SHA que o provedor associa ao PR contam: commit
novo não herda sucesso, execução do PR vizinho com o mesmo SHA não entra, e execução sem associação a PR não conta e é
informada (sem nenhuma associada, o resultado é indisponível, nunca sucesso). A
resposta traz links do PR e das execuções, o que falhou e o que falta; sem permissão e indisponível nunca viram falha,
e sucesso não é apresentado como liberação para merge. Guia: [ci](../development/ci.md).

A validação da #242 (AD-174) passa cada cenário da Epic pela cadeia inteira de produção contra a API simulada
(`ValidacaoDoCiPontaAPontaTests`) e corrigiu o runner offline: tentativa em fila com job esperando runner é `AguardandoRunner`,
e o diagnóstico aponta runner indisponível depois de 15 min. Ativação, permissões, leitura dos estados, problemas, riscos
residuais e estágios de liberação: [ci-operacao](../development/ci-operacao.md). O roteiro com o GitHub real está pendente.

## Planilhas genéricas (#224)

Feature `Planilhas` na Application (AD-55) com contratos provider-agnostic e sem domínio:
`PlanilhasAppService` sobre `IPlanilhaService`, `IConexaoDePlanilha`, `ICadastroDePlanilhas` e
`IAuditoriaDePlanilhas`. A Infrastructure implementa Google Sheets por HTTP (OAuth local com PKCE e
credencial AES-GCM; adapter com renovação após 401 e repetição de 429/5xx), cadastro e auditoria em
`~/.dante/planilhas`. O Worker expõe a capacidade às sessões por MCP stdio (`--mcp-planilhas`) e
mapeia a aprovação MCP do Codex (`mcpServer/elicitation/request`) para o fluxo de aprovações. A
planilha de treino é cenário E2E sobre o emulador da API, sem código de treino na produção; o
`LivePlanilhasEvidenceTests` cobre a planilha real (opt-in). Spike com as CLIs reais (Claude Code
2.1.287, codex-cli 0.159.3) confirmou o servidor MCP do Worker, leitura sem aprovação e escrita por
aprovação. [Guia](../development/planilhas.md).

A ampliação da #224 acrescenta `GooglePlanilhasAdapter`, que seleciona por MIME o adapter
Sheets existente ou `GoogleDriveXlsxAdapter` (Drive v2, que conserva Files.etag). XLSX usa
`DocumentoXlsx` em memória, sem pacote novo: lê shared strings, valores, fórmulas em cache
e mesclagens; escreve células e acrescenta linha sem alterar o formato/ID. Application
propaga revisão esperada e observações neutras. Permissão Drive é opt-in na autorização,
persistida na credencial cifrada para o processo MCP. Versão divergente/If-Match 412, ETag
ausente/fraco, aba protegida, assinatura ou alvo em fórmula compartilhada/matricial recusam
escrita. Sem recálculo ou reprodução de formatos de exibição; limites no guia. Testes
emulados cobrem preservação, conflitos, OAuth, MCP e proteções. O teste opt-in no XLSX real do Drive
comprovou escrita, leitura posterior e restauração no mesmo arquivo, com autorização do
usuário. Leituras do teste repetem apenas conflitos transitórios de revisão após upload;
escritas não são reaplicadas automaticamente. HTTP 412 real não foi provocado; proteção
condicional continua coberta pelo emulador.

A correção de review da #224 limita busca/valores Sheets a 250 mil posições e respostas a
16 MB; descrição de grades maiores não calcula área usada. Append não repete rede/5xx
com resultado incerto. Cadastro/auditoria têm lock de arquivo entre processos; falha de
auditoria após escrita informa que a operação foi aplicada e não deve ser repetida.
Cadastro por alias/ID e mutações de regiões são atômicos sob o lock entre processos,
incluindo validação e leitura do estado atual. MCP anuncia sobrescritas de valores
com destructiveHint=true.
Revogação Google só é confirmada em sucesso; configuração DANTE_GOOGLE_KEY é recusada
para evitar incompatibilidade com MCP, e segredo OAuth/chave são filtrados dos agentes.

## Brain por ferramentas MCP (#226)

Sessões Claude/Codex com configuração, storage e escopo Brain autorizados recebem
`dante_brain`, composto com `dante_planilhas` por providers independentes. MCP stdio
encaminha ao Worker por pipe local exclusivo de sessão; Worker mantém credenciais e
chama AppServices. Troca de conversa/escopo exige nova sessão; encerramento revoga o pipe.
Ferramentas cobrem busca, proveniência, captura/correção/listagem de candidatos,
propostas de consolidação/descarte/relação e snapshot operacional. Aprovação da CLI
não confirma negócio: o usuário confirma propostas no Telegram, com expiração e
revisão esperada. Captura preserva título/tags opcionais no histórico JSON e promoção;
sem migration ou endpoints WebApi. A listagem de pendentes aceita tags (todas exigidas,
sem distinguir maiúsculas, somente da revisão atual) e texto (substring literal em
título ou conteúdo atual, sem distinguir maiúsculas), combinados por AND (#253).
Filtros SQL parametrizados antecedem a paginação e mantêm autorização global,
ordenação por ID e limites existentes. Tags ausentes/nulas no legado não satisfazem
tags exigidas; tags removidas por correção não recuperam o candidato. Busca de
conhecimentos e pacote de contexto continuam sem candidatos.
[Guia](../development/brain-mcp.md), AD-56.

A diferença lexical entre busca MCP e contexto automático é explícita no contrato
e no schema (#254): o MCP preserva a consulta (AND implícito, `or` e frases);
o Telegram extrai até 16 termos com sua lista local de palavras vazias e combina por
OR. A normalização não é compartilhada e não há parâmetro modo. Ambos usam o dicionário
português do PostgreSQL. Caso #147 e operadores estão cobertos por regressões; ranking,
busca híbrida, limites e comportamento de execução foram preservados. Hífen é aceito
pelo parser, mas a seleção por pontuação atual não garante exclusão do termo negado;
a ressalva está documentada e testada, sem alteração dos índices.

A #147 acrescenta uma segunda tentativa apenas na busca explícita lexical vazia,
com famílias limitadas de limpeza/encerramento e subprocessos. Preserva todas as
âncoras de cada alternativa, filtros, revalidação e paginação; não complementa
resultado já encontrado nem reformula operadores, negações, ID ou consultas do
Context Builder. Sem família reconhecida, fora dos limites ou sem correspondência,
mantém a abstenção. Não equipara subordinados a processos. A explicação identifica
a expansão, sem embeddings ou mudanças de índice/configuração. Corpus congelado,
negativas, precisão/Recall@5 e latência têm ensaio reproduzível; isso não conclui
o GO/NO-GO nem a medição real de tokens da #147. Detalhes no guia MCP.

O snapshot aceita `ids_decisoes_confirmadas` opcional pelo MCP (#256): lista completa
substitui, `[]` limpa e omissão preserva. Até 20 entradas, deduplicadas pelo domínio;
IDs devem apontar para decisões confirmadas, válidas, no mesmo escopo e compatíveis
com a sessão e a classificação do snapshot. A resolução mantém recusas sem oráculo,
e a Application reutiliza as validações existentes. Snapshot novo permanece Pessoal;
não há elevação automática de sensibilidade. Fluxo documentado: declaração literal,
candidato Decisao/DitoPeloUsuario, confirmação Telegram, consulta do conhecimento
Confirmado e referência por ID. A conversa natural preserva a lista, sem nova gramática.
Context Builder mantém revalidação na recuperação. Sem migration ou mudança em
autoria, confirmação e promoção.

`DadosDoContexto.Referencias` aceita formatos tipados por ID/revisão (#255):
conhecimento, candidato e fonte. O Context Builder resolve apenas a revisão indicada,
registra descartes por divergência/indisponibilidade e mantém texto livre/malformado
como contexto operacional. Candidatos entram como pendentes, não confirmados, sem
Tipo/Status de conhecimento; fontes entram como fonte_bruta, com autoria. Escopo,
sensibilidade, redação, orçamento/limite e JaInjetados são preservados; Secreto nunca
entra no contexto automático. Referências têm prioridade após conhecimentos confirmados
e antes do snapshot textual. Fonte tipada representa o documento inteiro, sem fallback
para trechos atuais. Não há registro de evidências da #257 nem mudança na busca da #258.

O MCP usa a mensagem autenticada do turno ativo, preservada junto à entrada na fila.
Mensagens recebidas/enfileiradas não substituem essa evidência; entradas sem contexto
autenticado revogam o acesso. Captura e correção factual exigem conteúdo na origem.
Relações são projetadas somente quando ambos os alvos permitem leitura; sua prova
bruta não é exposta no canal MCP. Sessão ausente/revogada falha fechado.

Steer nativo aceito pelo driver atualiza a evidência autenticada do Brain; steer
recusado mantém a origem anterior. Respostas textuais a perguntas do agente não
alimentam evidência factual no MCP neste MVP. A listagem de relações percorre
páginas internas de até 100 itens até preencher o limite de relações permitidas
ou esgotar a vizinhança; o indicador de limite conta apenas relações autorizadas.
O prazo por operação continua limitando o percurso, sem retornar lista parcial
como se a vizinhança tivesse sido esgotada.

Erros MCP retornam código estável em conjunto fechado (`entrada_invalida`,
`revisao_desatualizada`, `nao_encontrado_ou_nao_autorizado`, `escopo_mudou`,
`indisponivel`) com mensagem fixa e detalhe opcional escrito pelo adapter, sem texto
de exceção (#251). Inexistente, outro escopo, sensibilidade não permitida, conteúdo
protegido e item inativo produzem resposta idêntica; ID do tipo errado só é apontado
quando o outro item é visível ao agente. Relação com tipos incompatíveis é recusada
na preparação, e a confirmação no Telegram informa a causa classificada.
`escopo_mudou` continua encerrando o canal.

## Reconhecimento do Brain no harness (#228)

Claude e Codex recebem contrato explícito do Brain como capacidade interna, com estado
(disponibilizado/indisponível) da sessão. Não procuram plugins/connectors nem pedem URL
externa para Brain. O contrato acompanha a recriação de thread por `/clear` e o handshake
MCP; orienta consulta, captura com inferência/proveniência, revisão e confirmação de
propostas no Telegram. `brain_atualizar_conhecimento` corrige o mesmo ID com histórico
e deixa a nova versão inferida; `brain_consolidar_duplicatas` conserva o destino,
incorpora proveniências e substitui duplicatas explicitamente selecionadas. Ambas
revalidam escopo/revisões na confirmação Telegram e mantêm as políticas da Application.
E2E opt-in com ambas as CLIs lê README de repositório Git descartável, captura inferência
e recupera o conhecimento/proveniência em nova sessão, sem descoberta de plugin.

## Conversa e descoberta de planilhas (#230)

O harness de Claude/Codex compõe contrato de conversa e de planilhas com o contrato
Brain. Pedidos que dependem de dados pessoais ausentes do contexto consideram a
capacidade interna de planilhas: aliases/descrições orientam descoberta progressiva,
sem regras de domínio nem leitura indiscriminada. Brain indisponível não bloqueia
outra capacidade. O contrato permanece na recriação de thread por `/clear`.

Eventos de início de ferramenta conservam descrição/identidade técnica e levam
apresentação opcional. Drivers resolvem nomes estruturados em catálogo central;
Telegram mostra progresso/falha amigáveis, com fallback genérico para ferramentas
não conhecidas. Comandos de terminal mantêm exibição própria. Logs debug conservam
servidor/nome da ferramenta sem seus argumentos. Texto literal do agente não é
reescrito; linguagem natural é orientada no harness.

`LiveDescobertaDePlanilhasTests` passou com Claude Code 2.1.292 e codex-cli 0.159.3
em 2026-10-08, usando
Google emulado, MCP/Application/adapters reais e Telegram gravado. O pedido por
pendências de uma data, sem mencionar planilha, encontrou o cadastro, descreveu,
leu região pequena e respondeu corretamente, sem identificadores técnicos no canal
normal. Não acessa nem altera a planilha do usuário. Execução no guia de planilhas.

## Repositórios vinculados (#232)

Um repositório cadastrado pode vincular outros (`/repo link @front @back`), persistidos em `Links` do catálogo. O
resolvedor mantém a precedência da AD-27 para o principal e congela os vinculados diretos no `JobExecutionContext`;
vinculado ausente, diretório inexistente ou checkouts sobrepostos recusam a execução sem fallback. Claude recebe
`--add-dir` por vinculado; Codex recebe `--add-dir` no `exec` e `writable_roots` confirmados no `app-server`, também no
clear e na troca de modo. O ambiente é só do principal. Sobreposição é verificada sobre o caminho físico, e o
vinculado sai da resolução por ele. O estado local de cada checkout (branch, arquivos sem commit, commits não
enviados) aparece no fim dos jobs e em `/status`. O contrato multirrepositório orienta o agente a entregar
branch e PR por repositório alterado, com referência cruzada, sem PR em repositório sem alteração e sem merge.
General Mode e execuções sem vínculo não mudam.

## Autoria da fonte na captura Brain (#264)

O Worker valida o autor da mensagem respondida antes de aceitar origem literal no
MCP e conserva essa identidade ao transportar o contexto entre turnos. A captura
natural de mensagem do bot gera conclusão do agente, inferida mesmo após confirmação;
mensagem própria mantém fonte selecionada. Outro autor ou ausência de autor não
é tratado como usuário. DocumentoFonte persiste autoria explícita, usada na geração
de candidatos. A migration 20261102150504 acrescenta autoria Desconhecida ao legado,
sem reclassificar registros: gerar candidato exige reimportação com autoria conhecida.

## Vínculo incidente → solução entre candidatos (#259, AD-61)

`brain_vincular_candidatos` registra a intenção de `ResolvidoPor` entre um candidato
Incidente e um candidato Solucao pendentes, com revisões, escopo exato e sensibilidade
iguais aos de `brain_criar_relacao`. A intenção vive em `VinculoEntreCandidatos`
(migration 20261104135608, tabela nova). Nenhuma relação existe enquanto algum lado
for candidato; quando o segundo lado é consolidado pela confirmação no Telegram, a
relação é criada uma única vez na mesma transação. Status, tipo e natureza dos dois
conhecimentos não mudam: conclusões do agente seguem `Inferido`. Descartar/rejeitar
um lado, ou consolidá-lo inativo ou com tipo incompatível, cancela a intenção. O
Context Builder passa a expandir pela relação depois da consolidação. O caminho legado
`IdIncidente`/`IdSolucao` (candidato Aprendizado sobre conhecimentos) não mudou.

## Evidências do agente como fonte bruta (#257, AD-60)

`brain_registrar_evidencia` registra uma evidência Markdown por chamada como
DocumentoFonte de autoria Agente, no escopo da sessão, com origem `evidencia:<guid>`,
título, tags, justificativa opcional e proveniência de sessão única em colunas
próprias (migration 20261103205445; legado fica neutro). Recusa credenciais, marcadores
de transcript/raciocínio privado (regra compartilhada com o snapshot), Confidencial/
Secreto e conteúdo acima de 20 mil caracteres. Retorna `fonte:<id>@<rev>`, resolvida
pelo Context Builder como `fonte_bruta`. Conteúdo repetido gera outro registro e
só é sinalizado em `possivelDuplicidade`. Nunca cria candidato ou conhecimento; candidato
gerado do trecho é conclusão do agente e permanece inferido. O filtro de tags da busca e
do Context Builder alcança fontes com todas as tags; demais filtros canônicos seguem
excluindo fontes. Importação Telegram/CLI e unicidade de origem não mudaram.

## Natureza persistida e confirmação única (#265, AD-59)

Conhecimento conserva natureza de origem imutável e natureza vigente, também
registrada em cada nova revisão JSON. Criação/correção exigem natureza explícita;
Desconhecida só é admitida para leitura de legado. Domain centraliza confirmação:
origem e revisão precisam ser DitoPeloUsuario ou FonteSelecionada de autoria humana.
Promoção repassa natureza; AppService/MCP/Telegram obedecem à mesma regra. Correção
humana sobre origem do agente não a torna confirmável; nova declaração humana pode
ser consolidada separadamente e ligada por DerivadoDe, sem alterar o original.

A migration 20261102220449 acrescenta natureza e natureza_de_origem; preenche apenas
origem comprovada por candidato registrado, deixando revisão vigente desconhecida
no legado. Não altera status/textos/timestamps nem reescreve histórico antigo;
revisões sem o campo são lidas como natureza não registrada. Os tipos são preservados
independentemente da autoria (#266); busca/rótulos por natureza estão na #267.

O contrato dos agentes e as descrições/respostas MCP distinguem autorização operacional
para registrar candidatos ou relacioná-los de confirmação epistêmica (#147). Não se oferece
confirmar/promover conclusões do agente nem se trata Inferido como pendência de confirmação.
Uma nova declaração literal do usuário gera outro conhecimento com proveniência própria;
não altera a autoria ou o estado do original. A regra aplica a AD-59 existente, sem
migration ou mudança nas invariantes de promoção. A validação permanece isolada e não
representa atualização do Worker ativo nem conclusão da #147.

## Tipo semântico e autoria (#266)

Captura e correções pelo MCP preservam o tipo semântico informado. O tipo opcional
nas correções mantém o valor atual quando omitido; reclassificações explícitas ficam
no histórico. Natureza de origem, natureza por revisão e estado epistêmico continuam
regendo confirmação conforme AD-59. Conclusões do agente permanecem inferidas.
O Telegram informa registro de conclusão, sem tratá-lo como confirmação de negócio.
`Inferencia` e os filtros existentes continuam compatíveis com registros legados;
não há migration ou reclassificação retroativa. Deduplicação considera natureza e tipo.
A busca e a apresentação por natureza são descritas abaixo (#267).

## Busca e apresentação por natureza (#267, AD-59)

Busca aceita natureza de origem opcional, antes de paginação e em conjunto com
filtros semânticos, escopo e sensibilidade. Respostas expõem natureza de origem,
natureza vigente, status e rótulo. Context Builder reaplica o filtro aos conhecimentos
vindos de relações e decisões do snapshot. Fontes brutas são excluídas quando esse
filtro está ativo; sem filtro preservam autoria registrada e identificação de fonte
não confirmada, sem natureza artificial. Snapshot permanece operacional.

Regra comum de leitura rotula conclusão/revisão do agente como não confirmada e
origem/revisão desconhecida como autoria não comprovada, independentemente do tipo.
Confirmados humanos mantêm identificação atual; legado confirmado desconhecido
conserva o status com aviso. Consulta natural, inspeção, exportação Markdown/JSON e
pacote de contexto usam esses rótulos. Histórico antigo sem natureza continua sem
natureza registrada, sem reescrita de dados. Campos JSON são aditivos, formato 1.
Não há migration, reindexação, mudança de ranking, estimador, orçamento ou busca
semântica; novos campos entram na contagem de tokens existente. Referências tipadas
do snapshot (#255) permanecem fora do escopo.

## Leitura de Issues/PRs e seleção de candidatas (#346, AD-80)

Primeiro incremento da integração GitHub da Epic #334, **sem ativação**
([guia](../development/integracao-de-codigo.md)):
- a porta neutra `IProvedorDeCodigo` é somente leitura e separada da de CI. Lê o repositório (ID e SHA da branch
  padrão), as Issues abertas por labels, uma Issue, o histórico de labels e um PR (head e base SHA);
- o adapter GitHub usa o transporte GET da AD-76, com paginação até o limite, repetição limitada, limite de taxa,
  timeouts e conferência de toda resposta contra a identidade pedida;
- a credencial é só uma GitHub App dedicada (`secret://host/DANTE_GITHUB_APP_*`). O token de instalação é pedido só
  de leitura e só do repositório consultado, e é conferido. Não há fallback para `gh` ou `GITHUB_TOKEN`. Claude e Codex
  nunca recebem a variável: ela é removida do ambiente dos agentes e recusada em bindings de repositório;
- a política da esteira fica em `~/.dante/esteira/<alias>.json`, fora de qualquer repositório Git, com hash SHA-256.
  Ela exige sempre `status:ready` e `esteira:autorizada`, bloqueia `type:epic` e lista os autorizadores humanos por ID;
- a seleção (`SelecaoDeCandidatasAppService`) relê cada Issue em ordem crescente e confere labels, exatamente uma
  `status:*`, dependências pela gramática fechada, autorização humana pelo histórico e dependências concluídas.
  Desde a #371 (AD-91), a última aplicação de cada label de autorização também tem de ser sem GitHub App delegada
  (`performed_via_github_app` nulo; App → `AutorizacaoDelegadaPorApp`, campo ausente →
  `ProvenienciaDaAutorizacaoIndeterminada`). A label só seleciona: a autorização humana verificável da execução é a
  aprovação do claim no gateway da AD-72.
  Qualquer falha encerra a seleção inteira, e só a `Concluida` tem próxima candidata, com identidade imutável
  (repositório, Issue, base SHA lida no GitHub, versão e hash da política);
- não faz claim, comentário, mudança de label nem inicia agente.

Testes: `ProvedorDeCodigoGitHubTests` (adapter e seleção ponta a ponta contra GitHub simulado, com payloads hostis,
paginação, 403/404/429/5xx, timeouts e credencial além de leitura), `IntegracaoDeCodigoTests` (gramática de
dependências, gates, contratos, bindings e composição) e `AgentProcessExecutorTests` (ambiente real dos agentes).

## Escrita no GitHub pelo gateway (#350, AD-82)

Segundo incremento da integração GitHub da Epic #334, **sem ativação**
([guia](../development/integracao-de-codigo.md#escrita-pelo-gateway-350)):
- quatro ações protegidas no catálogo da AD-72, todas `EfeitoExterno` e `Sempre`, sem autorização prévia:
  `github.reivindicar_issue`, `github.publicar_branch`, `github.abrir_pull_request` e `github.comentar_revisao`. O
  payload prende cada uma ao objeto (IDs do repositório, da Issue ou da PR) e aos fatos lidos (base SHA, política,
  commit, head); a migration `AcoesDoProvedorDeCodigo` (não aplicada no banco canônico) só atualiza a lista aceita pelo
  banco;
- `MutacoesDeCodigoAppService` monta os pedidos do dono e, na execução, remonta o payload com os fatos de agora: o claim
  reavalia a Issue pelos gates da seleção (`ReavaliarAsync`), a publicação reinspeciona a branch, a PR relê a branch
  remota e a revisão relê o head. Qualquer diferença cancela sem escrever;
- a porta de escrita `IMutacoesDeCodigo` é separada da de leitura e só aceita comandos tipados. O adapter GitHub confere
  a aprovação `EmExecucao` no ledger e o comando contra o payload **antes de qualquer rede**, exige a operação liberada
  na conexão (`Escrita`), pede um token dedicado com as permissões exatas da operação, só do repositório, e o revoga ao
  fim;
- escrita sem resposta é seguida de releitura, nunca repetida; o desfecho é o estado relido (aplicada, sem efeito ou
  `Incerto` com o estado observado). Idempotência pelo estado (labels, branch no commit, PR da branch) e pelo marcador da
  aprovação em comentário da própria App;
- o push é do host (`PublicacaoDeBranchesGit`): inspeção da base, histórico linear e contenção de caminhos (submódulo,
  link, `.git`, workflows e actions), repositório bare temporário com `alternates` (sem a configuração e os hooks do
  repositório de trabalho), ambiente do zero, só `https`, nunca `--force`, só branches `dante/…`, token por
  `GIT_CONFIG_*` do processo e nunca no argv.

Testes: `MutacoesDeCodigoGitHubTests` (adapter contra o GitHub simulado com estado e Git real com remoto local:
conferência antes da rede, permissões exatas, revogação, rotas fechadas, 401/403/404/409/422/429/5xx, resposta perdida
depois da escrita, CAS de SHA, contenção, concorrência do push, configuração e hooks do checkout, token fora do argv) e
`MutacoesDeCodigoPostgreSqlTests` (gateway real: pedido sem efeito, aprovação pelo hash, CAS concorrente, TOCTOU de base,
política, ID, labels e dependência, porta chamada por fora do gateway, comando adulterado, queda depois da escrita e as
quatro operações ponta a ponta).

## Mutações GitHub pelo dono no Telegram (#352, AD-83)

Terceiro incremento da integração GitHub da Epic #334, **sem ativação**
([guia](../development/integracao-de-codigo.md#pedido-e-execução-pelo-telegram-352)):
- `/github claim|publicar|pr|revisao|concluir <E…|J…> <@alias> …` (`TelegramGitHub`): gramática fechada, só o dono e só
  sob uma execução dele; o pedido lê os fatos e devolve o resumo com o hash curto, sem escrever no GitHub;
- o consumidor confiável (`ConsumidorDeAcoesAprovadas`) executa a aprovada pela ação gravada (entrega do artefato ou
  mutação de código), só logo depois da aprovação do hash pelo dono ou por `/acoes executar <id>` (aprovada e não
  executada, por exemplo depois de um reinício). Listagem, consulta, manutenção e comentários no GitHub nunca executam;
- execução única pelo CAS do gateway (`xmin`): cliques repetidos ou simultâneos executam uma vez; `EmExecucao` vira
  `Incerto` na partida com o estado relido; `/acoes estado <id>` mostra o desfecho gravado, inclusive `Incerto`;
- quinta ação protegida `github.encaminhar_para_revisao` (`status:in-progress → status:review`), presa à PR que o
  D.A.N.T.E. abriu para a Issue na mesma execução (abertura `Executada` no ledger) e ao head lido; mesma troca de status
  do claim (acrescenta antes de remover, releitura, comentário uma vez), token com `issues: write` e
  `pull_requests: read`. Migration `AcaoDeEncaminharParaRevisao` (só o check das ações), não aplicada no banco canônico.

Testes: `MutacoesDeCodigoPostgreSqlTests.Telegram` (PostgreSQL 17, GitHub simulado e Telegram falso: pedido sem efeito,
hash, aprovação e execução única, duplo clique, cliques simultâneos, reinício antes e durante a execução, outras
identidades, fatos e SHA alterados, 429, 401 de credencial recusada, 5xx com e sem efeito, rede no meio do claim,
comentário no GitHub, encaminhamento para revisão e head alterado) e `MutacoesDeCodigoGitHubTests` (encaminhamento no
adapter e conjunto fechado de comandos).

## Plano Sombra da esteira (#359, AD-85)

Primeiro ensaio integrado da Epic #334, **sem efeitos**, consultável pela CLI em modo local (#361) ou remoto (#362)
([guia](../development/integracao-de-codigo.md#plano-sombra-da-esteira-359)):
- `IPlanoDaEsteiraAppService.PlanejarAsync(alias, grupo?, issue?, shaBaseEsperado?)` compõe a seleção da AD-80, a
  resolução do grupo Roteiro (AD-69) com o confinamento do host (AD-79), a decisão da continuidade por cota na primeira
  fronteira (AD-84, leitura de cota compartilhada em `LeituraDeCotaDoAgente`), a identidade de CI (AD-77) e o catálogo
  das mutações (AD-72/82/83);
- devolve um plano determinístico: Issue com a identidade presa ao SHA base do GitHub, grupo e agentes com versões e
  hashes, implementador e revisor, etapas (claim → implementar → revisar → corrigir → revisar → gate humano →
  publicar → PR → CI manual no head → comentar revisão → encaminhar para revisão), os gates a–h, riscos e o
  `HashDaIdentidade`;
- situação `Bloqueado` ou `AguardandoAutorizacaoHumana`, nunca "executável"; CI, mutações, proteção do push e ativação
  ficam sempre `Pendente`; falta de App, política, banco, grupo, conexão ou cota dá `NaoConfigurado`/`Indeterminado`;
- a cota (o `codex app-server` na WebApi) só é lida quando (a) e (b) não bloqueiam (AD-92, #369): Issue inelegível
  deixa (c)(d) `Indeterminado` "cota não lida", sem processo; o revisor entrega o veredito pelo canal de revisão do
  executor, sem concessão de `Coordenacao` na versão;
- nada é gravado, pedido ou lançado: nem claim, label, comentário, push, PR, execução, worktree, processo de agente,
  token de escrita, workflow ou configuração.

Testes: `PlanoDaEsteiraPostgreSqlTests` (21 casos da #359 e, da #369, a ausência de tentativa de processo com o
leitor de cota real nos bloqueios de (a)/(b) e o controle positivo da Issue elegível: candidata válida, nenhuma Issue, labels/autorização ausentes,
dependência pendente, política inválida, App ausente, cota que falha, Claude e Codex saturados, sandbox sem
autorização, revisão indisponível, SHA base modificado, consulta repetida e reinício, composição sem banco; em todos,
nenhuma escrita no GitHub, banco idêntico e nenhum processo lançado).

## CLI do D.A.N.T.E. (#361, AD-86; modo remoto #362, AD-87)

Primeiro adaptador de interface fora do Telegram ([guia](../development/cli.md)); o Telegram segue inalterado:
- `src/Dante.Cli`, executável `dante` (.NET 10, Linux/macOS/Windows), referencia só Application e Infrastructure; sem
  Worker, Host, hosted service, polling, fila, sessão ou Telegram;
- `dante esteira plano --repo <alias> --grupo <nome> [--issue <n>] [--sha <sha>] [--json] [--modo local|remoto]` chama
  `IPlanoDaEsteiraAppService.PlanejarAsync` sem regra própria; `--help`, `--version`, parser fechado e credencial por
  argumento recusada sem eco do valor;
- stdout só com dados, stderr só com erros de texto fixo; códigos 0 (aguardando autorização humana), 1 (falha
  interna), 2 (uso inválido), 3 (bloqueado), 4 (configuração inválida), 5 (autenticação remota recusada), 6 (falha
  do transporte remoto), 130 (interrompido); JSON `dante.esteira.plano/v1` estável e em ASCII, hoje na Application
  (`PlanoDaEsteiraJson`) porque a CLI e o endpoint remoto o produzem; texto e JSON sanitizados;
- modo local: a mesma composição dos hosts com `appsettings.json` ao lado do executável e variáveis de ambiente; o
  confinamento de escrita vem da mesma `ComposicaoDoSandboxDeSo` do Worker. Fail-closed sem banco, App, política ou
  grupo, sem rede;
- modo remoto (#362): `--modo remoto` ou `DANTE_MODO=remoto`, sem fallback para o local; `DANTE_REMOTO_URL` só
  `https://` (ou `http://` em loopback); token do cliente gerado no cliente por `dante remoto credencial gerar`,
  guardado no Gerenciador de Credenciais do Windows ou em `~/.config/dante/token-remoto` (600), com só o hash no host;
  resposta lida estritamente no v1 e sanitizada de novo;
- endpoint `GET /api/cli/v1/esteira/plano` na WebApi, **desabilitado por padrão** (`CliRemota:Habilitada`): token
  por hash com revogação relida a cada requisição, permissão e repositórios por cliente, HTTPS ou loopback, gramática
  fechada, limite de taxa, ProblemDetails sem detalhe e auditoria sem segredo. Configuração inválida impede a partida;
- endurecimento antes do primeiro uso (#365, AD-88): toda requisição a `/api/cli` reserva uma tentativa da origem da
  conexão (IPv4, IPv6 por /64; nunca `X-Forwarded-*`) antes do TLS e do token, e só autenticar devolve; esgotadas
  (`CliRemota:TentativasNaoAutenticadasPorMinuto`, padrão 10), 429 com `Retry-After` para qualquer credencial e um
  aviso de auditoria por janela. Cofre em arquivo recusa link simbólico e diretório gravável por outros (sem sticky);
  blob malformado do Gerenciador de Credenciais não vira "ausente" nem é sobrescrito. Smoke do cliente em
  `deploy/cli-remota/smoke-cliente.{sh,ps1}` e [checklist de ativação](../development/cli-remota-ativacao.md).

Testes: `CliDoDanteTests`, `CliRemotaTests` (endpoint e CLI remota em memória: desabilitado, autenticação, revogação,
autorização, TLS, gramática, limite, erros, configuração, mesmo JSON do local, códigos 5 e 6, sem fallback,
sanitização, cofre; e, na #365, limite antes de autenticar com concorrência e revogação concorrente, TLS real em
Kestrel de loopback com certificado autoassinado, cofre com link e diretório alheio e blob do Windows) e `PlanoDaEsteiraPostgreSqlTests.Cli` (PostgreSQL 17 e GitHub simulado pelas fontes local e
remota; nenhuma escrita no GitHub, banco idêntico e nenhum processo).

## Ambiente dos agentes (#348, AD-81)

Nenhuma credencial do Worker chega a Claude ou Codex, em nenhum modo:
- todo lançamento (one-shot, sessão interativa, compatibilidade ou scope estrito; General ou Repository Mode, com ou
  sem bindings) monta o ambiente do zero pela `PoliticaDeAmbienteDosAgentes`: só a allowlist do host (localização,
  temporários, diretórios de login das CLIs, certificados, proxies sem credencial) e os bindings permitidos;
- `ANTHROPIC_API_KEY` só vai ao Claude e `OPENAI_API_KEY` só ao Codex, e só se existirem no host;
- reservadas ao Worker: famílias de credencial `DANTE_*` (GitHub App, CI, Brain, Google, coordenação), seções de
  configuração do Worker (`Telegram__`, `IntegracaoDeCi__`, `ConnectionStrings__Dante`…), `GITHUB_*`, `GH_*`,
  `TELEGRAM_*`, `PG*` e toda variável referenciada como `secret://host/NOME` (a credencial de CI de nome livre);
- o cadastro recusa binding/literal reservado; no lançamento, nome reservado é descartado e valor que carrega uma
  credencial reservada recusa a sessão, também no sandbox de SO;
- compatibilidade: em Repository Mode sem bindings, variáveis do host fora da allowlist deixaram de chegar ao agente
  (inclusive `SSH_AUTH_SOCK`); o que um projeto precisar entra por `/repo env set|bind`.

Testes: `AmbienteDosAgentesTests` (filhos reais com canários de CI, GitHub App, GitHub, Telegram, banco, Brain,
Google, coordenação, AWS/NPM e agentes SSH/D-Bus; scope estrito e sandbox real como testes opt-in), `AgentProcessExecutorTests`
e `InteractiveAgentProcessTests`.

## Supervisão local pela CLI (#369, AD-94)

O Worker Linux pode compor a supervisão por socket Unix local (#369, AD-94), opt-in
e acessível à conta dedicada autorizada. A CLI consulta o plano, prepara e libera
o roteiro após claim executado, acompanha a revisão, decide o artefato, solicita,
aprova e executa ações individuais no gateway e confere o CI no head informado.
O piloto #385 depende de revisão, credenciais dedicadas e autorização da janela.

### Revisão sem veredito (#369, AD-95)

A revisão confinada usa o modo padrão do Codex, com o mesmo sandbox. Uma revisão que termina sem veredito grava o evento
`RevisaoSemVeredito`, só com hash, causa e contagens. O dono pode refazer apenas essa revisão com
`dante supervisionar revisao-refazer <E…> <hash-completo>`, no máximo duas vezes por execução, sobre o conteúdo com esse
hash. As demais falhas continuam terminais. Sem migration.

### Contas compartilhadas e paralelismo (#369, AD-96)

Com a orquestração ligada, cada passo de roteiro ocupa uma vaga da conta do provider (`Orquestracao:Contas`, padrão 1 por conta)
e só começa com cota conhecida abaixo do limiar. Sem vaga, cota ou credencial, o passo volta à fila sem contar tentativa. A
revisão Codex que esbarra no limite recomeça quando a conta volta. Um grupo pode ter só o Claude como implementador, com pausa e
retomada pela continuidade. Várias escritas simultâneas exigem `ParalelismoAutorizado` e contenção estrita. Nada foi ativado no
homelab. Evidência viva em 17/12/2026, Claude Code 2.1.351 com assinatura Max: escrita só na worktree sob o sandbox de SO e leitura
de cota real.

Credencial curta do Claude (AD-141): antes de despachar uma escrita cujo access token não cobre o prazo da sessão mais a margem, o
Worker renova o login no host com `claude auth login` e o refresh token só no ambiente desse processo, uma troca por conta de cada
vez e só sem escrita ativa da conta, porque a troca revoga o access token que as sessões em andamento usam. Enquanto não renova, o passo espera, e a esteira e o `dante tui` mostram "Aguardando renovação de
credencial". Uma renovação que falha só é tentada de novo depois de 15 min.

### Autorização prévia por projeto (#369, AD-97)

O dono pode confirmar, por hash, uma autorização com repositório, política, grupos, ações, número de Issues, paralelismo e prazo
(`dante supervisionar autorizacao-*`). Dentro dela, o gateway da AD-72 aprova em nome dele; fora dela, o pedido continua pendente. O
merge não é autorizável. A worktree e a publicação partem do commit congelado pelo claim, buscado pelo host quando falta no
checkout. A política da esteira aceita `prioridades`. Migration `AutorizacoesPrevias` não aplicada em banco real.

### Build e testes do artefato (#369, AD-98)

Com `<alias>.validacao.json` no diretório das políticas, o host compila e testa cada artefato em sandbox sem rede ao fim da escrita.
A falha volta ao implementador, até duas vezes, antes da revisão; o revisor recebe o resultado. `deploy/esteira/preparar-base.sh`
congela pacotes NuGet e PostgreSQL 17 e gera a validação de um projeto .NET. Nada foi ativado no homelab.

### Execução contínua (#369, AD-99)

Com `Orquestracao:Esteira:Habilitada=true` e uma autorização prévia confirmada, o Worker escolhe Issues elegíveis por prioridade e as
conduz em paralelo até a PR com CI aprovado e `status:review`. O que só uma pessoa resolve para a Issue, com o motivo. `dante
supervisionar esteira` mostra projetos, contas e Issues. Desligada por padrão e não ativada no homelab. O merge é do dono. Um CI vermelho
depois da PR não é corrigido sozinho.

Recuperação (#450, AD-142): com `Orquestracao:Esteira:{RodadasAdicionais, RetomadasDeEscrita}`, a esteira continua na mesma worktree uma
execução bloqueada no limite de rodadas ou uma escrita encerrada antes do fim, com limite por execução. Ausentes, nada é recuperado.
Publicação que ficou incerta é conferida no provedor e segue se a branch está no commit aprovado, e Issue encerrada por fim de sessão
volta ao andamento quando há vaga (#454, AD-144).

Estouro de memória numa sessão mata só o processo que estourou: o agente vê o código 137 e corrige na mesma sessão (#487, AD-156).

### Painel de terminal (#369, AD-100)

`dante tui` mostra e gerencia projetos, grupos, agentes, execuções e aprovações do Worker local, pelos comandos da supervisão. Só no host
Linux do Worker e pela conta dedicada.
