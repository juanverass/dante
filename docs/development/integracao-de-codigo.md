# Integração de código: leitura, seleção, escrita pelo gateway e plano Sombra (#346, #350, #352, #359)

Integração GitHub da Epic #334, em três incrementos, **todos sem ativação**:

- **leitura e seleção** (#346, [AD-80](../context/ARCHITECTURE_DECISIONS.md#ad-80--porta-neutra-somente-leitura-de-código-github-app-dedicada-e-seleção-de-candidatas-por-política-externa-com-hash-346)):
  o D.A.N.T.E. lê repositório, Issues, histórico de labels e PRs do GitHub e seleciona as Issues candidatas da esteira;
- **escrita** (#350, [AD-82](../context/ARCHITECTURE_DECISIONS.md#ad-82--mutações-no-github-como-ações-protegidas-da-ad-72-por-porta-de-escrita-separada-e-git-fechado-do-host-350)):
  claim, publicação de branch, abertura de PR e comentário de revisão, cada um como ação protegida do gateway da AD-72,
  com aprovação humana do hash. Ver [Escrita pelo gateway](#escrita-pelo-gateway-350);
- **consumidor pelo Telegram** (#352, [AD-83](../context/ARCHITECTURE_DECISIONS.md#ad-83--consumidor-das-mutações-github-pelo-dono-no-telegram-execução-explícita-e-transição-para-revisão-por-ação-protegida-352)):
  o dono pede as mutações por `/github`, aprova o hash em `/acoes`, e o consumidor confiável executa a aprovada uma vez;
  a transição `status:in-progress → status:review` vira a quinta ação protegida. Ver
  [Pedido e execução pelo Telegram](#pedido-e-execução-pelo-telegram-352).

- **plano Sombra** (#359, [AD-85](../context/ARCHITECTURE_DECISIONS.md#ad-85--plano-sombra-da-esteira-composição-somente-leitura-da-seleção-do-grupo-das-cotas-e-do-ci-com-gates-explícitos-359)):
  o primeiro ensaio integrado da esteira, só por leitura: da seleção ao plano auditável de agentes, revisão, cotas,
  mutações e CI, com os gates da execução supervisionada. Ver [Plano Sombra da esteira](#plano-sombra-da-esteira-359).

A seleção não tem chamador; o plano tem um, somente leitura: a CLI `dante esteira plano` em modo local (#361,
[guia](cli.md)). Nenhuma conexão do host tem escrita: no homelab, um pedido por `/github` lê e é recusado com o motivo, e
nenhuma execução escreve.

## Onde vive

| Camada | Código |
| --- | --- |
| Application | `IntegracaoDeCodigo/{Contratos, Portas, CasosDeUso, Validacao}`, `SelecaoDeCandidatasAppService` |
| Infrastructure | `IntegracaoDeCodigo/{ProvedorDeCodigoGitHub, MapeamentoDeCodigoDoGitHub, TokensDeInstalacaoDoGitHubApp, ConexoesDeCodigoAutorizadas, RepositoriosDeCodigoConfigurados, PoliticasDaEsteiraEmArquivo}` |
| Consumidor (#352) | Application: `Execucoes/ConsumidorDeAcoesAprovadas`; Worker: `Telegram/{TelegramGitHub, TelegramAprovacoesDeAcao}` |
| Escrita (#350) | Application: `IntegracaoDeCodigo/{MutacoesDeCodigoAppService, ComandosDaAprovacao}`, `Contratos/MutacoesDeCodigo.cs`, `Portas/{IMutacoesDeCodigo, IConferenciaDeMutacaoAutorizada, IInspecaoDePublicacao}`; Infrastructure: `IntegracaoDeCodigo/{MutacoesDeCodigoGitHub, PublicacaoDeBranchesGit}` |
| Plano Sombra (#359) | Application: `IntegracaoDeCodigo/{PlanoDaEsteiraAppService, IPlanoDaEsteiraAppService}`, `Contratos/{PlanoDaEsteiraDto, PedidoDoPlanoDaEsteiraDto, GateDaEsteira*, EtapaPrevistaDto, AgenteDoPlanoDto, IssueDoPlanoDto, …}`, `Execucoes/LeituraDeCotaDoAgente` |
| Consumidor do plano (#361) | `src/Dante.Cli` (`dante esteira plano`, modo local); ver [CLI do D.A.N.T.E.](cli.md) |
| Composição | `Composicao/IntegracaoDeCodigoServiceCollectionExtensions.cs`, `Composicao/ServicosDeIntegracaoDeCodigo.cs` |
| Testes | `ProvedorDeCodigoGitHubTests` (adapter e seleção contra GitHub simulado), `IntegracaoDeCodigoTests`, `MutacoesDeCodigoGitHubTests` e `MutacoesDeCodigoPostgreSqlTests` (escrita), `MutacoesDeCodigoPostgreSqlTests.Telegram` (consumidor, #352) e `PlanoDaEsteiraPostgreSqlTests` (plano Sombra, #359) |

A porta (`IProvedorDeCodigo`) é separada da porta de CI (AD-76): conexões, credencial e erros próprios. O transporte
HTTP é o mesmo (`ClienteDaApiDoGitHub`: só GET, timeout, repetição com backoff e jitter, 403 de limite de taxa
separado do de permissão, sem seguir redirect).

## Credencial: GitHub App dedicada, nunca token pessoal

Cada conexão é **uma instalação de GitHub App** (Epic #334 D4). Não há caminho por `gh`, `GITHUB_TOKEN`, `GH_TOKEN`,
token clássico ou fine-grained: a referência só aceita `secret://host/DANTE_GITHUB_APP_<NOME>`.

```text
IntegracaoDeCodigo__Conexoes__<id>__AppId        = <ID numérico da App>
IntegracaoDeCodigo__Conexoes__<id>__Instalacao   = <ID numérico da instalação>
IntegracaoDeCodigo__Conexoes__<id>__ChavePrivada = secret://host/DANTE_GITHUB_APP_<NOME>
IntegracaoDeCodigo__Conexoes__<id>__Repositorios = @alias1,@alias2
IntegracaoDeCodigo__Conexoes__<id>__Escrita      = (opcional, #350) reivindicar_issue,publicar_branch,abrir_pull_request,comentar_revisao,encaminhar_para_revisao,disparar_ci,atualizar_branch
IntegracaoDeCodigo__DiretorioDasPoliticas        = /caminho/absoluto/fora/de/repositorios   (padrão ~/.dante/esteira)
```

A variável `DANTE_GITHUB_APP_<NOME>` guarda a chave privada da App em PEM, ou em PEM codificado em base64 numa linha
(para caber num arquivo de ambiente). Ela:

- é lida só na hora da chamada, depois de conferidos conexão, alias e cadastro;
- assina um JWT RS256 de 9 minutos (`iss` = App ID), trocado por um **token de instalação**. O pedido de troca pede só
  leitura (`metadata`, `issues`, `pull_requests`, `contents`) e só o repositório consultado. A resposta é conferida, e
  permissão além de leitura, seleção `all` ou outro repositório descartam o token;
- nunca chega a Claude ou Codex: o lançamento dos agentes remove `DANTE_GITHUB_APP*` do ambiente, herdado ou passado,
  e o cadastro recusa `/repo env bind` dessa variável. Um catálogo editado à mão é recusado na resolução.

O token de instalação fica só em memória, por conexão, instalação e repositório, até 5 minutos antes de expirar. Um
401 o descarta. A troca do JWT é o **único** `POST` do adapter de leitura e não altera nada no repositório. A escrita
(#350) pede outros tokens, dedicados e revogados ao fim; o de leitura nunca escreve.

Sem seção `IntegracaoDeCodigo:Conexoes`, o adapter existe e responde `NaoConfigurado` sem rede. Configuração
malformada impede a composição, como na porta de CI.

## Permissões mínimas da GitHub App

App **dedicada**, instalada só nos repositórios selecionados (nunca "All repositories"), sem webhook e sem permissão de
organização ou de conta.

| Permissão de repositório | Nível | Para quê |
| --- | --- | --- |
| Metadata | Read-only | obrigatória; ID, nome e branch padrão |
| Issues | Read-only | listar Issues abertas, reler uma Issue e ler o histórico de labels (`issues/{n}/events`) |
| Pull requests | Read-only | ler um PR (head e base SHA) |
| Contents | Read-only | SHA atual da branch padrão (`git/ref/heads/{branch}`) |

Nada de `Workflows`, `Administration`, `Actions`, `Checks` ou `Secrets`. A leitura de CI continua na conexão própria
da porta de CI (AD-76). A escrita da #350 precisa, na instalação futura, de `Issues: write`, `Pull requests: write` e
`Contents: write` (tabela em [Escrita pelo gateway](#escrita-pelo-gateway-350)); mesmo com elas, o token de leitura
continua rebaixado a leitura, e cada mutação pede só a permissão dela. Se a App não tiver as permissões pedidas, a
emissão responde `SemPermissao` (422), sem leitura nem escrita.

`Contents: read` está na tabela pela rota `git/ref` (documentação do GitHub para "Get a reference"). Ela deve ser
confirmada na primeira instalação real. Sem ela, a seleção falha fechada (`SemPermissao`) e nunca usa outra base.

## Política da esteira

Um arquivo por repositório, `<alias sem @>.json`, no diretório das políticas do host:

```json
{
  "versao": 1,
  "repositorio": "dono/repo",
  "labelsExigidas": ["status:ready", "esteira:autorizada"],
  "labelsBloqueantes": ["type:epic"],
  "autorizadores": [123456],
  "maximoDeCandidatasAvaliadas": 20
}
```

- `status:ready` é sempre exigida e `type:epic` é sempre bloqueante. A política só **acrescenta** labels; outra
  `status:*` não pode ser exigida.
- `esteira:autorizada` é opcional (AD-154). Com ela na lista, cada Issue precisa das duas labels; sem ela, `status:ready` basta, que é
  o que a operação permanente espera. Para deixar uma Issue pronta fora da fila, use uma label sua em `labelsBloqueantes`.
- `autorizadores` são **IDs numéricos** de contas humanas (`gh api users/<login> --jq .id`), nunca logins, que podem
  ser renomeados.
- O hash é o SHA-256 dos bytes lidos. Versão e hash vão em toda seleção e na identidade de cada candidata.
- O arquivo é recusado (`NaoConfigurado`) se estiver ausente, for link simbólico, passar de 64 KiB, tiver campo
  desconhecido ou repetido, ou não cumprir os mínimos acima. O mesmo vale para um diretório dentro de um repositório
  cadastrado ou com `.git` em algum ancestral (checkout ou worktree). Assim, quem trabalha num repositório nunca muda
  a própria política.

## Seleção de candidatas

`ISelecaoDeCandidatasAppService.SelecionarAsync("@alias")`, sempre nesta ordem e só com leitura:

1. política do alias, com hash;
2. identidade do alias: o `dono/repo` do cadastro e a **única** conexão que o libera. Ela precisa ser o repositório da
   política;
3. o repositório no GitHub, com ID confirmado e o SHA atual da branch padrão. Essa é a **base de origem**, nunca o HEAD
   do checkout local;
4. as Issues abertas com as labels exigidas, paginadas até o limite. Uma lista incompleta encerra como `Incompleta`,
   sem avaliar nada;
5. cada Issue nomeada, por prioridade da política (`prioridades`, labels da mais alta para a mais baixa, opcional) e depois
   por número crescente, até `maximoDeCandidatasAvaliadas`. A lista só nomeia: a decisão
   usa a **releitura** individual. Na releitura:
   - os PRs da lista são ignorados;
   - a Issue precisa continuar aberta e com o mesmo ID;
   - as labels precisam conter todas as exigidas, nenhuma bloqueante e **exatamente uma** `status:*`;
   - as dependências precisam ter sido declaradas pela gramática fechada abaixo;
   - no histórico de labels **completo**, a última aplicação de `status:ready`, e a de `esteira:autorizada` quando exigida, têm de ser de
     um autorizador da política, numa conta do tipo usuário (App, bot, organização e conta apagada não contam), **sem
     GitHub App delegada** (#371, AD-91): `performed_via_github_app` nulo. Uma App agindo em nome do autorizador
     (`AutorizacaoDelegadaPorApp`) ou um evento sem esse campo (`ProvenienciaDaAutorizacaoIndeterminada`) não
     autorizam. A label só seleciona: interface, CLI `gh` e tokens da mesma conta chegam iguais, e a autorização
     humana verificável da execução é a aprovação do claim no gateway (AD-72);
   - cada dependência precisa estar concluída: Issue fechada como `completed` ou PR mesclado.

| Situação | Quando | `Proxima` |
| --- | --- | --- |
| `Concluida` | tudo lido e avaliado por inteiro | a primeira candidata, se houver |
| `Incompleta` | lista ou histórico além do limite, ou Issues além de `maximoDeCandidatasAvaliadas` | nenhuma |
| `Falhou` | qualquer falha do provedor, resposta incoerente ou configuração ausente | nenhuma |

Uma falha transitória nunca pula uma Issue: pular trocaria a ordem. Por isso qualquer falha do provedor encerra a
seleção inteira. A exceção é `NaoEncontrado` de um item, que é fato sobre ele (Issue transferida ou apagada,
dependência inexistente).

### Dependências

Gramática fechada sobre a seção `## Dependências` ou `### Dependências` (o formulário de Issue gera a segunda), como
pede o [backlog](backlog.md#dependências). O corpo é texto não confiável: daqui só saem números.

| Corpo | Resultado |
| --- | --- |
| sem a seção, ou seção vazia | `DependenciasNaoDeclaradas` |
| só `Nenhuma` / `Nenhuma.` | sem dependências |
| `#N`, `dono/repo#N` ou link `github.com/dono/repo/(issues\|pull)/N` do próprio repositório | dependências declaradas (toda referência na seção conta, mesmo no meio de uma frase) |
| referência a outro repositório | `DependenciaExterna` (esta porta não confere) |
| texto sem referência que não seja só "Nenhuma", seção repetida, `#0` ou número fora da faixa | `DependenciasAmbiguas` |
| a própria Issue | `AutoDependencia` |
| mais de 20 | `DependenciasDemais` |

## Falhas

| Motivo | Quando |
| --- | --- |
| `NaoConfigurado` | sem conexão, chave, cadastro, nome no GitHub ou política; chave inválida ou < 2048 bits; instalação inexistente |
| `NaoAutorizado` | conexão, alias ou repositório não conferem; a política é de outro repositório; o GitHub recusou a App ou o token (401) |
| `SemPermissao` | 403 sem sinal de limite de taxa; App sem as permissões mínimas ou sem o repositório (422 na emissão) |
| `NaoEncontrado` | 404/410; redirect de um item (Issue transferida) |
| `LimiteDeTaxa` | 429 ou 403 com cota zerada/`Retry-After` acima da espera máxima, com `RepetirApos` |
| `Indisponivel` | timeout, rede ou 5xx depois das tentativas; outros 4xx |
| `Incompleto` | paginação no limite (aparece como `SituacaoDaSelecao.Incompleta`) |
| `Inconsistente` | resposta de outro repositório, item ou ID; URL fora da página oficial; campo ausente ou de outro tipo; JSON inválido, profundo ou grande demais; redirect do repositório (renomeado ou transferido); token com permissão além de leitura |

As mensagens não trazem token, chave, cabeçalho, URL da API nem corpo de resposta.

## Dados não confiáveis

Título, corpo, labels, logins e mensagens de erro do GitHub são dados escritos por terceiros:

- o título é sanitizado (sem sequências de terminal, controles, invisíveis ou direção bidirecional). Uma linha com
  credencial aparente é redigida, e o resultado sai numa linha só, de até 256 caracteres;
- o corpo não sai na candidata: dele só saem números de dependência. Um comentário HTML com "instruções" dentro da
  seção torna a declaração ambígua ou vira só mais uma referência, nunca uma ordem;
- labels são comparadas de forma exata. `status:ready` seguida de um caractere invisível não é `status:ready`, e label
  com controle invalida a resposta;
- quem abriu a Issue não autoriza nada. Só o histórico de labels, por ID de conta humana listada na política.

## Escrita pelo gateway (#350)

Toda mutação no GitHub é uma ação protegida da AD-72: o dono da execução raiz pede, vê o resumo e o hash em `/acoes`,
aprova uma vez, e o D.A.N.T.E. executa exatamente aquele payload uma vez. Não existe autorização prévia nesta etapa, e
nenhum agente pede, aprova ou executa: as ações não são ferramentas de sessão, e Claude e Codex nunca recebem
`DANTE_GITHUB_APP_*`, token ou `SSH_AUTH_SOCK` (AD-81).

| Ação | Pedido (`IMutacoesDeCodigoAppService`) | Conferido de novo na execução | Efeito | Token |
| --- | --- | --- | --- | --- |
| `github.reivindicar_issue` | `SolicitarReivindicacaoAsync(dono, execução, @alias, issue)` | a Issue é hoje a candidata da seleção (todos os gates), mesmo ID, mesma base SHA, mesma política (versão e hash) | `status:ready` → `status:in-progress` e um comentário do D.A.N.T.E. | `issues: write` |
| `github.publicar_branch` | `SolicitarPublicacaoAsync(…, issue, "dante/…")` | branch local no mesmo commit, inspeção sobre a base aprovada, Issue aberta e `status:in-progress` | push da branch nova, sem `--force` | `contents: write` |
| `github.abrir_pull_request` | `SolicitarPullRequestAsync(…, issue, "dante/…", título?)` | branch remota no commit aprovado, Issue aberta, reivindicada e com o mesmo ID | PR para a branch padrão, `Closes #n`, sem merge | `pull_requests: write`, `contents: read` |
| `github.comentar_revisao` | `SolicitarComentarioDeRevisaoAsync(…, pr, texto)` | PR aberta, do próprio repositório, mesmo ID e **mesmo head** | um comentário na PR | `pull_requests: write` |
| `github.encaminhar_para_revisao` (#352) | `SolicitarEncaminhamentoParaRevisaoAsync(…, issue, pr)` | Issue aberta e em `status:in-progress`; PR aberta, mesmo ID e **mesmo head**; a abertura que criou essa PR (#416: não `Já aplicada`, mesmo número) `Executada` no ledger da mesma execução, para a mesma Issue e a mesma branch | `status:in-progress` → `status:review` e um comentário do D.A.N.T.E. | `issues: write`, `pull_requests: read` |
| `github.atualizar_branch` (#416) | `SolicitarAtualizacaoAsync(…, issue, pr, "dante/…")` | PR criada pelo D.A.N.T.E. (prova no ledger), aberta, mesmo ID, da mesma branch para a padrão; branch remota e head da PR **no head esperado**; commit da entrega revisada; inspeção do avanço de novo | push do commit novo na branch da PR, condicionado ao head esperado, só em avanço direto, sem `--force` | `contents: write`, `pull_requests: read` |
| `github.disparar_ci` (#417) | `SolicitarDisparoDeCiAsync(…, pr)` | disparo declarado no host para o alias (workflow e começo da branch); PR criada pelo D.A.N.T.E. (prova no ledger, com a base), aberta, do próprio repositório, mesmo ID, **mesma branch e mesmo head**, e esse head é o último commit publicado na cadeia (publicação e avanços), cumprido (`Executada`, ou `Incerta` com o efeito comprovado); nenhum outro disparo desta execução para o mesmo head; uma lista de execuções do workflow no head comprovadamente vazia, a PR relida no mesmo head e a ref da branch no mesmo head como última leitura antes do disparo | `workflow_dispatch` do workflow declarado na branch da PR | `actions: write`, `contents: read`, `pull_requests: read` |

Todas pedem também `metadata: read`. A execução da aprovada é `ExecutarAprovadaAsync(dono, id)`, chamada pelo
consumidor confiável (#352).

**Antes de qualquer rede**, o adapter de escrita confere no ledger que o pedido está `EmExecucao`, é da ação, tem o hash e
que cada parâmetro do comando é o do payload gravado. Depois confere a conexão (que precisa listar a operação em
`Escrita`) e o cadastro, e só então pede o token dedicado: exatamente as permissões da tabela, só o repositório, fora do
cache. A emissão é conferida (permissão não pedida, nível acima do pedido ou outro repositório descartam o token), e o
token é revogado ao fim (`DELETE /installation/token`).

**Escrita sem resposta nunca é repetida.** Tempo limite, rede ou 5xx levam à releitura, e o desfecho é o estado relido:

| Desfecho do adapter | No gateway | Quando |
| --- | --- | --- |
| aplicada / já aplicada | `Executada` | o estado relido é o pedido (o efeito já existia: mesma branch no mesmo commit, PR aberta da branch no head, marcador num comentário da App) |
| recusada | `Falhou` (sem efeito) | conferência, permissão, conflito, 4xx ou releitura que comprova que nada mudou |
| incerta | `Incerto` (terminal) | a escrita pode ter tido efeito e a releitura não decidiu, ou o claim ficou com dois status |

O claim acrescenta `status:in-progress` **antes** de remover `status:ready`: uma queda no meio deixa dois status, e
nenhuma seleção escolhe a Issue. O marcador `<!-- dante:acao:<hash> -->` só conta em comentário feito pela própria App
(`performed_via_github_app`), então um texto copiado por outra pessoa não engana a idempotência.

### Publicação de branch

A CLI deixa as alterações na worktree, sem credencial nem push (AD-71); o commit local é a entrega da AD-72. O push é do
host, pelo Git fechado (`PublicacaoDeBranchesGit`):

- **inspeção** sobre objetos, no pedido e de novo antes do push: a base (SHA da branch padrão lido no GitHub no pedido)
  existe localmente e é ancestral do commit; o histórico é linear; até 100 commits e 1000 arquivos; e nenhum commit do
  intervalo toca submódulo ou `.gitmodules`, link simbólico, componente `.git`, `.github/workflows/` ou
  `.github/actions/`;
- **isolamento**: o push roda num repositório bare temporário e privado que enxerga os objetos do repositório
  cadastrado por `alternates`. Configuração e hooks do repositório de trabalho não chegam ao push; sistema e global
  estão desligados; o ambiente é montado do zero; só `https`, sem redirect, sem credential helper;
- **comando**: `push --porcelain --no-verify <url> <commit>:refs/heads/dante/…`, nunca `--force`, `+`, deleção ou
  outra branch;
- **credencial**: cabeçalho de autorização por `GIT_CONFIG_COUNT/KEY/VALUE` do processo, nunca argv, arquivo, URL ou
  log. Enquanto o push roda, um processo do mesmo usuário fora de namespace de PID próprio poderia ler
  `/proc/<pid>/environ`; o token é de minutos, de uma operação e de um repositório, e é revogado logo depois.

A branch remota ausente é criada; no mesmo commit, a publicação já está feita; em outro commit, é recusada.

### Avanço da branch da PR (#416, AD-131)

A correção de uma PR aberta pelo D.A.N.T.E. vai na mesma branch, por um commit novo sobre o anterior. O **head esperado**
vem do ledger da execução, não do GitHub: o commit da publicação executada, seguido pelos avanços executados depois dela.
A Issue está aberta, em `status:in-progress` ou `status:review`.

- **a PR é a que o D.A.N.T.E. criou**: a abertura executada na mesma execução registrou a criação desta PR (o resultado
  `PR #n criada por esta aprovação …`, que o adapter só grava com evidência do provedor: a resposta da criação com o número e o ID da PR
  relida ou, sem ela, a PR criada por esta App com o marcador da aprovação; o marcador sozinho não basta, e prova ilegível
  depois da escrita fica `Incerto`), sobre um commit da cadeia publicada. PR que já existia (`Já aplicada`), PR substituta aberta à mão com o mesmo head ou abertura sobre outro commit
  recusam;
- **o commit é o da entrega revisada**: o commit da branch local é o que uma entrega executada do artefato gravou sobre o
  head esperado. Commit feito por outra via na branch local não vira pedido;
- **commit de outra pessoa**: se a PR ou a branch remota mostram outro commit, o pedido é recusado. Se isso acontece depois
  da aprovação, a remontagem cancela a aprovação com esse aviso ao dono (não o motivo genérico), e nada é enviado;
- **inspeção do avanço**: a mesma da publicação sobre `base..commit`, e o head esperado existe localmente, descende da base
  e é ancestral do commit da branch local, com ao menos um commit novo. Histórico reescrito (amend, rebase) ou divergente é
  recusado antes do push;
- **push condicionado**: o mesmo comando da publicação, com `--force-with-lease=refs/heads/<branch>:<head esperado>`. O
  remoto só troca a ref se ela ainda estiver no head esperado; removida, recuada ou movida entre a releitura e o push, nada
  muda. Não força nada: sem `--force`, sem `+` no refspec, e o host confere antes que o head esperado é ancestral do commit,
  então a única troca possível é o avanço direto. A publicação de branch nova não leva a condição;
- **resposta perdida**: o desfecho é a branch relida. Com o push aceito ou sem resposta, a releitura espera (1 s, 3 s, 6 s)
  enquanto a branch mostra o head antigo; no commit aprovado é `Executada`; com a recusa confirmada é sem efeito; o
  resto, inclusive o head antigo depois das releituras, é `Incerto`. O push nunca é repetido: a esteira confere a branch por até
  10 min, como na publicação (AD-144), e o avanço confirmado entra na cadeia do ledger. Só `[rejected]` e `[remote rejected]`
  são recusa; outro `!` do `--porcelain` (como `[remote failure]`) é sem resposta.

A **entrega incremental** prepara o commit: depois da primeira entrega, um artefato aprovado num gate mais recente gera outra
entrega, com os mesmos parâmetros e a base no último commit entregue, que precisa ser o head publicado na branch. O hash do
artefato continua contra a base da worktree (como o gate o revisa); conteúdo além do revisado recusa sem commit. Repetir o
pedido devolve a entrega existente só quando o artefato do gate mais recente é o da última entrega da cadeia; restaurar
um artefato anterior (A → B → A) gera um commit novo sobre B.

Nada chama o pedido nesta entrega: decidir quando corrigir é da correção supervisionada.

## Pedido e execução pelo Telegram (#352)

O fluxo inteiro é do dono da execução, por comandos dele, e nenhum agente participa:

```text
/github claim E42 @exemplo 7          pede; lê os fatos no GitHub; nada é escrito
        → resumo + hash curto + "/acoes aprovar 1a2b3c4d <hash>"
/acoes  (botão Aprovar <hash>)        aprova o hash exibido e, na mesma decisão, o consumidor executa uma vez
        → "✅ Ação 1a2b3c4d executada: …" | "❌ … não teve efeito" | "⚠️ … ficou incerta e não será repetida"
/acoes estado 1a2b3c4d                consulta o desfecho gravado (inclusive o estado observado de um Incerto)
/acoes executar 1a2b3c4d              só para um pedido já aprovado que não executou (reinício no meio)
```

| Comando | Operação |
| --- | --- |
| `/github claim <E…\|J…> <@alias> <issue>` | `github.reivindicar_issue`, se a Issue for agora a candidata da esteira |
| `/github publicar <E…> <@alias> <issue> <branch dante/…>` | `github.publicar_branch` |
| `/github pr <E…> <@alias> <issue> <branch dante/…> [título]` | `github.abrir_pull_request` |
| `/github revisao <E…> <@alias> <pr> <texto>` | `github.comentar_revisao`, preso ao head atual |
| `/github concluir <E…> <@alias> <issue> <pr>` | `github.encaminhar_para_revisao` |

Garantias:

- **sem payload livre**: argumentos posicionais tipados; só o título e o texto da revisão são texto, viram parâmetros do
  payload e passam pela proteção de segredos;
- **só o dono**: a execução é resolvida entre as do dono (prefixo do tipo conferido), e `/acoes` só mostra, decide,
  executa e consulta os pedidos do próprio usuário;
- **execução só por decisão explícita**: logo depois de aprovar o hash, ou por `/acoes executar`. Listagem, consulta,
  manutenção e comentários no GitHub nunca executam; um pedido pendente não executa;
- **uma vez**: o início gravado sob o `xmin` (CAS do gateway) decide entre cliques repetidos ou simultâneos; executado,
  sem efeito e incerto são terminais;
- **reinício**: aprovado e não iniciado continua aprovado (executa só por `/acoes executar`); em execução vira `Incerto`
  na partida, com o estado relido no GitHub, e não se repete.

### Checklist de operação de teste

Para exercitar o fluxo num ambiente de teste, **nunca no serviço do homelab nem num repositório real sem decisão
humana registrada**:

1. confirmar que é um Worker de teste: banco descartável, `Orquestracao:Habilitada` ligada só nele, outro bot do
   Telegram, e `deploy/systemd/dante.service`, runner e workflows intocados;
2. GitHub de teste: uma App própria instalada só num repositório de teste, chave em `DANTE_GITHUB_APP_<NOME>` do
   ambiente do Worker de teste, política em `~/.dante/esteira/<alias>.json`, e `Escrita` da conexão listando só as
   operações a exercitar;
3. conferir que nenhum agente recebe a credencial (AD-81) e que nenhuma sessão de agente está aberta durante o push
   (risco de `/proc/<pid>/environ` do mesmo UID, AD-82);
4. Issue de teste com `status:ready`, `esteira:autorizada` aplicada por um autorizador listado, sem GitHub App (interface
   web ou CLI `gh`, nunca um conector), e `Nenhuma.` nas dependências; criar uma execução do dono (`/execucoes` mostra o código);
5. `/github claim`, conferir o hash e os parâmetros, aprovar em `/acoes` e conferir no GitHub as labels e o comentário
   com o marcador; `/acoes estado` mostra `executada`;
6. repetir o botão e `/acoes executar`: nenhuma escrita nova;
7. publicar, abrir a PR e `concluir`, aprovando cada hash; conferir `status:review` só depois da última aprovação;
8. registrar na Issue de teste as permissões devolvidas na emissão, `performed_via_github_app` nos comentários e a
   revogação do token, que são pressupostos ainda não confirmados numa App real;
9. ao terminar: remover `Escrita` da conexão, revogar a chave da App de teste e desligar o Worker de teste.

## Plano Sombra da esteira (#359)

Primeiro ensaio integrado da esteira em modo Sombra (dry-run): **o plano é dado, não comando**. O caso de uso
`IPlanoDaEsteiraAppService.PlanejarAsync(new PedidoDoPlanoDaEsteiraDto(alias, grupo, numero, shaBaseEsperado))` é
independente de Telegram, provider e host, e só compõe o que já existe:

| Parte do plano | Fonte (sem regra paralela) |
| --- | --- |
| política (versão e hash), Issue + ID, URL oficial, branch e SHA base do GitHub, labels, dependências, autorizadores, exclusões | `ISelecaoDeCandidatasAppService` (AD-80): `SelecionarAsync` sem número, `ReavaliarAsync` com número |
| grupo, versão e hash; participantes com versão e hash do agente | `ICadastroDeGruposAppService.ResolverParaExecucaoAsync` (AD-69), o mesmo de uma execução nova |
| confinamento de escrita por driver | `ConfinamentoDeEscrita` do host (AD-79) e `ParticipacaoNoRoteiro` |
| quem implementaria | `DecisaoDeContinuidade.Decidir` (AD-84) na primeira fronteira (nenhum ativo, nenhuma troca); sem continuidade, o papel do passo implementar |
| cotas | `LeituraDeCotaDoAgente`, a mesma leitura classificada da continuidade (uma leitura por driver; falha é indeterminada) |
| CI | `IRepositoriosDeCi.Resolver` (AD-77), sem rede |
| mutações | `CatalogoDeAcoes.DoProvedorDeCodigo` (AD-72/82/83): todas `Sempre`, `EfeitoExterno`; o avanço da branch da PR (#416, AD-131) entra no gate, sem etapa prevista |

O que o plano **não** faz, em nenhum caminho: claim, comentário, label, push, branch remota, PR, execução, etapa ou
trabalho na fila, worktree, sessão ou processo de agente, migration, token de escrita (só o token de leitura da AD-80),
start de workflow, pedido de aprovação ou alteração de configuração. Sem App, política, banco, grupo, conexão de CI ou
leitura de cota, o gate respectivo sai `NaoConfigurado` ou `Indeterminado`, **nunca** `Satisfeito`.

A leitura de cota abre, em produção, o processo efêmero da própria CLI que a AD-31 usa para `/uso` e a AD-84 usa em
cada fronteira (sem sessão, sem turno, sem custo de modelo). Não é execução de agente; nos testes, o leitor é falso e
o lançador de processos recusa e conta chamadas. Só acontece quando (a) e (b) não bloqueiam ([AD-92](../context/ARCHITECTURE_DECISIONS.md#ad-92--plano-sombra-só-lê-cota-de-issue-que-a-e-b-deixam-executar-veredito-do-revisor-sem-concessão-na-versão-369)):
com a Issue inelegível o grupo é lido do banco, mas a cota não, e (c)(d) saem `Indeterminado` "cota não lida"; os
testes da #369 usam o leitor real sobre o lançador que conta para provar que nenhum processo é tentado.

### Saída

`PlanoDaEsteiraDto`:

- `Situacao`: `Bloqueado` (algum gate verificável agora não está satisfeito) ou `AguardandoAutorizacaoHumana` (só
  restam os gates de decisão humana ou operacional). Não existe "executável";
- `Selecao`: o resultado inteiro da AD-80; `Issue`: a candidata com a `IdentidadeDaCandidata` (nunca o checkout local);
- `Grupo`, `VersaoDoGrupo`, `HashDoGrupo`, `Agentes` (papel, handle, driver, versão e hash, escrita, passos, se
  implementa na continuidade, origem do confinamento, recusa e cota lida), `Implementador`, `Revisor`;
- `Etapas`: claim → implementar → revisar → (corrigir → revisar, até N rodadas) → aprovação humana do roteiro →
  publicar branch → abrir PR → CI manual no head → comentar revisão → encaminhar para revisão, cada uma com a ação
  protegida e os gates que exige. O merge não é etapa: é sempre humano;
- `Gates` (a–h), `Bloqueadores` (os que bloqueiam), `Riscos`;
- `HashDaIdentidade`: SHA-256 de repositório, conexão, política, branch e SHA base, Issue (número, ID e versão lida),
  grupo e versões dos agentes, sem instantes nem cotas. Consultas repetidas e reinícios sobre o mesmo estado dão o mesmo
  hash; qualquer desses fatos mudando muda o hash.

| Gate | Satisfeito quando | Senão |
| --- | --- | --- |
| (a) `GitHubAppDeLeitura` | a seleção leu o repositório (ID, branch e SHA) pela conexão | falha da AD-80 por motivo: `NaoConfigurado`; limite, indisponível ou incompleto: `Indeterminado`; demais: `Bloqueado` |
| (b) `PoliticaEIssueAutorizada` | seleção `Concluida` com a candidata e, se pedido, o mesmo SHA base | sem candidata ou SHA base diferente: `Bloqueado`; seleção incompleta: `Indeterminado` |
| (c) `AgenteEscritor` | o implementador decidido tem confinamento do host e cota `Disponivel` | sem grupo: `NaoConfigurado`; cota indeterminada ou não lida porque (a)/(b) bloqueiam: `Indeterminado`; recusa ou saturação: `Bloqueado` |
| (d) `RevisorIndependente` | passo de revisão com papel sem escrita, diferente de quem implementa, revisão confinada (Codex) e cota `Disponivel` | idem |
| (e) `CiNoHeadExato` | nunca por leitura: `Pendente` com a conexão de CI do alias | sem conexão: `NaoConfigurado`; alias fora do cadastro ou outro repositório: `Bloqueado` |
| (f) `AprovacaoDeCadaMutacao` | nunca: `Pendente` (o dono aprova o hash de cada mutação) | catálogo sem aprovação `Sempre`: `Bloqueado` |
| (g) `ProtecaoDaCredencialDoPush` | nunca: `Pendente` até a evidência da mitigação do `/proc/<pid>/environ` (AD-82) | — |
| (h) `AutorizacaoOperacional` | nunca: `Pendente` (migrations canônicas, serviço, runner, sandbox, orquestração) | — |

Exemplo (GitHub simulado, grupo `eng` com `dev=codex-dev` implementando e `rev=codex-rev` revisando, cotas a 10%):

```text
Situacao: AguardandoAutorizacaoHumana   Sombra: true
Issue: #7 (ID 7007) dono/app (ID 42) — main @ 1111111111111111111111111111111111111111 — política v1 (hash do arquivo)
Grupo: eng v1 — Implementador: dev (codex-dev, Codex, SandboxDaCli) — Revisor: rev (codex-rev, Codex, somente leitura)
(a) Satisfeito  (b) Satisfeito  (c) Satisfeito  (d) Satisfeito
(e) Pendente    (f) Pendente    (g) Pendente    (h) Pendente
Etapas: 1 github.reivindicar_issue · 2 implementar dev · 3 revisar rev · 4 corrigir dev (1 rodada) · 5 revisar rev ·
        6 aprovação humana · 7 github.publicar_branch · 8 github.abrir_pull_request · 9 CI manual no head ·
        10 github.comentar_revisao · 11 github.encaminhar_para_revisao
```

Sem App no host, o mesmo pedido dá `Bloqueado`, (a) `NaoConfigurado` e (b) `Indeterminado`, sem nenhuma requisição.
Com Claude e Codex saturados, (c) `Bloqueado` com o reset mais próximo. Com o SHA base de um plano anterior em
`ShaBaseEsperado` e a branch padrão tendo andado, (b) `Bloqueado` ("O SHA base mudou") e outro `HashDaIdentidade`.

O consumidor é a CLI (#361): `dante esteira plano --repo <alias> --grupo <grupo> [--issue <n>] [--sha <sha>] [--json]`,
no próprio host, com a configuração de quem executa ([guia](cli.md)). Não há comando no Telegram.

### Dependências para a próxima etapa

Cada item é decisão humana ou operacional com issue própria; o plano mostra qual gate cada um destrava:

1. GitHub App de leitura criada, instalada só no repositório escolhido, chave em `secret://host/DANTE_GITHUB_APP_*`,
   conexão em `IntegracaoDeCodigo:Conexoes` e política em `~/.dante/esteira/<alias>.json` → (a) e (b);
2. grupo Roteiro ativado no banco do Worker que vai planejar (implementador com confinamento do host, revisor Codex
   somente leitura) e leitura de cota funcional dos drivers usados → (c) e (d). A leitura do Claude continua
   experimental (AD-31): sem ela, o Claude nunca é o escritor;
3. consumidor do plano: entregue pela CLI em modo local (#361, AD-86) e remoto (#362, AD-87). Consultá-lo de outra
   máquina exige ativar o endpoint remoto da WebApi e expor o host, com autorização operacional;
4. evidência da proteção da credencial do push (namespace de PID próprio ou equivalente) → (g);
5. autorização operacional para aplicar as migrations pendentes no banco canônico e para ligar orquestração, sandbox
   e o Worker de teste → (h);
6. só depois, uma issue que deixe a esteira pedir as mutações (hoje só o dono pede) e o CI de PR automático, que exige
   runner isolado.

### Checklist do primeiro dogfood supervisionado

Num Worker de teste (nunca o serviço do homelab), com decisão humana registrada na Issue de teste:

1. confirmar o ambiente de teste: banco descartável com as migrations, `Orquestracao:Habilitada` só nele, outro bot,
   `deploy/systemd/dante.service`, runner e workflows intocados;
2. App de leitura do repositório de teste, chave no ambiente do Worker de teste e política com o ID numérico do
   autorizador; **nenhuma** `Escrita` na conexão;
3. Issue de teste com `status:ready`, `esteira:autorizada` aplicadas pelo autorizador sem GitHub App (interface web ou
   CLI `gh`, nunca um conector) e `Nenhuma.` em dependências;
4. agentes e grupo Roteiro cadastrados e ativados pelo hash; conferir `/grupo ver`;
5. gerar o plano duas vezes e conferir: mesmo `HashDaIdentidade`, SHA base igual ao da branch padrão no GitHub, gates
   (a)–(d) satisfeitos, (e)–(h) pendentes, `Etapas` com papéis e agentes esperados;
6. conferir que nada mudou: labels e comentários da Issue, branches remotas, PRs, `orquestracao.*` no banco, nenhum
   processo de agente além do leitor de cota, nenhum workflow iniciado;
7. mover a branch padrão (commit de teste) e refazer o plano com `ShaBaseEsperado`: (b) tem de bloquear;
8. remover `esteira:autorizada`, aplicá-la com outra conta ou por um conector (GitHub App): (b) bloqueia com o motivo;
9. registrar na Issue de teste o plano (JSON), os hashes e o que faltou; desligar o Worker de teste e revogar a chave.

Só depois deste checklist, e com os gates (e)–(h) resolvidos por decisão própria, faz sentido uma execução supervisionada
com as mutações pedidas e aprovadas pelo dono (#352).

## Implantação futura (não feita nestas issues)

Nada abaixo foi executado. Cada passo é operacional e precisa de decisão humana registrada:

1. criar a GitHub App dedicada com as permissões da tabela, sem webhook, e instalá-la só nos repositórios escolhidos;
2. guardar a chave privada numa variável `DANTE_GITHUB_APP_<NOME>` do ambiente do serviço, fora do repositório e com
   permissão restrita ao usuário do serviço;
3. configurar `IntegracaoDeCodigo:Conexoes:<id>` e escrever a política em `~/.dante/esteira/<alias>.json`;
4. só então uma issue própria liga algum consumidor da seleção. Até lá, nada chama o caso de uso;
5. para a escrita (#350): conceder à App `Issues`, `Pull requests` e `Contents` com escrita, listar as operações em
   `IntegracaoDeCodigo:Conexoes:<id>:Escrita` e decidir se leitura e escrita ficam em Apps separadas (segregação de
   perfis). O consumidor pelo Telegram já existe (#352): com isso feito, `/github` e `/acoes` passam a escrever;
6. confirmar numa instalação real: as permissões exatas devolvidas na emissão, `performed_via_github_app` nos
   comentários da App, `Contents: read` na rota `git/ref` e a revogação do token;
7. etapas seguintes, cada uma com issue própria: revisão independente pelo segundo agente, acompanhamento do CI pelo
   head SHA (AD-77), merge protegido e rollback, a esteira pedindo as mutações (hoje só o dono pede; a transição para
   `status:review` já é ação protegida, #352) e a #344.
