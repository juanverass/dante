# D.A.N.T.E.

**Distributed Agent Network for Task Execution**

D.A.N.T.E. é um orquestrador local em .NET 10 que permite controlar **Claude Code** e **Codex CLI** pelo Telegram.

A proposta é simples: o Telegram funciona como interface remota, enquanto os agentes continuam executando localmente na sua máquina, usando as CLIs já instaladas e autenticadas.

```text
Telegram
   ↓
D.A.N.T.E.
   ↓
Command / Context Router
   ↓
General Workspace ou Repository Registry
   ↓
Claude Code / Codex CLI
   ↓
resultado
   ↓
Telegram
```

## Instalar pela primeira vez

Siga o [guia de instalação local](docs/setup/LOCAL_INSTALLATION.md): dependências, login nas CLIs,
bot e User ID do Telegram, primeiro pedido, ffmpeg/whisper/modelo/fontes e ambiente do serviço.

## Documentação para mantenedores

Se você vai **manter, depurar ou evoluir** o D.A.N.T.E., consulte o [Guia de manutenção](docs/maintainer/README.md).

Ele documenta:

- a arquitetura utilizada e seus limites;
- os módulos `Agents`, `Jobs`, `Repositories`, `Sessions`, `Settings` e `Telegram`;
- os fluxos session-first e one-shot de ponta a ponta;
- Claude stream-json e Codex app-server;
- estado, concorrência, approvals, streaming, formatação e redaction;
- configuração local, operação, troubleshooting e testes;
- glossário e roteiro recomendado de estudo.

A documentação formal das decisões continua em [ARCHITECTURE_DECISIONS](docs/context/ARCHITECTURE_DECISIONS.md).

---

## Estado atual

Converse com o agente como no terminal: uma mensagem comum abre uma **sessão interativa** do
agente padrão e as mensagens seguintes continuam a mesma conversa, com a resposta chegando
enquanto o agente trabalha.

```text
Explique a autenticação deste projeto.
Agora mostre onde o token é validado.
```

Aprovações, perguntas do agente, interrupção e encerramento também são feitos pelo Telegram.
Pedidos de aprovação oferecem botões **Aprovar uma vez**, **Aprovar na sessão** (quando
suportado pelo agente) e **Negar**. Após uma decisão ou os cinco minutos de expiração,
a mensagem mostra o resultado e os botões são removidos. Apenas o dono da sessão pode
responder; cliques duplicados ou tardios são recusados. Os comandos `/approve`,
`/approve-session` e `/deny` continuam disponíveis como fallback e atualizam a mesma
mensagem. As instruções textuais só aparecem no pedido quando o transporte não suporta
botões inline. Sessões com segredos vinculados seguem essa regra com os detalhes omitidos.
Perguntas do agente oferecem botões quando há uma única pergunta com até dez opções curtas.
Para texto livre ou outra orientação, use o **Reply** nativo à mensagem da pergunta, sem copiar
IDs. Se houver várias perguntas no pedido, responda na ordem, separando as respostas por `|`;
por exemplo, `primeira resposta | segunda resposta`. Opções numerosas ou longas aparecem
em texto para resposta por Reply. `/input` continua aceito como fallback e suas instruções
aparecem nos transportes sem suporte a input interativo. Mensagens comuns sem Reply continuam
na conversa; o bot não adivinha a qual pergunta responder. A pergunta é atualizada após resposta,
expiração, interrupção ou fechamento, quando o Telegram permite. Detalhes e opções de pedidos
com segredos vinculados são omitidos, mantendo a resposta por Reply.
`/claude` e `/codex` continuam disponíveis como execução avulsa (one-shot).

Respostas técnicas com blocos Markdown cercados por três ou mais crases (ou `~~~`)
chegam como blocos de código nativos do Telegram. A linguagem é preservada quando
informada (`csharp`, `python`, `bash`, `diff` e outras); texto antes/depois permanece
fora do bloco. Comandos multiline e comandos extensos aparecem após **→ Executando
comando**, em bloco `bash`; comandos curtos continuam compactos. Caminhos do workspace
aparecem relativos, como antes.

Blocos longos são divididos em mensagens válidas, com tags fechadas e espaço para o
prefixo de sessão em background. O conteúdo do agente é escapado antes de gerar HTML,
e segredos são redigidos antes da formatação. Se o Telegram recusar o markup, aquela
parte é enviada em texto simples e a entrega continua. Retry e `/resend` preservam as
partes pendentes e nunca reexecutam o agente.

O contexto de cada conversa ou execução segue um de dois modos.

### General Mode

Use o agente para perguntas, pesquisas, exemplos de código e outras tarefas que não precisam de um projeto específico.

```text
/claude explique a diferença entre JWT e cookie de sessão

/codex escreva um exemplo simples de Strategy Pattern em C#
```

Essas execuções usam um workspace neutro do D.A.N.T.E. e não entram automaticamente em nenhum repositório cadastrado.

### Repository Mode

Use um alias iniciado por `@` para executar o agente dentro de um repositório específico.

```text
/claude @fitness_backend analise a autenticação atual

/codex @dante revise a implementação do JobRegistry
```

O D.A.N.T.E. resolve o alias de forma determinística e inicia o agente diretamente no diretório cadastrado.

---

## Requisitos

