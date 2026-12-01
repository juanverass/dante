# Leitura de Issues/PRs e seleção de candidatas (#346)

Primeiro incremento da integração GitHub da Epic #334 ([AD-80](../context/ARCHITECTURE_DECISIONS.md#ad-80--porta-neutra-somente-leitura-de-código-github-app-dedicada-e-seleção-de-candidatas-por-política-externa-com-hash-346)):
o D.A.N.T.E. **lê** repositório, Issues, histórico de labels e PRs do GitHub e **seleciona** as Issues candidatas da
esteira. Nada aqui escreve no GitHub, faz claim, comenta, muda label, inicia agente ou é chamado pelo Worker: a
seleção existe como caso de uso composto, sem nenhum gatilho. Mutação no GitHub será ação protegida do gateway da
AD-72, em issue própria.

## Onde vive

| Camada | Código |
| --- | --- |
| Application | `IntegracaoDeCodigo/{Contratos, Portas, CasosDeUso, Validacao}`, `SelecaoDeCandidatasAppService` |
| Infrastructure | `IntegracaoDeCodigo/{ProvedorDeCodigoGitHub, MapeamentoDeCodigoDoGitHub, TokensDeInstalacaoDoGitHubApp, ConexoesDeCodigoAutorizadas, RepositoriosDeCodigoConfigurados, PoliticasDaEsteiraEmArquivo}` |
| Composição | `Composicao/IntegracaoDeCodigoServiceCollectionExtensions.cs`, `Composicao/ServicosDeIntegracaoDeCodigo.cs` |
| Testes | `ProvedorDeCodigoGitHubTests` (adapter e seleção contra GitHub simulado), `IntegracaoDeCodigoTests` |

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
401 o descarta. A troca do JWT é o **único** `POST` do adapter e não altera nada no repositório.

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

Nada de escrita, `Workflows`, `Administration`, `Actions`, `Checks` ou `Secrets`. A leitura de CI continua na conexão
própria da porta de CI (AD-76). Escrita (`Issues: write` para claim e labels, `Pull requests: write`, `Contents:
write`) só existirá com o gateway de mutação da AD-72, em issue própria, e com a decisão humana correspondente. Mesmo que
a App receba mais do que isso, o token emitido pelo D.A.N.T.E. é rebaixado a leitura. Se a App não tiver essas
permissões, a emissão responde `SemPermissao` (422), sem leitura nenhuma.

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

- `status:ready` e `esteira:autorizada` são sempre exigidas e `type:epic` é sempre bloqueante. A política só
  **acrescenta** labels; outra `status:*` não pode ser exigida.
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
5. cada Issue nomeada, em ordem crescente de número, até `maximoDeCandidatasAvaliadas`. A lista só nomeia: a decisão
   usa a **releitura** individual. Na releitura:
   - os PRs da lista são ignorados;
   - a Issue precisa continuar aberta e com o mesmo ID;
   - as labels precisam conter todas as exigidas, nenhuma bloqueante e **exatamente uma** `status:*`;
   - as dependências precisam ter sido declaradas pela gramática fechada abaixo;
   - no histórico de labels **completo**, a última aplicação de `status:ready` e a de `esteira:autorizada` têm de ser de
     um autorizador da política, numa conta do tipo usuário (App, bot, organização e conta apagada não contam);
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

## Implantação futura (não feita nesta issue)

Nada abaixo foi executado. Cada passo é operacional e precisa de decisão humana registrada:

1. criar a GitHub App dedicada com as permissões da tabela, sem webhook, e instalá-la só nos repositórios escolhidos;
2. guardar a chave privada numa variável `DANTE_GITHUB_APP_<NOME>` do ambiente do serviço, fora do repositório e com
   permissão restrita ao usuário do serviço;
3. configurar `IntegracaoDeCodigo:Conexoes:<id>` e escrever a política em `~/.dante/esteira/<alias>.json`;
4. só então uma issue própria liga algum consumidor da seleção. Até lá, nada chama o caso de uso.