- .NET 10 SDK
- Git
- Telegram
- Codex CLI e/ou Claude Code CLI disponíveis no `PATH`
- pelo menos uma das CLIs autenticada localmente para usar o respectivo agente
- opcional, para áudio e vídeo: `ffmpeg` e `whisper.cpp` no `PATH` e um modelo do whisper (ver
  [Áudio e vídeo](#áudio-e-vídeo))

O D.A.N.T.E. **não exige uma API key da OpenAI ou Anthropic**.

Você pode utilizar a autenticação já existente da CLI, inclusive quando ela estiver associada à sua conta/assinatura. Se `OPENAI_API_KEY` ou `ANTHROPIC_API_KEY` existirem no ambiente, o D.A.N.T.E. preserva cada uma só para a CLI do respectivo provedor (`ANTHROPIC_API_KEY` para o Claude, `OPENAI_API_KEY` para o Codex), mas elas são opcionais.

Os agentes nunca herdam o ambiente inteiro do Worker, em nenhum modo (AD-81): recebem só localização, temporários, os
diretórios de configuração das CLIs (`HOME`, `XDG_*`, `CODEX_HOME`, `CLAUDE_CONFIG_DIR`), certificados, proxies sem
credencial e as variáveis do repositório. Credenciais do Worker (Telegram, banco, CI, GitHub App, `GITHUB_TOKEN`,
`GH_TOKEN` e toda variável referenciada como `secret://host/NOME`) nunca chegam a eles.

Antes de iniciar o Worker, confirme que as CLIs funcionam diretamente no mesmo usuário/ambiente em que o D.A.N.T.E. será executado.

---

## Configuração do Telegram

Crie um bot usando o **[@BotFather](https://t.me/BotFather)** (`/newbot`), abra a conversa com o novo bot
e clique em **Iniciar**. Configure o token no ambiente. Para obter seu User ID sem usar um bot de terceiros,
siga a [consulta de getUpdates no guia de instalação](docs/setup/LOCAL_INSTALLATION.md#3-baixar-o-projeto-e-configurar-o-telegram),
antes de iniciar o Worker.

### Bash / WSL

```bash
export Telegram__BotToken="<token>"
export Telegram__AllowedUserIds="123456789"
```

Para mais de um usuário:

```bash
export Telegram__AllowedUserIds="123456789,987654321"
```

### PowerShell

```powershell
$env:Telegram__BotToken = "<token>"
$env:Telegram__AllowedUserIds = "123456789"
```

A autorização utiliza `message.from.id`, e não username ou ID do chat.

Se `Telegram__AllowedUserIds` estiver ausente ou possuir uma entrada inválida, os comandos ficam bloqueados.

O Telegram usa **long polling**. Não é necessário webhook, domínio público ou porta exposta.

---

## Executando o projeto

Com as CLIs instaladas/autenticadas e o Telegram configurado no mesmo terminal:

```bash
git clone https://github.com/juanverass/dante.git
cd dante
```

Depois execute:

```bash
dotnet build Dante.sln
dotnet test Dante.sln
dotnet run --project src/Dante.Worker
```

O Worker permanece em execução até receber um sinal de encerramento, como `Ctrl+C`.

### CLI `dante`

A CLI nativa (Bash, zsh e PowerShell) consulta o D.A.N.T.E. pelo terminal, sem Telegram. Nesta etapa tem um comando,
somente leitura: o plano Sombra da esteira de uma Issue.

```bash
dotnet run --project src/Dante.Cli -- --help
dotnet run --project src/Dante.Cli -- esteira plano --repo dante --grupo engenharia --issue 359
dotnet run --project src/Dante.Cli -- esteira plano --repo dante --grupo engenharia --issue 359 --json
```

Roda no próprio host, com a configuração de quem executa (variáveis de ambiente do serviço); credenciais nunca entram
por argumento. O modo remoto (`--modo remoto`, para usar a CLI no Windows/PowerShell contra o host) fala com um
endpoint autenticado da WebApi que vem **desabilitado** (#362, AD-87). Publicação, códigos de saída, formato JSON,
modo remoto e exemplos em PowerShell:
[CLI do D.A.N.T.E.](docs/development/cli.md).

---

## Primeiro teste

Com o Worker rodando:

```text
/ping
```

Resposta esperada:

```text
pong
```

Se instalou só Codex, envie `/agent set codex` antes de uma mensagem comum (o padrão é Claude).
Envie `/use general` e `Responda apenas: funcionando`. `/ping` valida o Telegram; a resposta ao
pedido valida também a CLI e o login.

---

## Executando como serviço

No WSL com systemd, o D.A.N.T.E. pode rodar como serviço do seu usuário, sem terminal aberto: o systemd
inicia o Worker quando a distro sobe e o reinicia após falha inesperada; uma tarefa do Windows sobe a distro
no logon e a mantém ativa.

```text
logon no Windows → tarefa "DANTE WSL" abre a distro (sem janela)
                 → systemd do usuário (linger) → dante.service → Telegram
```

Pré-requisitos: `systemd=true` na seção `[boot]` de `/etc/wsl.conf`, .NET SDK e as CLIs autenticadas no
mesmo usuário Linux. O serviço roda como esse usuário, sem root, e usa as mesmas credenciais locais das CLIs
(`~/.claude`, `~/.codex`). Para habilitar systemd e reiniciar a distro, veja o
[passo a passo](docs/setup/LOCAL_INSTALLATION.md#6-rodar-sem-terminal-aberto).

### Instalar

No WSL, a partir do repositório:

```bash
deploy/dante-service.sh install
```

O serviço lê `~/.config/dante/dante.env`. Na primeira instalação, o comando cria esse arquivo convertendo o
`~/.config/dante/env` do setup manual, se existir, ou copiando [`deploy/dante.env.example`](deploy/dante.env.example).
Depois publica o Worker em `~/.local/share/dante/app`, instala `~/.config/systemd/user/dante.service` e ativa o
linger do usuário. O serviço só é habilitado e iniciado quando `Telegram__BotToken` está preenchido; senão,
preencha e rode `install` de novo:

```bash
nano ~/.config/dante/dante.env      # Telegram__BotToken, Telegram__AllowedUserIds, ...
deploy/dante-service.sh install
```

O template versionado mantém o ambiente padrão em `dante.env`. Arquivos adicionais de ambiente
podem ser definidos por drop-ins locais em `~/.config/systemd/user/dante.service.d/`, como no
[exemplo do Brain](deploy/systemd/examples/brain-runtime.conf.example). O exemplo não é instalado
nem ativado automaticamente. Não coloque credenciais no drop-in; mantenha-as em arquivo protegido
(permissão 600). Sem `EnvironmentFile=` vazio, as entradas são acumuladas; valores dos arquivos
posteriores prevalecem. Não use esse exemplo para habilitar embeddings.

O instalador preserva os drop-ins e os arquivos de ambiente existentes. Antes de copiar o template,
compara a sequência completa de `EnvironmentFile` da unidade instalada com a do template, normalizando
whitespace. Resets, quoting, escapes, continuações e outros formatos fora do subconjunto interpretado
com segurança são recusados para revisão manual; não são tratados como ausência de personalização.
Uma sequência diferente também é recusada antes de alterar arquivos ou publicar o Worker. A migração de personalizações legadas exige revisão
do diff e autorização operacional específica. Editar o template local não é necessário para novas
personalizações. Testes de contrato verificam as garantias obrigatórias do template; testes separados
exercitam composição, instalação, atualização e preservação em diretórios temporários com serviços simulados.
Quando `systemd-analyze` está disponível, testes adicionais usam `verify --user --generators=no --man=no`
sobre unit e drop-in descartáveis, com diretório de runtime e endereço de bus isolados. Um drop-in inválido
é rejeitado para comprovar que foi lido pelo parser. Isso não carrega unidades no gerenciador ativo,
não inicia serviços e não executa `daemon-reload`. Sem a ferramenta, o skip explica a limitação e o teste
estático permanece. A consulta de propriedades efetivas por `systemctl show` em outro gerenciador
não é exercitada por esses testes offline.
Sintaxe: [systemd.syntax](https://www.freedesktop.org/software/systemd/man/latest/systemd.syntax.html);
validação: [systemd-analyze](https://www.freedesktop.org/software/systemd/man/latest/systemd-analyze.html).

O systemd não usa shell: o `dante.env` aceita só `CHAVE=valor` literal, sem `$VAR`, `~`, `` `comando` ``, barra
invertida ou comentário na mesma linha (`export` é removido na conversão). Um arquivo com outra coisa é recusado,
indicando apenas o número da linha, antes de qualquer instalação — por exemplo,
`export DANTE_GENERAL_WORKSPACE="$HOME/general"` precisa virar `DANTE_GENERAL_WORKSPACE=/home/<usuario>/general`.
Valide um arquivo com `bash deploy/dante-env.sh check ~/.config/dante/dante.env`.

O serviço não lê `~/.bashrc` nem NVM. Se uma CLI, Node ou uma ferramenta estiver fora do PATH padrão,
defina um `PATH` literal completo no `dante.env`; instalações por usuário do SDK podem precisar de
`DOTNET_ROOT`. O guia mostra [exemplos e verificações](docs/setup/LOCAL_INSTALLATION.md#6-rodar-sem-terminal-aberto).
`DANTE_WHISPER_MODEL` também deve estar nesse arquivo se o modelo não estiver no caminho padrão.

O `dante.env` guarda segredos: fica fora do repositório, com permissão `600`, e também recebe
`DANTE_GENERAL_WORKSPACE` e as variáveis do host usadas por `/repo env bind`. Se o linger não puder ser ativado
sem privilégio, rode uma vez `sudo loginctl enable-linger $USER`.

Depois, no **PowerShell do Windows** (sem administrador), registre a inicialização da distro no logon. Use o
nome mostrado por `wsl -l -v`:

```powershell
powershell -ExecutionPolicy Bypass -File deploy\windows\Register-DanteAutostart.ps1 -Distro Ubuntu
```

Pare qualquer Worker iniciado manualmente antes de iniciar o serviço: duas instâncias com o mesmo token
disputam o long polling.

### Operar

| Ação | Comando (WSL) |
| --- | --- |
| iniciar | `deploy/dante-service.sh start` ou `systemctl --user start dante` |
| parar | `deploy/dante-service.sh stop` ou `systemctl --user stop dante` |
| reiniciar | `deploy/dante-service.sh restart` ou `systemctl --user restart dante` |
| status | `deploy/dante-service.sh status` ou `systemctl --user status dante` |
| logs ao vivo | `deploy/dante-service.sh logs` ou `journalctl --user -u dante -f` |
| logs do boot atual | `journalctl --user -u dante -b` |
| atualizar após `git pull` | `deploy/dante-service.sh install` (republica e reinicia) |
| desabilitar | `systemctl --user disable --now dante` |
| remover | `deploy/dante-service.sh uninstall` |

`stop` envia `SIGTERM` ao Worker, que encerra jobs e sessões antes de sair. Uma falha inesperada é reiniciada
em 10 s; após 5 falhas em 5 minutos o serviço fica parado até um `start` manual. Os logs ficam no journald do
usuário, uma linha por evento, com prioridade.

Para remover a inicialização no Windows:

```powershell
powershell -ExecutionPolicy Bypass -File deploy\windows\Register-DanteAutostart.ps1 -Unregister
```

### Validar

Reinicie o Windows, faça logon e envie `/ping` pelo Telegram. Sem resposta, confira
`wsl -l -v` (distro `Running`), `systemctl --user status dante` e `journalctl --user -u dante -b`.

---

# Uso

## Consultas gerais

Sem `@alias`, o comando utiliza o **General Mode**.

```text
/claude qual a diferença entre RabbitMQ e Kafka?
```

```text
/codex mostre uma implementação simples de Result Pattern em C#
```

O workspace padrão é:

```text
~/.dante/workspaces/general
```

Você pode substituí-lo:

```bash
export DANTE_GENERAL_WORKSPACE="/caminho/absoluto/general"
```

O workspace geral não pode conter um repositório cadastrado nem ficar dentro dele. O D.A.N.T.E. bloqueia esse tipo de sobreposição para evitar que uma consulta geral modifique projetos reais.

No General Mode:

- nenhum repositório é escolhido por inferência;
- variáveis específicas de projetos não são carregadas;
- Codex executa com sandbox de workspace;
- Claude executa em perfil restrito de ferramentas de arquivo.

---

## Cadastrando repositórios

Os repositórios conhecidos pelo D.A.N.T.E. ficam em:

```text
~/.dante/repositories.json
```

### Adicionar

```text
/repo add @dante /mnt/c/Repos/dante juanverass/dante
```

Outro exemplo:

```text
/repo add @fitness_backend /mnt/c/Repos/fitnessapp_backend juanverass/fitnessapp_backend
```

O terceiro argumento, `owner/repo`, é opcional.

Para paths contendo espaços, utilize aspas:

```text
/repo add @meu_projeto "/mnt/c/Meus Projetos/app" usuario/repositorio
```

O D.A.N.T.E. valida:

- formato do alias;
- path absoluto;
- existência do diretório;
- se o diretório é a raiz de um repositório Git;
- compatibilidade do `origin` com `owner/repo`, quando informado.

Aliases são case-insensitive.

### Listar

```text
/repos
```

Exemplo:

```text
@dante: /mnt/c/Repos/dante (juanverass/dante)
@fitness_backend: /mnt/c/Repos/fitnessapp_backend (juanverass/fitnessapp_backend)
```

### Consultar

```text
/repo show @fitness_backend
```

### Remover

```text
/repo remove @fitness_backend
```

---

## Executando dentro de um repositório

Depois do cadastro:

```text
/claude @fitness_backend analise as entidades atuais do domínio
```

```text
/codex @dante implemente a próxima tarefa
```

O primeiro argumento após `/claude` ou `/codex` é tratado como alias somente quando começa com `@`.

Por exemplo:

```text
/codex explique o uso de @Transactional
```

continua sendo uma consulta geral, pois `@Transactional` não é o primeiro argumento.

Quando um alias é usado:

1. o D.A.N.T.E. resolve o cadastro;
2. fixa o working directory;
3. remove o `@alias` do prompt;
4. carrega o ambiente daquele repositório;
5. cria o job;
6. inicia a CLI no diretório resolvido.

O agente não é responsável por procurar o projeto no disco.

---

## Repositórios vinculados (front + back)

Quando uma feature atravessa dois repositórios cadastrados, como frontend e backend, vincule-os explicitamente:

```text
/repo link @fitness_front @fitness_backend
```

Daí em diante, toda execução em `@fitness_front` (por `@alias`, `/use`, conversa, `/session start`, `/claude` ou
`/codex`) também dá ao agente leitura e escrita no checkout de `@fitness_backend`, na mesma tarefa:

```text
/use @fitness_front
crie o endpoint de metas no backend e a tela que o consome no front
```

```text
/repo links @fitness_front
/repo unlink @fitness_front @fitness_backend
```

Regras:

- o vínculo é direcional e direto: `@fitness_backend` não ganha acesso ao front, e os vínculos do vinculado não são
  seguidos;
- o repositório principal continua sendo o diretório de trabalho e o único cujas variáveis e segredos
  (`/repo env`) entram na execução;
- vinculado removido do catálogo ou com diretório inexistente bloqueia a execução, com instrução para corrigir; nunca
  há troca silenciosa de contexto nem execução com menos repositórios;
- `/repo remove` remove junto os vínculos que apontavam para o repositório;
- jobs e sessões guardam os vinculados com que começaram; um `link`/`unlink` vale para os novos. Para revogar o
  acesso de quem já está rodando, encerre a sessão (`/session close`) ou cancele o job (`/cancel`): a resposta do
  `unlink`/`remove` lista quem ainda tem acesso;
- dois aliases que levam ao mesmo diretório ou a diretórios aninhados (inclusive por link simbólico ou por
  maiúsculas diferentes no `/mnt/c`) não podem ser vinculados;
- `/status` e as confirmações mostram o contexto completo, por exemplo `@fitness_front + @fitness_backend`;
- General Mode nunca recebe repositórios vinculados.

Ao fim de cada job, e em `/status` para sessões abertas, o D.A.N.T.E. mostra o estado de cada repositório: branch,
arquivos alterados sem commit e commits ainda não enviados (ou branch sem upstream). Assim uma entrega parcial, como
o back enviado e o front ainda sem commit, fica visível sem depender do relato do agente.

O D.A.N.T.E. não executa `git` de escrita nem `gh`: o agente recebe a lista dos checkouts e um contrato de entrega por
repositório. Ao versionar, ele usa uma branch e um PR próprios em cada repositório alterado, com referência cruzada
entre os PRs, não abre PR em repositório sem alterações, não faz merge e informa por repositório o que ficou pendente
quando uma etapa falha.

---

# Variáveis de ambiente por repositório

Cada repositório pode possuir seu próprio perfil de ambiente.

## Valor literal

Use apenas para valores não sensíveis:

```text
/repo env set @fitness_backend ASPNETCORE_ENVIRONMENT Development
```

Outro exemplo:

```text
/repo env set @fitness_backend API_BASE_URL https://localhost:5001
```

Não utilize `env set` para senhas, tokens, connection strings com credenciais ou outros segredos.

## Referência a uma variável do host

Para valores sensíveis, configure primeiro a variável no sistema operacional:

```bash
export FITNESS_DATABASE_PASSWORD="<valor>"
```

Depois faça apenas o vínculo:

```text
/repo env bind @fitness_backend DATABASE_PASSWORD FITNESS_DATABASE_PASSWORD
```

O valor real não é gravado no catálogo do D.A.N.T.E.

Ele é resolvido somente quando o job inicia.

Se a variável do host não existir, o agente não é iniciado.

## Listar configuração

```text
/repo env list @fitness_backend
```

Exemplo:

```text
ASPNETCORE_ENVIRONMENT (literal)
DATABASE_PASSWORD (host: FITNESS_DATABASE_PASSWORD)
```

Os valores não são exibidos.

## Remover

```text
/repo env remove @fitness_backend DATABASE_PASSWORD
```

Jobs que utilizam bindings sensíveis não retornam a saída do agente pelo Telegram, reduzindo o risco de um segredo aparecer acidentalmente na resposta.

## O que o agente recebe e o que é reservado

Fora as variáveis cadastradas aqui, o agente só recebe do host a allowlist da AD-81 (localização, temporários,
diretórios de login das CLIs, certificados e proxies sem credencial). Uma variável do host que um projeto precise —
inclusive `SSH_AUTH_SOCK` para `git push` por SSH — tem de ser cadastrada com `env set` ou `env bind`.

Nomes reservados ao Worker são recusados em `env set` e `env bind`, como nome no agente ou como variável do host:
`DANTE_GITHUB_APP*`, `DANTE_CI_*`, `DANTE_BRAIN*`, `DANTE_GOOGLE*`, `DANTE_COORDENACAO*`, `Telegram__*`,
`TELEGRAM_*`, `ConnectionStrings__Dante`, `IntegracaoDeCi__*`, `IntegracaoDeCodigo__*`, `GITHUB_*`, `GH_*`, `PG*`
e toda variável que a configuração do host referencia como `secret://host/NOME`. Se um valor cadastrado contiver a
credencial reservada de outra variável do host, o agente não é iniciado.

---

# Agente padrão

O agente padrão fica salvo em `~/.dante/settings.json` e sobrevive a reinícios. Sem
configuração, é **Claude**.

Consultar:

```text
/agent
```

```text
Agente padrão: Claude
```

Alterar (aceita `claude` ou `codex`, sem diferenciar maiúsculas):

```text
/agent set codex
```

```text
Agente padrão alterado para Codex.
```

`/agent` não inicia job. `/claude` e `/codex` valem somente para a execução em que são
usados e não alteram o agente padrão.

Com uma sessão ativa, `/agent` e `/use` mostram também para onde vão as mensagens comuns,
porque a sessão mantém o agente e o contexto com que começou:

```text
Agente padrão: Codex
Mensagens comuns vão para a sessão ativa S000001 (Claude, General) até /session close.
```

O agente padrão vale para conversas e execuções novas. Uma sessão já aberta mantém o seu
agente, e a resposta avisa:

```text
Agente padrão alterado para Codex.
A sessão ativa S000001 (Claude, General) continua; envie /session start para conversar com Codex.
```

## Conversa (mensagens sem slash command)

Mensagens de texto que não começam com `/` são uma conversa com o agente padrão:

```text
Explique o padrão Strategy.
```

```text
E o padrão State?
```

Sem sessão ativa, a primeira mensagem abre uma sessão interativa do agente padrão no
contexto atual (repositório ativo ou General Mode), com o modo escolhido em `/mode`,
e vira o primeiro turno. As mensagens seguintes são novos turnos da mesma sessão, no mesmo
processo do agente, que mantém o contexto da conversa. Não é preciso `/session start`.
A abertura implícita não envia aviso adicional; o modo pode ser consultado em `/mode` e
`/status`, e é informado ao iniciar uma sessão explicitamente com `/session start`.

Em seguida, a resposta mostra essencialmente o texto do agente, com linhas curtas de progresso
(`→ dotnet test`, arquivos alterados, falha de ferramenta) e o indicador "digitando…"
enquanto o agente trabalha. A conversa não mostra `Job ID`, nem avisos de início e fim de
turno: IDs de sessão, turno e entrega ficam em `/status`, `/session list` e nos comandos
explícitos. Só pedidos que exigem ação — aprovação ou pergunta do agente — mostram IDs,
porque os comandos de resposta precisam deles. Uma mensagem enviada enquanto o agente ainda
responde entra na fila e é confirmada com um curto `Recebido`.

Um `@alias` no início da primeira mensagem abre a sessão naquele repositório, sem alterar o
repositório ativo:

```text
@dante revise o README
```

Com uma sessão ativa, a mensagem vai para ela como está: agente e contexto da sessão não
mudam.

A conversa continua até ser encerrada (`/session close`) ou trocada (`/session start`,
`/session select`). Depois de `/session close` ou `/session select none`, a próxima
mensagem abre uma sessão nova. Se a sessão falhar — por exemplo, o processo do agente
encerrar —, o D.A.N.T.E. avisa e recusa as mensagens seguintes até você iniciar outra com
`/session start`, em vez de abrir silenciosamente uma conversa nova sem o contexto anterior.
Erros na conversa são curtos; os detalhes ficam em `/status`.

`/claude` e `/codex` seguem disponíveis como execução avulsa (one-shot, com Job ID), sem
tocar na conversa. Mensagens iniciadas por `/` com comando desconhecido nunca são enviadas
ao agente: o D.A.N.T.E. responde `Comando desconhecido`.

## Modos de trabalho

O modo define quanta autonomia o agente tem numa sessão:

| Modo | Nome | Comportamento |
| --- | --- | --- |
| `manual` (ou `approval`) | aprovação | pede sua aprovação antes de ações fora dos limites da CLI (padrão recomendado) |
| `auto` | automático | a CLI avalia permissões automaticamente, com menos interrupções |
| `plan` | planejamento | analisa e planeja sem alterar arquivos |

```text
/mode           consulta o modo padrão, as opções e o suporte de cada agente
/mode auto      escolhe o modo padrão para as próximas sessões
/mode session manual    troca o modo da sessão ativa, mantendo o padrão
/session start codex @dante plan    inicia uma sessão num modo específico
```

O modo padrão é por usuário, sobrevive a reinícios e vale só para sessões novas.
`/mode <modo>` e `/permissions <modo>` alteram esse padrão; `/mode session <modo>` altera
somente a sessão ativa, sem mudar a preferência persistida. Um modo informado em
`/session start` vale somente para aquela sessão.

A troca exige sessão ociosa, sem mensagens enfileiradas, approvals ou input humano pendentes.
Durante um turno, aguarde a conclusão ou use `/session stop` explicitamente antes de solicitar a troca.
O D.A.N.T.E. nunca interrompe nem responde a requests automaticamente para trocar o modo.
Claude confirma a alteração por `set_permission_mode`. Codex agenda a troca para o próximo
turno da mesma thread: `/status` e `/mode` continuam mostrando o modo efetivo anterior e a
solicitação pendente até `thread/settings/updated` confirmar sandbox, aprovação, revisor e
colaboração. Envie sua próxima mensagem normalmente; não é necessário fechar a sessão.
Solicitar o modo efetivo atual cancela uma troca pendente do Codex.

Recusa upstream mantém o modo anterior. Se a CLI não confirmar as políticas ou a resposta
ficar incerta, a sessão é encerrada com erro para impedir execução com políticas divergentes;
inicie uma nova sessão explicitamente. Agente sem suporte orienta `/session start`, sem
reiniciar silenciosamente. A [investigação #108](docs/spikes/session-mode/README.md) registra
as evidências das CLIs e as limitações.

Cada agente declara os modos que suporta; pedir um modo não suportado é recusado com erro
claro antes de iniciar a sessão. Hoje Claude e Codex suportam os três, com mapeamentos
diferentes:

| Modo | Claude Code | Codex |
| --- | --- | --- |
| `manual` | `--permission-mode manual` | aprovação `on-request`, sandbox `workspace-write` |
| `auto` | `--permission-mode auto` | aprovação `on-request`, revisor `auto_review`, sandbox `workspace-write` |
| `plan` | `--permission-mode plan` | aprovação `on-request`, sandbox `read-only` e modo de colaboração `plan` |

No Codex, `auto` encaminha pedidos de acesso além do sandbox à revisão automática da CLI,
como o one-shot `--approve-for-me`. O revisor pode aprovar ou negar conforme o risco;
não equivale a acesso irrestrito. Requer uma CLI que confirme `approvalsReviewer=auto_review`.
A mudança vale para sessões novas; sessões abertas mantêm a configuração original.

No Codex, perguntas do agente ao usuário (input) só aparecem no modo `plan`. Nenhum modo
concede acesso irrestrito (`full`), e o D.A.N.T.E. nunca escolhe um modo por inferência.
`/permissions` continua disponível como interface de baixo nível e lê e grava o mesmo
padrão do `/mode`. As execuções one-shot (`/claude`, `/codex`) não usam modos.

## Agentes registrados

Além de `claude` e `codex` (embutidos, que seguem `/model`, `/effort` e `/mode`), é possível cadastrar
agentes com papel próprio. Exigem o banco do D.A.N.T.E. e `Orquestracao:Habilitada=true`; sem isso, os
comandos respondem que o cadastro está indisponível e nada mais muda.

```text
/agente criar revisor driver=codex capacidades=revisar repos=@dante
Revise o diff com rigor e aponte riscos.
/agentes                                  lista embutidos e registrados
/agente ver revisor                       configuração e versões
/agente editar revisor effort=high        cria a versão 2; sessões abertas mantêm a delas
/session start revisor @dante             conversa com o agente, na versão atual
/tarefa revisor @dante revise o PR 301    tarefa somente leitura, executada pela fila durável
/tarefa dev @dante escrever corrija o bug  tarefa de escrita, numa worktree própria (só agente Codex)
/agente desativar revisor                 nada novo começa; o que está ativo segue até o fim
```

Sem opções, um agente só lê (`plan`), não recebe ferramentas do D.A.N.T.E. e só trabalha no workspace
geral: modo máximo, escrita, ferramentas (`brain`, `planilhas`) e repositórios são concessões explícitas, e
uma sessão nunca passa do máximo da versão. O handle é minúsculo, sem `@` (que continua sendo repositório) e
nunca é reutilizado; arquivar é o fim do ciclo de vida. `/tarefa` roda em `plan`, mesmo que o agente permita
escrita, a menos que o pedido traga o marcador explícito `escrever` logo depois do `@alias`. A tarefa é gravada e
enfileirada antes da confirmação
("Tarefa E… enfileirada"); roda numa sessão reservada, que não vira a sessão ativa nem recebe comandos, e o
resultado é registrado no ledger antes de ser entregue. Depois de um reinício do Worker, uma tarefa pendente é
cancelada com aviso (o pedido não é guardado). Credenciais nunca entram no cadastro nem nas instruções.

### Tarefa de escrita em worktree

`/tarefa <handle> @alias escrever <pedido>` exige um agente com `capacidades=implementar`, escrita e modo padrão
acima de `plan` (o modo da tarefa é o padrão da versão, sem escalonamento), e o `@alias` explícito. Antes de abrir a
sessão, o D.A.N.T.E. cria uma worktree Git exclusiva para o repositório e para cada vinculado
(`~/.dante/worktrees/<alias>/E<n>`, branch `dante/<handle>/e<n>` a partir do `HEAD` atual do checkout) e a valida; se
qualquer uma falhar, nenhum agente começa. O checkout principal nunca é usado.

Uma worktree não é sandbox: só escreve o agente cuja CLI confina o sistema de arquivos. Hoje isso é o **Codex**
(sandbox `workspace-write` só nas worktrees, sem `/tmp`, sem rede, sem aprovação interativa e sem ferramentas do
D.A.N.T.E.); o diretório Git comum é somente leitura, então o agente não faz commit nem altera branches e as alterações
ficam na worktree. Escrita via **Claude** é recusada até existir sandbox comprovado. Ao fim, a worktree sem alterações
é removida; a que tem alterações ou commits é preservada (o motivo fica no ledger). Branches nunca são apagadas. Uma
escrita por vez (limite global 1 até a ativação autorizada da contenção AD-63); a próxima espera na fila sem contar
tentativa. Configuração opcional: `Orquestracao:Worktrees:{Raiz, LimiteGlobal, LimitePorRepositorio}` (limite
global acima de 1 é recusado na inicialização).

## Grupos de agentes

Com o mesmo banco e `Orquestracao:Habilitada=true`, agentes registrados podem formar um grupo nomeado e versionado,
com papéis explícitos e um roteiro fixo: implementar → revisar → corrigir (opcional, com rodadas limitadas) →
aprovação humana. Nesta etapa os participantes são agentes **Codex**: quem implementa e corrige tem escrita e a
capacidade `implementar`; quem revisa não tem escrita e tem a capacidade `revisar`.

```text
/grupo criar engenharia roteiro=implementar:dev,revisar:rev,corrigir:dev,aprovar rodadas=2 repos=@dante
dev=codex-dev escrita: implementa a tarefa
rev=codex-rev: revisa o diff
/grupos                               lista os grupos e a versão ativa de cada um
/grupo ver engenharia                 versões, participantes, hash e ativações
/grupo ativar engenharia v1 <hash>    decisão humana: libera a versão para execuções novas
/grupo editar engenharia rodadas=3    cria a v2, que só vale depois de ativada
/grupo desativar engenharia           nada novo começa; o que começou segue até o fim
```

Cada edição cria uma versão imutável identificada por um hash; a versão nova só é usada depois de ativada com o hash
exibido (ao menos 12 caracteres), e a ativação não concede nada além das permissões já dadas a cada agente. O nome é
minúsculo e nunca reutilizado; arquivar exige desativar antes.

Para pedir uma tarefa ao grupo, informe o repositório:

```text
/grupo engenharia @dante crie o endpoint de saúde
```

O roteiro roda na fila durável, um passo de cada vez e cada passo numa sessão Codex própria: o implementador escreve
numa worktree exclusiva; o revisor enxerga só essa worktree (o resto do disco, a home e outros repositórios não
existem para ele), sem escrita nem rede, e registra o veredito pela ferramenta do D.A.N.T.E. (texto livre não conta); o corretor ajusta a mesma worktree. Nenhum agente faz commit, push,
PR ou merge. Por enquanto, um repositório por roteiro (sem repositórios vinculados).

### Continuidade por cota (#344)

Um grupo pode ter mais de um implementador e trocar entre eles pela cota da assinatura, nos dois sentidos, sem ação
manual. A ordem é a preferência (aqui Claude primeiro); a regra é a mesma para qualquer agente:

```text
/grupo criar engenharia roteiro=implementar:impl-claude,revisar:rev,corrigir:impl-claude,aprovar rodadas=2 repos=@dante continuidade=impl-claude,impl-codex limiar=98
impl-claude=claude-dev escrita
impl-codex=codex-dev escrita
rev=codex-rev: revisa o diff
/grupo editar engenharia continuidade=impl-codex,impl-claude   inverte a preferência (nova versão)
/grupo editar engenharia continuidade=nenhuma                  remove a política (tire o alternativo dos participantes)
```

Antes de cada passo de escrita, a cota de cada implementador é lida na hora (como no `/uso`). Se o ativo estiver em 98%
ou mais em qualquer janela, ou se a CLI devolver erro real de limite, o próximo elegível assume a **mesma worktree** a
partir de um checkpoint (arquivos alterados, branch, próxima ação), sem recomeçar e sem duas sessões escrevendo ao
mesmo tempo. Durante um passo, a leitura só marca a troca para o fim do turno. Com todos saturados (ou sem leitura
confiável), o roteiro pausa sem gastar tentativas e retoma sozinho no reset informado ou na reconsulta, inclusive
depois de reiniciar o serviço. Só troca para quem pode escrever neste host (escrita, capacidade, sandbox e autorização);
o revisor continua outro papel, somente leitura. `/execucao E…` mostra o ativo, a pausa e o último checkpoint.

Quando um roteiro chega à aprovação humana, `/execucao E…` mostra o resultado a decidir com o hash dele, e a decisão
é sua, uma vez só:

```text
/execucao aprovar E42 <hash>                    aceita o resultado e encerra (sem commit, push, PR nem merge)
/execucao corrigir E42 <hash> trate o caso vazio  nova rodada de correção, dentro do limite do grupo
/execucao recusar E42 [motivo]                  encerra sem aceitar
/execucao revisar E42                           o conteúdo mudou depois da revisão: revise o atual
/execucao objetivo E42 <tarefa>                 quando a tarefa original foi protegida pela redação
```

Aprovar e corrigir só valem se a worktree ainda tiver exatamente o conteúdo revisado: o D.A.N.T.E. recalcula o hash
na hora da decisão e, se o conteúdo mudou, não decide nada e pede uma nova revisão.

Enquanto espera a decisão, o roteiro não ocupa a vaga de escrita, e a worktree dele continua reservada; as
alterações aprovadas ficam na worktree, preservada.

Para entregar o resultado aprovado, faça um commit local na branch da worktree, sempre com uma segunda aprovação:

```text
/execucao entregar E42 feat: endpoint de saúde   pede a entrega (mensagem opcional)
/acoes aprovar <id> <hash>                         aprova o hash da entrega; o commit é feito em seguida
```

O D.A.N.T.E. confere de novo, na hora, se a worktree ainda tem exatamente o conteúdo aprovado e se a branch continua
na base. Só então faz um único commit, com o autor configurado. Repositórios com filtros de conteúdo configurados
(como o Git LFS) não são entregues, porque esses filtros executam comandos externos. Na entrega, o Git nunca lê os
arquivos da worktree, então nenhum filtro roda, nem um configurado no meio da operação. A leitura dos arquivos fica
confinada à worktree: um arquivo ou diretório trocado por link, ou um hard link, faz a entrega ser recusada, sem nada
gravado. O mesmo vale para a própria worktree trocada por outro diretório no mesmo caminho: a entrega fica presa ao
diretório validado e recusa a troca antes de gravar. A entrega exige Linux (5.6+, x86_64 ou arm64). Ele nunca faz push, PR nem merge e nunca toca o
checkout principal. Se algo mudou, nada é gravado. Se a entrega for interrompida no meio, ela não é repetida: o
estado real da branch (HEAD e commits além da base) é informado, lido da própria worktree da execução; se outro
diretório ocupou o caminho dela, o estado é dado como ilegível em vez de descrever o diretório errado.

A identidade do autor é obrigatória e nunca vem do Git da máquina:

```bash
export Orquestracao__Entrega__AutorNome="Dante Bot"
export Orquestracao__Entrega__AutorEmail="dante@example.com"
```

### Grupos coordenados

Um grupo também pode ter um **coordenador** em vez de um roteiro fixo. O coordenador é um papel do grupo, não um agente
especial: não ganha permissão nenhuma por coordenar. Ninguém escreve num grupo coordenado (escrita e ações protegidas
dependem do gateway de aprovação, ainda inexistente), e ao menos um participante além do coordenador precisa ter
capacidade para consultas de leitura (`pesquisar`, `revisar`, …).

```text
/grupo criar pesquisa coordenador=chefe repos=@dante
chefe=coord: planeja e consolida
quem=pesq: pesquisa no código
critico=rev: revisa as conclusões
/grupo ativar pesquisa v1 <hash>
/grupo pesquisa @dante investigue o índice por estado
```

A cada pedido, o coordenador propõe um **plano somente leitura**: até 4 consultas, cada uma para um papel do grupo, com
as dependências entre elas. O D.A.N.T.E. valida o plano contra a versão congelada do grupo e calcula o hash; você
recebe o plano com o hash e decide:

```text
/execucao aprovar E42 <hash>                         autoriza só este plano somente leitura
/execucao corrigir E42 <hash> inclua o índice parcial  o coordenador propõe outra versão (até 3)
/execucao recusar E42 [motivo]                       encerra sem delegar nada
```

Aprovado, as consultas rodam uma por vez, cada uma numa sessão de leitura do agente do papel. No fim, o coordenador
entrega uma síntese com conclusões, divergências e itens inconclusivos, e você recebe um aviso:

```text
/execucao consolidacao E42   a trilha de cada consulta (agente, versão, sessão, resultado e hash) e, à parte, a síntese
```

A síntese é conferida só na estrutura: cobre todas as consultas e cita os resultados gravados pelo hash. O D.A.N.T.E.
não avalia o mérito do que o coordenador afirma; resultados que discordam aparecem como divergência, não são
resolvidos, e nada ali prova consenso. Sem síntese válida, vale a trilha.

## Acompanhamento de execuções

Com o mesmo banco e `Orquestracao:Habilitada=true`, cada usuário acompanha e cancela as **próprias** execuções
(jobs `J…` e tarefas `E…`); uma execução de outra pessoa responde como inexistente.

```text
/execucoes                     ativas e últimas encerradas (todas: mais encerradas)
/execucao E42                  etapas, tentativa, agente, modelo, sessão S…, contexto (@alias), motivo e erro
/aguardando                    o que espera e por quê: fila, nova tentativa, interrompida, bloqueada
/acoes                         pedidos de ação protegida aguardando você, com hash curto e botões
/acoes estado 1a2b3c4d         desfecho de um pedido seu: executado, sem efeito, incerto (com o estado observado)…
/acoes executar 1a2b3c4d       executa um pedido seu já aprovado que ainda não executou (por exemplo, após reinício)
/cancel E42 não preciso mais   cancela a tarefa (com motivo opcional, registrado no ledger)
```

Uma tarefa ainda na fila é cancelada na hora, sem iniciar processo. Uma em andamento recebe o pedido, que fica
registrado no ledger; quem a executa encerra a sessão, grava o cancelamento e avisa uma vez, sem entregar resultado
nem repetir a tarefa. Os avisos de mudança de estado são no máximo um por transição, mas não têm garantia de entrega:
o estado continua consultável por `/execucao`. Erros e pedidos aparecem redigidos e cortados, o contexto só pelo
`@alias` (nunca o caminho), e a saída do agente não é guardada. Não há pausa nem retomada. Sem o ledger, esses
comandos respondem que não estão habilitados; `/status` e `/cancel J…` continuam funcionando em memória, só com os
jobs do próprio usuário.

## Andamento do CI de um PR

Com uma conexão de CI configurada no host para o repositório (guia em [ci](docs/development/ci.md)), pergunte como está
o CI de um PR pelo comando ou em linguagem natural:

```text
/ci 12                                   repositório da sessão ativa ou, sem ela, o repositório ativo
/ci @dante 12                            repositório explícito
como está o CI do PR 12 do @dante?       a mesma consulta
```

O D.A.N.T.E. lê o PR na hora e mostra só as execuções do **commit atual** dele: as de commits anteriores não contam.
A resposta traz cada workflow (passou, falhou, em andamento, na fila, aguardando runner, cancelado), os jobs que
falharam com a etapa, o que falta, e os links do PR e das execuções. Sem permissão ou provedor fora do ar aparecem como
tal, nunca como falha. Workflow verde não quer dizer que o PR pode ser mesclado: proteção da branch, checks
obrigatórios e revisões não são avaliados. A consulta é sob demanda, somente leitura e não reexecuta nada; repositórios
vinculados não herdam a conexão de CI do principal.

Como ativar, permissões do token, o que cada resposta quer dizer e problemas comuns: [ci-operacao](docs/development/ci-operacao.md).

## Repositório ativo

Cada usuário autorizado pode manter um repositório ativo para as próximas mensagens, sem
repetir `@alias`:

```text
/use @fitness_backend
```

```text
Implemente a issue 500.
```

A mensagem acima, assim como `/claude <prompt>` e `/codex <prompt>` sem alias, roda em
`@fitness_backend`. Um `@alias` explícito vale só para aquela execução:

```text
/codex @dante revise o README
```

Depois disso, o repositório ativo continua sendo `@fitness_backend`.

```text
/use            consulta o contexto ativo (General ou @alias)
/use general    volta ao General Mode
```

`/use @alias` só aceita repositórios cadastrados e não inicia job. O contexto é por
usuário e sobrevive a reinícios. Como no `/agent set`, uma sessão já aberta continua no
contexto em que começou, e a resposta indica `/session start` para conversar no novo
contexto. `/repo remove` limpa o repositório ativo de quem o usava;
se um repositório ativo deixar de existir por outro motivo, o D.A.N.T.E. recusa a
execução e pede `/use @alias` ou `/use general`, em vez de cair para General Mode.

## Conversa contínua e troca pontual de agente

Agente padrão e repositório ativo definem a conversa; `/claude`, `/codex` e um `@alias`
explícito são overrides de **uma execução** e não mudam nenhum dos dois.

1. Escolha o agente padrão:

   ```text
   /agent set claude
   ```

2. Escolha o repositório ativo:

   ```text
   /use @fitness_backend
   ```

3. Converse normalmente; a mensagem abre uma sessão do Claude em `@fitness_backend`:

   ```text
   Implemente a issue 500.
   ```

4. Peça uma revisão pontual ao Codex, como execução avulsa:

   ```text
   /codex revise o PR
   ```

   ```text
   Codex iniciado. Job ID: J000001 (@fitness_backend).
   Override só desta execução: o agente padrão continua Claude.
   ```

5. A próxima mensagem volta para a conversa com o Claude, na mesma sessão:

   ```text
   Agora corrija o que o Codex apontou.
   ```

Um `@alias` diferente do ativo avisa da mesma forma (`o contexto ativo continua
@fitness_backend`). Para conferir a qualquer momento:

```text
/agent     agente padrão e, havendo, a sessão que recebe as mensagens comuns
/use       contexto ativo e, havendo, a sessão que recebe as mensagens comuns
/status    agente e contexto de cada job e sessão
```

Um alias explícito desconhecido é recusado com `Repositório @alias não cadastrado`, e um
repositório ativo que deixou de existir é recusado com a instrução `/use @alias` ou
`/use general`; em nenhum dos casos o agente é iniciado.

---

## Limpar a conversa (`/clear`)

```text
/clear
```

Começa do zero a conversa da sessão ativa, sem o histórico anterior, mantendo a mesma sessão (`S000001`), o mesmo
agente, repositório (ou General), modo, modelo e esforço. Exige a sessão ociosa: com turno em andamento, mensagens na
fila ou aprovação/pergunta pendente, o bot recusa e nada muda — aguarde ou use `/session stop`.

- **Claude**: o D.A.N.T.E. envia o `/clear` da própria CLI e só confirma ao receber o reinício da conversa; o
  `session_id` do Claude muda (a conversa anterior continua no disco do Claude, como hoje).
- **Codex**: o `app-server` não limpa uma thread; o D.A.N.T.E. abre uma thread nova no mesmo processo, com o mesmo
  diretório, modelo e políticas, e só troca de thread depois que ela é confirmada. A anterior é descartada.
- A resposta informa o novo id upstream. Se o agente recusar, a conversa anterior continua e a sessão segue utilizável;
  se a limpeza não puder ser confirmada, a sessão é encerrada com erro em vez de continuar num contexto incerto.
- Anexos pendentes e imagens da conversa anterior são descartados. Arquivos e instruções do repositório
  (`CLAUDE.md`, `AGENTS.md`…) continuam disponíveis, e limpar não renova as cotas de uso (`/uso`).

## Compactar a conversa (`/compact`)

```text
/compact
```

Troca o histórico da sessão ativa por um resumo feito pelo próprio agente e segue a **mesma** conversa: fatos,
instruções e o andamento da tarefa continuam utilizáveis, com a mesma sessão, agente, repositório, modo, modelo e
esforço. Diferenças em relação ao `/clear`: compactar não apaga a conversa, e o id upstream não muda.

- Exige a sessão ociosa e ao menos uma resposta do agente; sem isso, o bot responde "nada a compactar" sem chamar a CLI.
- O bot avisa no início ("Compactando…") e de novo quando o agente confirma ou recusa. Até lá, mensagens, `/clear` e
  `/mode session` para essa sessão são recusados (anexos pendentes continuam guardados), `/status` mostra
  "compactando" e `/session stop` cancela a compactação — a conversa anterior é mantida.
- **Claude**: `/compact` interno do driver, confirmado pelo `compact_boundary`, que informa os tokens antes e depois; o
  bot mostra esses números.
- **Codex**: `thread/compact/start`, que roda como um turno próprio da CLI (não aparece como resposta); o Codex não
  informa o tamanho do contexto, e o bot diz isso em vez de estimar.
- Limite de 10 min por compactação; se estourar, ela é interrompida e a conversa anterior continua. Se a CLI não
  confirmar nem recusar, a sessão é encerrada com erro em vez de continuar num contexto incerto.
- Compactar chama o modelo (consome cota) e não renova as cotas de uso (`/uso`).

## Imagens e prints

Fotos e prints enviados ao bot, inclusive como arquivo e em álbum, chegam ao agente junto com o pedido.

Com legenda, a legenda é o pedido: a foto (ou o álbum inteiro) vira um turno da conversa, como uma mensagem
comum — na sessão ativa ou abrindo uma nova (AD-23), e na fila se o agente ainda estiver respondendo. Uma legenda
`/claude [@alias] …` ou `/codex …` roda como execução avulsa com as imagens; outra legenda iniciada por `/` é
recusada e as imagens ficam pendentes.

Sem legenda, as imagens ficam **pendentes** do usuário, no contexto atual da conversa, até o pedido em texto:

```text
Recebi 2 imagens.
Envie o pedido em texto: as imagens vão junto com a próxima mensagem. Sem pedido, elas são apagadas em 10 min.
```

```text
Compare as duas telas e diga o que mudou.
```

A próxima mensagem que chega a um agente — mensagem comum, `/steer`, `/claude` ou `/codex` — leva todas as
imagens pendentes, na ordem em que foram enviadas. Claude recebe as imagens no próprio turno (sessão) ou as abre
com a ferramenta `Read` (one-shot, com acesso só ao diretório dos anexos); Codex as recebe como imagens locais do
turno, do steer ou do `codex exec -i`. Se o agente não puder receber imagens, a mensagem é recusada sem ser
enviada: a imagem nunca vira só um nome de arquivo, e o D.A.N.T.E. não troca de agente nem de modelo.

- formatos: JPEG, PNG, GIF e WebP, conferidos pelo conteúdo do arquivo; até 7 MB e 8000 px por lado;
- até 10 imagens e 20 MB pendentes por usuário; um álbum recebe uma única confirmação;
- voz, áudio e vídeo seguem as mesmas regras de pendência (ver [Áudio e vídeo](#áudio-e-vídeo)); outros tipos de
  arquivo e animações (GIF) são recusados com aviso, sem download;
- `/status` mostra as imagens pendentes; trocar de contexto (`/use`, `/agent set`, `/session`) as descarta com
  aviso, e após 10 min sem pedido elas são apagadas;
- os arquivos ficam em `~/.dante/attachments/<usuário>/`, com acesso só do dono: pendentes em `pending/`, e
  depois no diretório da sessão ou do job que os usa (`S000001/`, `J000001/`), apagados quando a sessão é
  encerrada ou o job termina; sobras com mais de 24 h são removidas quando o Worker inicia.

## Áudio e vídeo

Nenhuma das CLIs ouve áudio ou assiste vídeo. O D.A.N.T.E. processa esses arquivos **localmente**, antes de o
turno chegar ao agente, e envia o conteúdo derivado:

- **voz e áudio**: transcrição automática pelo `whisper.cpp`, com timestamps por trecho e o idioma detectado;
- **vídeo e vídeo redondo (video note)**: até 6 quadros amostrados em intervalos iguais, enviados como imagens,
  mais a transcrição da trilha de áudio.

O agente recebe o seu pedido seguido de um bloco que diz de onde veio cada parte e o que **não** foi analisado:

```text
[Anexos processados localmente pelo D.A.N.T.E.: o agente não recebe os arquivos de áudio ou vídeo, só o conteúdo
derivado abaixo. Transcrições são automáticas e podem conter erros.]
Áudio 1, duração 0:42. Transcrição (whisper.cpp, idioma detectado: pt):
[0:00–0:05] Preciso que você revise o relatório de vendas.
Vídeo 1 (demo.mp4), duração 1:00. 6 quadros amostrados, nas imagens 1 a 6 (em 0:05, 0:15, 0:25, 0:35, 0:45,
0:55). O que acontece entre os quadros não foi visto. Trilha de áudio: Transcrição (...)
```

Como as imagens, voz, áudio e vídeo sem legenda ficam pendentes até o pedido em texto; com legenda, a legenda é o
pedido. A próxima mensagem comum, `/claude` ou `/codex` os leva. `/steer` não leva áudio nem vídeo: com algum
pendente, a orientação é recusada e eles continuam esperando a próxima mensagem comum.

Na conversa, o turno começa na hora e mostra `→ Processando 1 áudio localmente (transcrição)`; mensagens enviadas
enquanto isso entram na fila, e `/session stop` cancela o processamento. Na execução avulsa, o processamento faz
parte do job, e `/cancel <jobId>` o interrompe.

Limites:

- até 20 MB por arquivo (limite de download do Telegram), conferido antes do download;
- até 10 min de cada áudio ou vídeo são transcritos e amostrados; o que passar disso é declarado como análise
  parcial;
- até 10 imagens por mensagem, contando os quadros: se não couberem, a mensagem diz que nenhum quadro foi enviado;
- até 10 min de processamento por mensagem; passou disso, as ferramentas são encerradas e o turno ou o job falha
  com o motivo;
- formatos conferidos pelo conteúdo: OGG/Opus, MP3, M4A, WAV, FLAC e WebM para áudio; MP4, MOV, WebM e OGG para
  vídeo.

O arquivo original fica no diretório da sessão ou do job, como as imagens, e é apagado com ele; os quadros
também. O áudio intermediário (WAV) e o JSON do `whisper.cpp` são apagados logo após a transcrição.

### Ferramentas

Nada é instalado ou contratado automaticamente. Sem as ferramentas, voz, áudio e vídeo são recusados **antes do
download**, com o que falta:

```bash
sudo apt install ffmpeg
# Se disponível na sua distribuição:
sudo apt install whisper.cpp
mkdir -p ~/.dante/models
curl -fL --retry 3 -o ~/.dante/models/ggml-small.bin \
  https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin
```

Se o pacote `whisper.cpp` não existir, use a [compilação da versão validada no guia](docs/setup/LOCAL_INSTALLATION.md#5-dependências-opcionais-de-mídia).
O guia também cobre as fontes da `/vitrine`, verificação dos binários e teste de mídia com o serviço.

- `ffmpeg` e `ffprobe` leem o arquivo e extraem quadros e áudio; sozinhos, bastam para os quadros dos vídeos (a
  trilha de áudio fica sem transcrição, e a mensagem diz isso);
- `whisper-cli` (pacote `whisper.cpp`) transcreve com o modelo em `~/.dante/models/ggml-small.bin`, ou no caminho
  absoluto de `DANTE_WHISPER_MODEL`. O modelo `small` é multilíngue e, na CPU, leva cerca de 25 s por minuto de
  fala.

As ferramentas rodam sem shell, com argumentos fixos, ambiente mínimo e acesso só a arquivos locais (AD-03);
áudio e vídeo nunca ampliam as permissões do agente nem o modo da sessão.

Durante a preparação de áudio/vídeo, `/steer` aceita só texto. Steer com imagens é recusado com orientação para
reenviá-las como mensagem comum, que entra na fila; isso preserva os limites de imagens e bytes do turno.

## Imagem para LinkedIn (`/vitrine`)

`/vitrine <pedido>` monta uma imagem de divulgação a partir dos prints da conversa: fundo claro, título,
subtítulo, os prints em cartões com cantos arredondados e sombra, uma etiqueta sob cada print (uma pode ficar em
destaque) e um rodapé opcional, como o endereço do site. O PNG chega pelo Telegram, como foto e como arquivo
original, pronto para postar manualmente; nada é publicado no LinkedIn.

```text
(envie os prints, como foto ou arquivo)
/vitrine mostre que o site tem modo de alto contraste; destaque esse modo
```

ou use `/vitrine …` como legenda dos prints. Para ajustar, peça outra vez na mesma conversa:

```text
/vitrine título mais curto, formato quadrado e destaque no segundo print
```

Cada pedido vira uma nova versão (`vitrine-T000004-v2.png`), correlacionada ao turno que a gerou.

Como funciona: o agente da conversa (Claude ou Codex, no contexto e no modo dela) vê os prints e responde só os
textos e o arranjo, num JSON que o D.A.N.T.E. valida (formato, título, subtítulo, cor de destaque, etiquetas,
destaque e rodapé). A imagem é montada **localmente pelo `ffmpeg`**: os prints são colados sem alteração, só
redimensionados, e nenhum texto deles é redesenhado. Se o agente não responder no formato (por exemplo, fizer uma
pergunta), a resposta aparece com o motivo, e um novo `/vitrine` corrige.

- formatos: paisagem 1600×900 (padrão), quadrado 1400×1400 e retrato 1200×1500; até 6 prints; os prints ficam
  lado a lado ou empilhados, o que os deixar maiores;
- a sessão precisa estar ociosa: durante uma resposta, o pedido é recusado e os prints pendentes continuam
  guardados;
- precisa do `ffmpeg` (`sudo apt install ffmpeg`); a fonte é a Inter quando instalada (`sudo apt install
  fonts-inter`), senão a DejaVu Sans. Sem o `ffmpeg`, `/vitrine` responde o que instalar, sem chamar o agente;
- sessões com segredos vinculados não enviam a imagem (AD-10); a imagem fica no diretório da sessão e sai com ela.

A geração de imagem do Codex não é usada aqui: ela redesenha os prints e inventa o texto miúdo.

## Arquivos produzidos pelos agentes

Um arquivo só chega ao Telegram por um canal explícito; um caminho citado na resposta do agente nunca vira envio.

- **Imagem gerada pelo Codex numa sessão**: o Codex informa onde salvou a imagem, e ela é enviada sozinha. Só é
  aceita de `~/.codex/generated_images` (ou `$CODEX_HOME/generated_images`).
- **`/send <caminho>`**: envia um arquivo do diretório da sessão ativa (o repositório ou o workspace geral),
  com caminho relativo a ele:

```text
/send relatorios/vendas.csv
```

Cada arquivo recebe um id (`F000001`) na legenda. Imagens chegam como foto (prévia) e como documento (o original, sem
compressão); os demais arquivos, inclusive áudio e vídeo, como documento.

O arquivo é recusado, sem envio, quando:

- o caminho real, com links simbólicos resolvidos, sai do diretório permitido;
- não é um arquivo comum, está vazio ou passa de 50 MB;
- parece credencial ou configuração sensível (`.env*`, chaves `id_*`, `*.pem`, `*.key`, `.git/`, `.ssh/`,
  `.aws/`, `.netrc` e similares);
- a sessão tem segredos vinculados ao ambiente: arquivos binários não podem ser filtrados, então nenhum sai dela.

O envio fica em `/status` (`Entregas Telegram`). Se falhar, o bot avisa, e `/resend F000001` tenta de novo sem rodar o
agente: o D.A.N.T.E. guarda uma cópia em `~/.dante/artifacts/<usuário>/` no momento do envio, mantida enquanto o
registro está na janela de reenvio (os 50 arquivos mais recentes). Ao reiniciar o Worker, os registros e as cópias
são descartados.

---

# Cotas de uso (`/uso`)

```text
/uso codex
/uso claude
```

Mostra quanto da cota da **assinatura** já foi usado: o percentual da janela de sessão, o percentual da semana e
quanto falta para a janela de sessão renovar. Exemplo (fictício):

```text
Uso — Codex
Janela de sessão (5h): 37% do limite utilizado
Semana: 62% do limite utilizado
Janela de sessão renova em: 2h 13min
Consultado agora (14:05 UTC)
Cota da conta autenticada no Codex deste host, inclusive uso fora do D.A.N.T.E.
```

- A "janela de sessão" é a janela curta de cota definida pelo provedor (5 h nas contas validadas), não a sessão
  `S000001` nem o contexto da conversa. Os valores são da conta autenticada na CLI do host e incluem uso fora do
  D.A.N.T.E.
- A consulta não exige conversa ativa e não abre sessão, não inicia turno, não interrompe o agente, não responde
  pedidos pendentes e não altera preferências: o D.A.N.T.E. pergunta à própria CLI num processo curto no workspace
  geral (AD-31). Não há cache: cada `/uso` lê o provedor de novo e mostra o horário da consulta.
- **Codex**: `account/rateLimits/read` do `app-server`. A cota geral é só a do bucket `codex`, e as janelas são
  reconhecidas pelas durações comprovadas (5 h e 7 dias), nunca pela posição; outras janelas e outros buckets aparecem
  em "Outros limites", sem somar nem substituir a cota geral. Percentual fora de 0–100 é tratado como CLI sem suporte.
- **Claude**: pedido `get_usage` do protocolo stream-json (`five_hour` = janela de sessão, `seven_day` = semana);
  semanas por modelo (Opus, Sonnet e outras informadas pelo provedor) aparecem em "Outros limites", sem substituir a
  semana geral. Esse pedido é **experimental** na CLI: a forma da resposta pode mudar entre versões, e uma resposta
  fora do formato conhecido vira "CLI sem suporte", nunca um valor inventado. A própria CLI pode responder com uma
  leitura de até 1 min (ou até 1 h quando o serviço dela falha) sem dizer a idade do dado; a resposta avisa disso.
- Métrica que o provedor não informa aparece como "indisponível" com o motivo, nunca como 0%. Um horário de
  renovação já vencido não é tratado como renovação: o bot pede nova consulta.
- Erros orientam a ação: CLI sem login (`codex login`, ou `claude` e `/login`, no host), autenticação por API key ou
  provedor de nuvem (sem cota de assinatura), CLI antiga (atualize), tempo esgotado (20 s) ou falha do serviço (tente
  de novo). E-mail e ids da conta não
  aparecem na resposta nem nos logs.

---

# Jobs

Cada chamada a `/claude` ou `/codex` gera um job: uma execução one-shot, que inicia a CLI,
espera o resultado final e encerra. Mensagens comuns são conversa em sessão interativa e
não geram job.

Ao iniciar:

```text
Codex iniciado. Job ID: J000001 (General).
```

Ou:

```text
Claude iniciado. Job ID: J000002 (@fitness_backend).
```

## Consultar jobs

```text
/status
```

Exemplo:

```text
J000001 Codex General: Succeeded | criado 2026-09-28 12:00:00 UTC
J000002 Claude @fitness_backend: Running | criado 2026-09-28 12:03:00 UTC
```

Os estados possíveis são:

- `Queued`
- `Running`
- `Succeeded`
- `Failed`
- `Cancelled`

O histórico mantém os 20 jobs concluídos mais recentes em memória.

Ele é perdido quando o Worker reinicia. Com o ledger de execuções ligado (abaixo), jobs e sessões também ficam
registrados no PostgreSQL e os códigos `J…`/`S…` não recomeçam após o reinício; `/status` não muda.

### Ledger de execuções (opcional)

Desligado por padrão. Exige o mesmo banco do Brain e uma chave própria:

```bash
# conta administrativa; nunca automático; conexão só em ConnectionStrings__Dante do ambiente, sem PG*
dotnet run --project src/Dante.Worker -- --orquestracao migrate \
  --destino 127.0.0.1:55434/dante_lab_e4 --usuario lab_migrador --cluster dante-lab-e4
export Orquestracao__Habilitada=true                               # sem a chave, nada é gravado
```

Sem `--destino`, `--usuario` e `--cluster` o comando é recusado (código 2) antes de conectar; a identidade é conferida
na própria sessão que migra (database, usuário e `cluster_name` do servidor) e a porta 5432 é recusada nesta versão
([AD-90](docs/context/ARCHITECTURE_DECISIONS.md)).

Os módulos de persistência `automacao`, `conversas`, `catalogo` e `comunicacao` migram cada um sozinho, com a mesma
confirmação: `--orquestracao migrate --modulo <nome> --destino … --usuario … --cluster …`
([AD-102](docs/context/decisoes/AD-102.md)). O comando não exige `Orquestracao__Habilitada`; o Worker só compõe os
módulos com a chave ligada.

A connection string sozinha não liga o ledger. Sem banco, com a chave ausente ou com o banco fora do ar, o Worker
funciona como antes. Detalhes na [AD-66](docs/context/ARCHITECTURE_DECISIONS.md).

## Cancelar

```text
/cancel J000002
```

O cancelamento é propagado ao processo e o D.A.N.T.E. encerra a árvore de processos iniciada pelo agente.

---

# Comandos disponíveis

| Comando | Descrição |
| --- | --- |
| `/ping` | Verifica se o bot está respondendo |
| `/help [comando]` | Mostra comandos por categoria, descrições e exemplos fictícios; `/help session` ou `/help /repo` detalha um comando |
| `/claude <prompt>` | Executa Claude uma vez (one-shot) no contexto ativo, sem alterar o agente padrão |
| `/codex <prompt>` | Executa Codex uma vez (one-shot) no contexto ativo, sem alterar o agente padrão |
| `/claude @alias <prompt>` | Executa Claude uma vez em um repositório, sem alterar o contexto ativo |
| `/codex @alias <prompt>` | Executa Codex uma vez em um repositório, sem alterar o contexto ativo |
| `/repos` | Lista repositórios cadastrados |
| `/repo add @alias <path> [owner/repo]` | Cadastra um repositório |
| `/repo show @alias` | Exibe um repositório |
| `/repo remove @alias` | Remove um repositório e os vínculos que apontam para ele |
| `/repo link @alias @vinculado` | Dá às execuções de `@alias` acesso ao checkout de `@vinculado` |
| `/repo unlink @alias @vinculado` | Remove o vínculo |
| `/repo links @alias` | Lista os repositórios vinculados a `@alias` |
| `/repo env set @alias KEY VALUE` | Define configuração literal não sensível |
| `/repo env bind @alias KEY HOST_ENV` | Vincula uma variável a uma variável do host |
| `/repo env list @alias` | Lista nomes e origens das variáveis |
| `/repo env remove @alias KEY` | Remove uma configuração de ambiente |
| `/agent` | Exibe o agente padrão e a sessão ativa que recebe as mensagens comuns |
| `/agent set claude\|codex` | Altera o agente padrão |
| `<mensagem>` | Conversa: novo turno da sessão ativa; sem sessão ativa, abre uma com o agente padrão no contexto ativo |
| `/use` | Exibe o contexto ativo do usuário e a sessão ativa que recebe as mensagens comuns |
| `/use @alias` | Define o repositório ativo |
| `/use general` | Volta ao General Mode |
| `/status` | Exibe seus jobs, suas sessões, o resumo das suas execuções (com o ledger) e o estado da entrega recente ao Telegram |
| `/uso claude\|codex` | Consulta o uso da cota da assinatura: janela de sessão, semana e tempo até a janela de sessão renovar |
| `/cancel <J…\|E…> [motivo]` | Cancela um job seu ou uma tarefa sua (tarefa exige o ledger) |
| `/execucoes [todas]` | Lista suas execuções no ledger: ativas e últimas encerradas |
| `/execucao <J…\|E…>` | Detalhe de uma execução sua: etapas, estado, sessão `S…` da tarefa, motivo e erro redigido |
| `/aguardando` | Suas execuções que esperam, e por quê |
| `/ci [@alias] <PR>` | Andamento do CI do commit atual de um PR, com links; também por "como está o CI do PR 12 do @alias?" |
| `/acoes` | Pedidos de ação protegida aguardando você (resumo redigido, hash curto, prazo); aprovar exige o hash exibido e autoriza uma execução, feita em seguida. `/acoes aprovar\|recusar <id> …` sem botões; `/acoes executar <id>` roda um pedido já aprovado que não executou; `/acoes estado <id>` mostra o desfecho gravado, inclusive incerto |
| `/github claim\|publicar\|pr\|revisao\|concluir <E…\|J…> <@alias> …` | Pede uma operação no GitHub como ação protegida (claim da Issue candidata, push da branch `dante/…`, PR, comentário de revisão, `status:in-progress → status:review`): lê os fatos e mostra o hash, sem escrever; só executa depois de aprovado em `/acoes`. Exige o ledger e uma conexão de código com `Escrita` no host |
| `/execucao entregar <E…> [mensagem]` | Pede a entrega do resultado aprovado de um roteiro: um commit local na branch da worktree, sem push, depois de aprovado em `/acoes` (exige `Orquestracao:Entrega:AutorNome`/`AutorEmail`) |
| `/session start [claude\|codex] [@alias] [manual\|auto\|plan] [model=<modelo>] [effort=<nível>]` | Inicia e seleciona uma sessão interativa; usa agente, contexto e modo selecionados se omitidos |
| `/session list` | Lista as suas sessões |
| `/session select <id\|none>` | Seleciona uma sessão; `none` faz a próxima mensagem abrir uma sessão nova |
| `/session stop [id]` | Interrompe o turno e descarta a fila, mantendo a sessão |
| `/session close [id]` | Encerra a sessão e seu processo |
| `/clear` | Limpa a conversa da sessão ativa ociosa, mantendo sessão, agente, contexto, modo, modelo e esforço |
| `/compact` | Compacta a conversa da sessão ativa ociosa num resumo do agente e segue a mesma conversa; avisa início e fim |
| `/model` | Consulta os modelos padrão de Claude e Codex para o usuário |
| `/model claude\|codex [<modelo>\|default]` | Lista modelos da CLI instalada, escolhe um modelo ou volta ao padrão da CLI |
| `/effort` | Consulta esforço e níveis suportados por agente/modelo |
| `/effort claude\|codex [<nível>\|default]` | Escolhe o esforço das novas sessões e execuções one-shot ou volta ao padrão da CLI |
| `/mode` | Consulta o modo padrão, as opções e o suporte de cada agente |
| `/mode manual\|auto\|plan` | Escolhe o modo padrão para novas sessões do usuário (`approval` = `manual`) |
| `/mode session manual\|auto\|plan` | Troca somente na sessão ativa ociosa; Claude confirma agora, Codex no próximo turno |
| `/permissions [manual\|auto\|plan]` | Interface de baixo nível do `/mode`: consulta ou escolhe o mesmo padrão |
| `/approve <sessionId> <turnId> <requestId>` | Aprova a ação solicitada uma vez |
| `/approve-session <sessionId> <turnId> <requestId>` | Aprova para a sessão quando o agente oferece essa opção |
| `/deny <sessionId> <turnId> <requestId> [motivo]` | Nega a ação solicitada |
| `/input <sessionId> <turnId> <requestId> <resposta1> [ \| <resposta2> ...]` | Fallback técnico para responder às perguntas; prefira botões ou Reply à mensagem do pedido |
| `/steer <orientação>` | Orienta imediatamente o turno da sessão ativa; no Claude, interrompe o turno e prioriza a orientação |
| `/resend <jobId\|sessionId[/turnId]\|arquivo>` | Reenvia as partes pendentes da saída recente ou de um arquivo (`F000001`), sem executar o agente novamente |
| `/send <caminho>` | Envia um arquivo do diretório da sessão ativa |

Durante um turno interativo, mensagens comuns entram na fila. A sessão mantém o mesmo agente e
repositório até ser encerrada, mesmo que `/agent set` ou `/use` mudem depois. Eventos são
agrupados por cerca de 750 ms antes do envio, em mensagens de até 4000 caracteres; a saída da
sessão ativa chega sem prefixo e a de qualquer outra sessão é identificada por `[S…]` — inclusive
quando você troca de sessão no meio de um turno: a partir da troca, a anterior passa a aparecer
com `[S…]`. Partes de um mesmo turno saem com pelo menos 1,5 s entre si. Uma
falha de entrega aparece em `/status` separadamente do resultado da execução; `/resend` tenta
novamente as partes ainda não entregues. Resultados recentes ficam em memória enquanto o Worker
está vivo.

Numa sessão do Claude, texto que comece com `/` (mesmo depois de espaços) nunca é enviado: a CLI do Claude o
executaria como comando próprio — `/steer /clear` limparia ou compactaria a conversa sem o D.A.N.T.E. acompanhar.
O bot recusa antes de interromper o turno, mexer na fila ou levar anexos, que continuam pendentes; reescreva sem a
barra no início. No Codex esse texto é uma mensagem comum (AD-32, #128).

O modo `manual` é o padrão recomendado; os modos estão descritos em
[Modos de trabalho](#modos-de-trabalho). O acesso `full` não é oferecido, e o fluxo one-shot
continua independente dessas escolhas.

Pedidos de aprovação mostram os IDs da sessão, turno e solicitação. Perguntas de input usam
botões ou Reply sem exigir esses IDs; nos transportes sem suporte, mostram `/input` com os
IDs correlacionados. Uma solicitação pendente aparece em `/status` e expira após cinco minutos; a
aprovação é negada ao expirar e uma resposta de input vazia é enviada ao agente. Respostas de
outro usuário, duplicadas, tardias ou para outro turno são rejeitadas. Com segredos vinculados ao
ambiente do repositório, o bot omite detalhes da ação e das perguntas, sem oferecer opções
que revelem segredos. Reply, botões e `/input` mantêm a validação do dono, turno e request;
Reply e botões de input também conferem o chat e a mensagem original. Reply a mensagem
não correlacionada é recusado com orientação, sem resolver um request ou abrir novo turno.

---

# Exemplo completo

Cadastro inicial:

```text
/repo add @dante /mnt/c/Repos/dante juanverass/dante
/repo add @fitness_backend /mnt/c/Repos/fitnessapp_backend juanverass/fitnessapp_backend
```

Confira:

```text
/repos
```

Conversa no repositório:

```text
/use @dante
```

```text
Leia a issue #68 e me diga por onde começar.
```

```text
Pode seguir com o primeiro passo.
```

Se o agente pedir aprovação, a mensagem traz os comandos prontos:

```text
Aprovação pendente S000001 T000002 R000001: git push origin feat/issue-68
/approve S000001 T000002 R000001
/deny S000001 T000002 R000001 [motivo]
```

Encerrar a conversa:

```text
/session close
```

Pergunta geral avulsa (one-shot):

```text
/claude explique arquitetura hexagonal de forma simples
```

Trabalho no D.A.N.T.E.:

```text
/codex @dante revise o RepositoryRegistry e identifique possíveis problemas
```

Trabalho no fitness backend:

```text
/claude @fitness_backend analise as issues abertas e me explique a próxima tarefa
```

Acompanhar:

```text
/status
```

Cancelar se necessário:

```text
/cancel J000004
```

---

# Segurança

O D.A.N.T.E. foi desenhado para controlar agentes, não para fornecer um shell remoto.

Principais proteções atuais:

- somente Telegram User IDs autorizados executam comandos;
- prompts são tratados como dados;
- argumentos são enviados usando `ProcessStartInfo.ArgumentList`;
- `UseShellExecute=false`;
- executáveis suportados são definidos pelo D.A.N.T.E.;
- o usuário não escolhe arbitrariamente executáveis ou argumentos internos;
- paths de repositório são validados;
- General Mode é isolado dos repositórios cadastrados;
- ambientes de repositórios são aplicados somente ao processo filho;
- bindings de secrets não armazenam o valor no catálogo;
- valores de `OPENAI_API_KEY` e `ANTHROPIC_API_KEY`, quando existentes, são mascarados nas respostas do Telegram,
  inclusive em cada evento de sessão interativa e quando o valor chega dividido entre partes do streaming;
- sessões e jobs com segredos vinculados ao ambiente do repositório omitem a saída do agente;
- aprovações e respostas de input só são aceitas do dono da sessão, no turno e na solicitação certos, uma vez;
- o perfil de acesso irrestrito (`full`) não é oferecido;
- cancelamento encerra a árvore do processo.

Evite enviar qualquer segredo diretamente pelo Telegram.

---

# Persistência

Atualmente:

| Informação | Persistência |
| --- | --- |
| Configurações do assistente (agente padrão, repositório ativo e modo padrão por usuário) | `~/.dante/settings.json` |
| Repositórios cadastrados | `~/.dante/repositories.json` |
| Perfis de ambiente | `~/.dante/repositories.json` |
| Valores de bindings secretos | não são persistidos |
| Workspace geral | `~/.dante/workspaces/general` |
| Conta Google (refresh token cifrado) | `~/.dante/google/` |
| Planilhas cadastradas e auditoria de escritas | `~/.dante/planilhas/` |
| Jobs | somente memória |
| Histórico de jobs | somente memória |
| Sessões interativas, turnos, filas e solicitações pendentes | somente memória (perdidas ao reiniciar o Worker) |
| Saídas recentes para `/resend` | somente memória |
| Imagens recebidas | `~/.dante/attachments/<usuário>/` enquanto pendentes e até o fim da sessão ou do job que as usa; registro somente em memória |
| Arquivos enviados ao Telegram | cópia em `~/.dante/artifacts/<usuário>/` enquanto o registro de entrega existe; registro somente em memória, cópias apagadas ao reiniciar |

A seleção de modelo é independente por usuário e agente:

```text
/model                        consulta as preferências de Claude e Codex
/model claude                 lista modelos oferecidos pelo Claude instalado
/model codex                  lista modelos oferecidos pelo Codex instalado
/model claude <modelo>        escolhe um modelo da lista
/model codex default          volta ao padrão da CLI
/session start claude model=<modelo>    override só para essa sessão
/session start codex model=default      usa o padrão da CLI nessa sessão
```

O modelo fica fixo durante toda a sessão e aparece em `/status` e `/session list`.
Mudar `/model` afeta as próximas conversas e execuções one-shot: `/claude` usa a
preferência de Claude; `/codex`, a de Codex. O override de `/session start` não altera
a preferência salva. Sem escolha, nenhum modelo é passado e a CLI usa seu padrão;
quando o Codex informa esse modelo, `/status` também mostra o nome reportado.

O catálogo vem das próprias CLIs, sem iniciar um turno: `initialize` do Claude e
`model/list` do Codex. Respostas válidas ficam em cache por até dez minutos. Modelos
inválidos, de outro agente ou indisponíveis são recusados antes da execução. Se uma
atualização da CLI remover um modelo salvo, novas execuções são recusadas após a
renovação do catálogo: escolha outro modelo listado ou use `/model <agente> default`.
Não há troca silenciosa para outro modelo. Se a consulta à CLI falhar, a seleção
explícita é recusada; voltar a `default` continua disponível sem consultar o catálogo.

O esforço de raciocínio também é independente por usuário e agente:

```text
/effort                              consulta preferências e opções por modelo
/effort claude                       lista os níveis do modelo escolhido para Claude
/effort codex <nível>                 escolhe um nível oferecido pelo Codex
/effort claude default               remove a preferência e usa o padrão nativo
/session start claude model=<modelo> effort=<nível>   override só para a sessão
/session start codex effort=default   ignora a preferência de esforço nesta sessão
```

Os nomes e o suporte vêm do catálogo da CLI instalada, por modelo; não há tradução
ou equivalência de níveis entre Claude e Codex. Sem modelo escolhido, a validação usa
o modelo que o catálogo identifica como padrão. Se não for possível identificá-lo,
escolha um modelo com `/model` antes de escolher esforço. Modelos sem suporte não
oferecem níveis explícitos. Ausência de escolha ou `default` omite o parâmetro de
esforço e conserva o padrão nativo da CLI.

O esforço fica fixo na sessão e aparece em `/status` e `/session list`. Alterar
`/effort` só afeta novas sessões e jobs one-shot: `/claude` e `/codex` usam a preferência
do agente nomeado. O override não muda a preferência persistida. Permissões e modo
`manual|auto|plan` continuam independentes; esforço não concede acesso adicional.

A combinação modelo × esforço é validada antes de iniciar a execução. Se mudar o
modelo ou atualizar a CLI tornar o esforço salvo incompatível, novas execuções são
recusadas após a renovação do catálogo, sem conversão silenciosa: escolha outro nível
ou `/effort <agente> default`. Falha na consulta também recusa esforço explícito;
voltar a `default` funciona sem consultar a CLI. Sessões existentes mantêm seu esforço.

`~/.dante/settings.json` guarda apenas preferências, nunca tokens ou segredos:

```json
{
  "DefaultAgent": "Claude",
  "ActiveRepositories": {
    "123456789": "@fitness_backend"
  },
  "SessionModes": {
    "123456789": "auto"
  },
  "Models": {
    "123456789": {
      "Claude": "opus"
    }
  },
  "Efforts": {
    "123456789": {
      "Claude": "high"
    }
  }
}
```

Enquanto o arquivo não existe, o agente padrão é **Claude**; o arquivo é criado na
primeira alteração, com escrita atômica. `DefaultAgent` aceita somente `Claude` ou
`Codex`; `ActiveRepositories` associa Telegram User IDs a aliases; `SessionModes`, quando
existe, associa Telegram User IDs ao modo padrão (`manual`, `auto` ou `plan`).
`Models` associa cada usuário às preferências separadas de `Claude` e `Codex`; ausência
da entrada significa padrão da CLI. `Efforts` guarda os níveis escolhidos no mesmo
formato por usuário e agente. A carga valida a sintaxe; a disponibilidade é
conferida no catálogo ao selecionar e ao iniciar uma execução. Arquivo corrompido
ou com valor desconhecido impede o Worker de iniciar com erro claro, em vez de
escolher um agente por conta própria.

---

# Arquitetura atual

```text
Telegram
   ↓
TelegramPollingService
   ↓
Command Parser
   ├──────────────→ RepositoryRegistry
   │                   ↓
   │              Repository Mode
   │
   └──────────────→ GeneralWorkspace
                       ↓
                  General Mode

Context resolvido
   ├─ mensagem comum ──→ SessionRegistry
   │                        ↓
   │                   ClaudeSessionDriver (stream-json) / CodexSessionDriver (app-server)
   │                        ↓
   │                   InteractiveAgentProcess (um processo vivo por sessão)
   │                        ↓ eventos
   │                   TelegramDeliveryService → Telegram
   │
   └─ /claude, /codex ──→ JobRegistry
                            ↓
                       ClaudeRunner / CodexRunner
                            ↓
                       AgentProcessExecutor
                            ↓
                       Claude Code / Codex CLI
```

Responsabilidades principais:

- **TelegramPollingService** — recebe comandos e responde ao Telegram;
- **TelegramUserAuthorizer** — controla usuários permitidos;
- **RepositoryRegistry** — mantém aliases, paths e ambientes dos projetos;
- **GeneralWorkspace** — fornece o workspace neutro;
- **SessionRegistry** — sessões interativas por usuário: dono, contexto fixo, turnos, fila e solicitações;
- **ClaudeSessionDriver / CodexSessionDriver** — traduzem os protocolos estruturados das CLIs em eventos neutros;
- **TelegramDeliveryService** — agrupa, redige e entrega eventos e resultados, com retry e `/resend`;
- **JobRegistry** — controla estado, contexto e cancelamento dos jobs;
- **ClaudeRunner / CodexRunner** — definem como cada CLI é iniciada;
- **AgentProcessExecutor** — executa processos sem shell e captura stdout/stderr.

---

# Limitações atuais

Ainda não fazem parte do projeto:

- worktrees automáticos por issue (existe só a worktree por tarefa de escrita, `/tarefa … escrever`);
- seleção automática de issues pelo D.A.N.T.E.;
- fluxo automático issue → implementação → review → merge;
- handoff automático entre Claude, Codex e Tech Lead;
- fila persistente;
- persistência de jobs em banco de dados;
- execução concorrente de escritas (o limite global de worktrees é 1 até a ativação autorizada da AD-63);
- comando `/ask` com agente padrão;
- sessões interativas persistentes: reiniciar o Worker encerra as conversas;
- botões inline para aprovação (os comandos textuais estão disponíveis);
- perfil de acesso irrestrito (`full`);
- pergunta do Codex ao usuário (input) fora do perfil `plan`, por limitação do `app-server`;
- áudio e vídeo chegam ao agente só como transcrição e quadros amostrados, nunca como o arquivo original; imagens
  geradas só são enviadas sozinhas nas sessões do Codex; `/vitrine` monta imagens a partir de prints, sem publicação automática.

Esses pontos são candidatos naturais para os próximos MVPs.

---

# Desenvolvimento

Build:

```bash
dotnet build Dante.sln
```

Testes:

```bash
dotnet test Dante.sln
```

Executar Worker:

```bash
dotnet run --project src/Dante.Worker
```

Configurações locais e segredos não devem ser versionados.

## Desenvolvimento com agentes

Claude Code, Codex e desenvolvedores humanos seguem o mesmo
[contrato de desenvolvimento](docs/development/agent-contract.md). `CLAUDE.md` e
`AGENTS.md` são adaptadores finos que apontam para ele. O contexto persistente do
projeto (visão, estado atual, decisões e histórico) está em [`docs/context/`](docs/context/).

### Agent Harness

O Agent Harness é o conjunto de regras e registros que permite a qualquer agente
iniciar, continuar ou revisar uma Issue sem depender do histórico de uma conversa. Tudo
o que o próximo worker precisa vem de fontes persistidas:

| Fonte | O que informa |
| --- | --- |
| Labels `status:*` da Issue | em que fase a Issue está ([backlog](docs/development/backlog.md)) |
| Comentários `## TURNO ASSUMIDO`, `## HANDOFF`, `## TURNO FINALIZADO` na Issue | quem está no turno, branch, checkpoint, próximos passos e Decision Locks ([turnos](docs/development/handoff.md)) |
| Comentários `## REVIEW` no PR | veredito e correções solicitadas ([review](docs/development/review.md)) |
| Git e testes | o estado real do código — vence qualquer registro divergente |

Regra fixa: `1 Issue → 1 branch → 1 PR`, quantos turnos e agentes forem necessários.

#### Iniciar trabalho

Trabalho novo só sai de Issues `status:ready` que não sejam Epic nem tenham dependência
aberta:

```bash
gh issue list --state open --label status:ready
gh issue edit <numero> --remove-label status:ready --add-label status:in-progress
git switch -c <prefixo>/issue-<numero>-<slug>
gh issue comment <numero> --body-file <claim>   # ## TURNO ASSUMIDO, antes de alterar arquivos
```

Depois: baseline (`dotnet build` + `dotnet test`), implementação dentro do escopo,
validação e staging seletivo, conforme o [contrato](docs/development/agent-contract.md).

#### Continuar trabalho

Para uma Issue `status:in-progress`, use a skill `$continuar-turno`: ela recupera o
[handoff](docs/development/handoff.md#continuar-turno) nos comentários da Issue,
confirma ownership, branch e PR, compara o checkpoint com o Git e publica um novo
`## TURNO ASSUMIDO` antes de qualquer alteração. Se não houver handoff confiável, siga
o [RECOVERY MODE](docs/development/handoff.md#recovery-mode) preservando o trabalho
recebido. Em `status:review`, só continue se o PR pedir correção; use a mesma branch e
o mesmo PR.

#### Encerrar trabalho

Use a skill `$encerrar-turno` e registre a validação real. Se o trabalho estiver
inacabado, faça checkpoint e push, depois publique `## HANDOFF` na Issue. Se a
implementação estiver concluída, abra o PR, mova a Issue para `status:review` e publique
`## TURNO FINALIZADO` na Issue. Os [registros de turno](docs/development/handoff.md#onde-vivem-os-registros)
ficam nos comentários da Issue, nunca em arquivos do repositório.

## Host HTTP opcional

`Dante.WebApi` inicia independentemente do Worker, sem configurar Telegram ou banco:

```bash
dotnet run --project src/Dante.WebApi -- --urls http://127.0.0.1:5080
curl http://127.0.0.1:5080/health
```

Health operacional do host retorna `{"estado":"saudavel"}`. OpenAPI em
`/openapi/v1.json` está disponível apenas em Development. O host ainda não oferece
endpoints funcionais do Brain. Veja [operação e contratos HTTP](docs/maintainer/WEBAPI.md).


## Planilhas (Google Sheets e XLSX no Drive)

O D.A.N.T.E. dá aos agentes ferramentas genéricas para ler, localizar e editar planilhas que
você cadastrou. Crie um cliente OAuth do tipo "app para computador" no Google Cloud, defina
`Google__ClientId` e `Google__ClientSecret` no ambiente do serviço e reinicie
([passo a passo](docs/development/planilhas.md)). Depois:

```text
/google connect
/planilha add financas https://docs.google.com/spreadsheets/d/<id>/edit gastos da casa
```

Abra o link de `/google connect` no navegador deste computador. Com a conta conectada, novas
conversas entendem pedidos como "quanto gastei em setembro na planilha financas?" ou
"atualize o valor da internet para 119,90". Leituras são automáticas; escritas seguem o modo
da sessão (`manual` pede aprovação) e nunca escolhem sozinhas entre alvos ambíguos.
`/planilhas` lista o cadastro e `/google disconnect` revoga o acesso.

Para um **XLSX que abre no Google Sheets**, habilite também a Google Drive API, configure
`Google__PermitirXlsxNoDrive=true`, reinicie e reconecte com `/google connect`, autorizando o
Drive. Cadastre pelo mesmo link/ID e use as mesmas ferramentas. O arquivo mantém formato
XLSX e ID; números são brutos e fórmulas usam o resultado salvo, sem recálculo local.
Veja [permissões, limites e preservação do arquivo](docs/development/planilhas.md#habilitar-xlsx-existente-no-google-drive).

## Brain por conversa natural

O Brain é opcional: configure `ConnectionStrings__Dante` e aplique `--brain migrate`
antes de iniciar o Worker. [Preparação do banco](docs/brain/LOCAL_STORAGE.md).
A allowlist Telegram continua obrigatória; mensagens não concedem acesso a outros usuários.

No Telegram, diga `criar espaço Pessoal` e depois, por exemplo:

- `o que você sabe sobre Guid?`;
- `já resolvemos algo parecido com deadlock?`;
- `documente como resolvemos isso` (envie ou cite o trecho solicitado);
- `essa informação está errada`, `invalide a segunda`, `de onde veio essa informação?`.

Captura prepara um candidato; diga `confirmar` para consolidar ou `cancelar`.
Correções/invalidações/relações exigem alvo claro e confirmação. Use `listar espaços`,
`usar espaço Nome`, `usar projeto Nome` ou `usar sem projeto`; não é necessário informar
IDs nem editar o banco. `/brain ajuda` mostra exemplos. [Regras e limites](docs/development/conversa-brain.md).

Com um espaço selecionado, as mensagens comuns às sessões levam automaticamente o contexto
relevante do Brain: completo na primeira mensagem de cada conversa e, depois, só o que for
novo. Registre o estado do trabalho com `atualize o contexto de trabalho: objetivo: ...;
próximo passo: ...` e veja-o com `mostre o contexto de trabalho`; uma sessão nova, com
Claude ou Codex, retoma a partir dele sem o histórico anterior. `/clear` e `/compact` não
alteram o Brain, e `/status` mostra o escopo e o contexto enviado.
[Continuidade](docs/development/continuidade-brain.md).

`métricas do Brain` resume, sem conteúdo, o contexto enviado nas retomadas contra o
histórico das conversas anteriores do mesmo escopo; registre a qualidade com
`avalie a retomada: repetições: 0; concluída: sim; relevantes: 3`.
[Métricas](docs/development/metricas-brain.md).

### Brain por ferramentas dos agentes

Sessões Claude/Codex iniciadas com Brain acessível e espaço/projeto autorizado recebem
`dante_brain` (#226), junto das planilhas quando conectadas. Selecione `usar espaço
Desenvolvimento` e `usar projeto D.A.N.T.E.`, inicie uma sessão e peça, por exemplo:
“Registre estes conhecimentos separadamente, preserve título/conteúdo/tags, verifique
possíveis duplicidades e sugira relações”. O agente cria candidatos e apresenta o
resultado. Consolidação, descarte e relações ainda pedem `confirmar` no Telegram;
aprovar uma ferramenta não confirma o conhecimento. Troca de escopo exige nova sessão
para ferramentas MCP. [Ferramentas, segurança e limites](docs/development/brain-mcp.md).
