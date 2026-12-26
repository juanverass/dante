# CLI do D.A.N.T.E. (`dante`)

Primeiro adaptador de interface fora do Telegram (#361,
[AD-86](../context/ARCHITECTURE_DECISIONS.md#ad-86--cli-nativa-multiplataforma-como-adaptador-de-interface-modo-local-por-composição-e-transporte-remoto-só-autenticado-361)).
É um executável .NET (`src/Dante.Cli`, assembly `dante`) que roda igual em Bash/zsh (Linux/macOS), PowerShell 7 e
Windows PowerShell. Nesta etapa tem um comando, **`dante esteira plano`**, que mostra o
[plano Sombra](integracao-de-codigo.md#plano-sombra-da-esteira-359) (AD-85) de uma Issue, só por leitura, montado no
próprio host (modo local) ou pedido ao host por um endpoint autenticado (modo remoto, #362,
[AD-87](../context/ARCHITECTURE_DECISIONS.md#ad-87--transporte-remoto-da-cli-endpoint-somente-leitura-desabilitado-por-padrão-token-de-cliente-gerado-no-cliente-e-tls-obrigatório-362)).

O Telegram continua funcionando como antes; nenhum comando dele foi removido ou alterado.

## Limites entre os projetos

```text
Dante.Cli ─────┐   argumentos, saída texto/JSON, códigos de saída, transporte do plano
Dante.Worker ──┼─► Dante.Application ─► Dante.Domain
Dante.WebApi ──┘         ▲          (contrato v1: PlanoDaEsteiraJson)
                         └── Dante.Infrastructure (banco, GitHub App, cotas, cadastro, sandbox)

modo remoto:  dante (Windows) ──HTTPS + token──► Dante.WebApi (host) ──► IPlanoDaEsteiraAppService
```

| Projeto | Papel | O que a CLI usa dele |
| --- | --- | --- |
| `Dante.Application` | casos de uso neutros de interface | `IPlanoDaEsteiraAppService.PlanejarAsync`, os DTOs do plano e o contrato v1 (`PlanoDaEsteiraJson`, `SanitizacaoDoPlano`), sem regra nova |
| `Dante.Infrastructure` | adapters e composição dos adapters | `AddInfrastructure(configuração)` e a `ComposicaoDoSandboxDeSo` (só a lista de escrita autorizada) |
| `Dante.Worker` | host do Telegram, fila, sessões e MCP | **nada**: a CLI não referencia o Worker, não inicia hosted service, polling, fila nem sessão |
| `Dante.WebApi` | host HTTP: `/health` e, se habilitado, `GET /api/cli/v1/esteira/plano` autenticado | no modo remoto, só esse endpoint, por HTTPS; a CLI não referencia a WebApi |

A CLI só analisa argumentos, chama a Application e formata o resultado. Seleção, regras de cota, revisão, aprovação,
segurança e o `HashDaIdentidade` continuam na Application (AD-85).

## Executar

Com o SDK do .NET 10:

```bash
dotnet run --project src/Dante.Cli -- --help
dotnet run --project src/Dante.Cli -- esteira plano --repo dante --grupo engenharia --issue 359
```

Ou publicado como executável dependente do runtime:

```bash
dotnet publish src/Dante.Cli -c Release -o ~/.local/share/dante/cli
~/.local/share/dante/cli/dante --version
```

```powershell
dotnet publish src/Dante.Cli -c Release -o "$env:LOCALAPPDATA\dante\cli"
& "$env:LOCALAPPDATA\dante\cli\dante.exe" --version
```

O nome é sempre `dante` (`dante.exe` no Windows), sem alias de shell. Para chamá-lo só por `dante`, coloque a pasta
publicada no `PATH`.

## `dante esteira plano`

```text
dante esteira plano --repo <alias> --grupo <nome> [--issue <numero>] [--sha <sha>] [--json]
```

| Opção | Valor |
| --- | --- |
| `--repo` | alias do cadastro: `dante` ou `'@dante'` (o `@` é opcional); mesma regra do `/repo add`. Obrigatória |
| `--grupo` | grupo Roteiro (AD-69); mesma regra do cadastro de grupos. Obrigatória |
| `--issue` | número da Issue a reavaliar pelos gates da AD-80; sem ela, a próxima candidata da seleção |
| `--sha` | SHA base de um plano anterior (40 ou 64 hexadecimais); se a base andou, o gate (b) bloqueia |
| `--json` | formato estável `dante.esteira.plano/v1` |
| `--modo` | `local` ou `remoto`; sem ela, vale `DANTE_MODO`; sem nenhuma, `local`. Valor diferente é uso inválido |

Aceita `--opcao valor` e `--opcao=valor`. Opção repetida, desconhecida, sem valor ou posicional é uso inválido.
`--connection-string`, `--github-token`, `--token`, `--secret`, `--password` e afins são recusadas: credencial nunca
entra por argumento. Mensagens de erro citam só o nome da opção, nunca o valor recebido.

Exemplos idênticos em Bash e PowerShell. Não use `#` antes do número (inicia comentário nos dois shells) nem `@dante`
sem aspas (no PowerShell, `@nome` é *splatting*): use `dante` ou `'@dante'`.

```bash
dante esteira plano --repo dante --grupo engenharia --issue 359
dante esteira plano --repo dante --grupo engenharia --issue 359 --sha 184eab15d9089a784cc9d26a229f9afd9d708461 --json
```

### Saída

- **stdout só tem dados**: o plano (texto ou JSON), a ajuda ou a versão. **stderr só tem erros**, sempre com texto fixo
  da CLI: nunca a mensagem de uma exceção, valor de configuração ou argumento recebido.
- **Texto**: situação, repositório e política, Issue e ID, base SHA, `HashDaIdentidade`, grupo, implementador, revisor,
  agentes com cota, gates a–h com motivo, bloqueios, etapas e riscos. Legível, não é contrato.
- **JSON v1**: chaves em camelCase, sempre presentes (ausente sai `null`), enums como texto, datas ISO 8601 em UTC,
  saída em ASCII puro (acentos como `\uXXXX`), o que mantém o mesmo resultado no Windows PowerShell 5.1. Campos de
  topo: `formato`, `sombra`, `situacao`, `obtidoEm`, `pedido`, `hashDaIdentidade`, `repositorio`, `politica`,
  `selecao`, `issue`, `grupo`, `implementador`, `revisor`, `agentes`, `etapas`, `gates` (`letra`, `gate`, `nome`,
  `situacao`, `bloqueia`, `motivo`), `bloqueadores` (letras) e `riscos`. Mudança incompatível exige `v2`.
- **Sanitização**: toda string passa por `SanitizacaoDoPlano` (controles C0/C1 e ANSI, bidi e largura zero
  removidos; quebras viram espaço; formas de token, Bearer, chave PEM, senha de connection string e token da CLI
  remota redigidas). No modo remoto, o JSON recebido é sanitizado de novo antes de chegar ao terminal.
- **Mesmo contrato nos dois modos**: o v1 é produzido pela Application (`PlanoDaEsteiraJson`) tanto na CLI local
  quanto no endpoint remoto; o `--json` remoto sai byte a byte igual ao local para o mesmo plano. O corpo, os comentários
  da Issue e a referência da credencial da conexão nunca fazem parte da saída.

### Códigos de saída

| Código | Significado |
| --- | --- |
| 0 | sucesso: ajuda, versão ou plano `AguardandoAutorizacaoHumana` |
| 1 | falha interna (mensagem fixa) |
| 2 | uso inválido; nada foi lido |
| 3 | plano `Bloqueado` (o plano sai completo no stdout) |
| 4 | configuração inválida: a local do host, ou a do modo remoto (`DANTE_REMOTO_URL`, arquivo do token, cofre indisponível, credencial já existente ao gerar); nada foi lido |
| 5 | modo remoto: autenticação ou autorização recusada (credencial ausente, insegura ou malformada no cliente; 401 ou 403 do host) |
| 6 | modo remoto: falha do transporte (rede, TLS, tempo, endpoint desabilitado, limite de taxa, erro do host, resposta fora do v1) |
| 7 | cadastro local (#373): o domínio recusou a operação; nada foi gravado |
| 130 | interrompido (Ctrl+C) |

Nos códigos 4, 5 e 6 do modo remoto, a CLI **não** consulta o modo local.

Scripts:

```bash
dante esteira plano --repo dante --grupo engenharia --issue 359 --json > plano.json
case $? in
  0) echo "aguardando autorização humana" ;;
  3) jq -r '.bloqueadores | join(",")' plano.json ;;
  *) echo "falhou" >&2 ;;
esac
```

```powershell
$plano = dante esteira plano --repo dante --grupo engenharia --issue 359 --json | ConvertFrom-Json
switch ($LASTEXITCODE) {
  0 { "aguardando autorização humana: $($plano.hashDaIdentidade)" }
  3 { "bloqueado: $($plano.bloqueadores -join ',')" }
  default { Write-Error "falhou ($LASTEXITCODE)" }
}
```

No Windows PowerShell 5.1, a saída **texto** usa a página de código do console; para ver os acentos, rode antes
`[Console]::OutputEncoding = [Text.Encoding]::UTF8`. O JSON não depende disso.

## Modo local

O plano é montado no próprio host com `AddApplication().AddInfrastructure(configuração)`, a mesma composição do
Worker e da WebApi, sem `Host`, hosted service, polling, fila, sessão ou Telegram. O provider existe só durante a
consulta.

- **Configuração**: `appsettings.json` ao lado do executável (opcional) e variáveis de ambiente do processo, com as
  mesmas chaves do Worker (`ConnectionStrings__Dante`, `IntegracaoDeCodigo__…`, `IntegracaoDeCi__…`,
  `SandboxDeSo__…`, `DANTE_GITHUB_APP_*`). Nunca argumentos de linha de comando.
- **Quem pode consultar**: quem lê essa configuração no host. O `~/.config/dante/dante.env` do serviço tem permissão
  600 e pertence ao usuário do serviço; a CLI não eleva privilégio nem contorna nada. Para usar a mesma configuração
  do serviço numa consulta, num subshell (o arquivo já é validado como literal por `deploy/dante-env.sh check`):

  ```bash
  ( set -a; . ~/.config/dante/dante.env; set +a; dante esteira plano --repo dante --grupo engenharia --issue 359 )
  ```

  As variáveis só existem nesse subshell. O token do Telegram que o arquivo contém não é usado pela CLI, e as
  credenciais do Worker continuam reservadas: nenhum processo de agente as recebe (AD-81).
- **Confinamento de escrita**: o que o host autoriza em `SandboxDeSo:EscritaAutorizada`, conferido pela mesma
  `ComposicaoDoSandboxDeSo` do Worker (bubblewrap, contenção estrita, perfis); sem a seção, o padrão. Só a lista entra
  no plano: o sandbox não é composto nem reconciliado. Um opt-in inválido sai com código 4, como impediria o Worker de
  subir.
- **Fail-closed**: sem banco, GitHub App, política, grupo ou conexão de CI, o gate respectivo sai `NaoConfigurado` ou
  `Indeterminado`, nunca satisfeito, e nenhuma requisição é feita (AD-85). Sem nenhuma configuração, o plano sai
  `Bloqueado` (código 3).
- **Efeitos**: nenhum no GitHub ou no banco, nenhuma sessão, turno, execução ou processo de agente. A leitura de cota
  dos agentes do grupo pode abrir o processo efêmero da AD-31, sem sessão, turno nem custo de modelo, **só quando os
  gates (a) e (b) não bloqueiam** (AD-92): com a Issue inelegível, (c) e (d) saem `Indeterminado` ("cota não lida") e
  nenhum processo é iniciado. Como no Worker, a
  composição garante que `~/.dante/workspaces/general` exista (o General Mode cria a pasta ao ser composto).
- O plano reflete **o banco e a configuração de quem executa**: para ver o que o serviço veria, use a configuração do
  serviço, com o mesmo usuário.

## Modo remoto (#362)

Para usar a CLI no Windows/PowerShell (ou em outra máquina) contra o DANTE do homelab. O plano continua sendo montado
**no host**, pela mesma Application e com a configuração do processo da WebApi; o cliente só recebe o JSON v1.
Nenhuma chave da GitHub App, connection string ou segredo do Worker sai do host. Decisão completa:
[AD-87](../context/ARCHITECTURE_DECISIONS.md#ad-87--transporte-remoto-da-cli-endpoint-somente-leitura-desabilitado-por-padrão-token-de-cliente-gerado-no-cliente-e-tls-obrigatório-362).

> **Estado:** implementado e **desabilitado**. A `Dante.WebApi` não roda como serviço no homelab, o endpoint vem
> desligado e nenhuma porta, certificado, Tailscale ou firewall foi configurado. Ligar o endpoint e expor o host são
> decisões operacionais, pendentes de autorização própria. Os passos do host abaixo descrevem o que essa ativação
> precisará, não algo já feito; a sequência completa, com as verificações, está no
> [checklist de ativação](cli-remota-ativacao.md) (#365).

### Como funciona

```text
cliente                                   host
dante remoto credencial gerar
  ├─ token de 256 bits (dcli_…) → cofre do usuário (nunca exibido)
  └─ imprime sha256:<hex>  ──────────────► operador declara o hash em CliRemota:Clientes:<cliente>
dante esteira plano --modo remoto
  └─ GET /api/cli/v1/esteira/plano ──────► tentativas sem autenticação da origem esgotadas? então 429 (#365)
                                           HTTPS ou loopback? senão 403
     Authorization: Bearer dcli_…          hash confere, não revogado? senão 401
                                           permissão e repositório do cliente? senão 403
                                           limite por minuto? senão 429
                                           IPlanoDaEsteiraAppService.PlanejarAsync → JSON v1
  ◄──────────────────────────────────────  200 application/json, no-store
  leitura estrita do v1, mesmo pedido, sanitização → stdout
```

- **Autenticação**: token opaco do cliente, gerado no próprio cliente; o host guarda só o hash (`sha256:<hex>`) e
  compara em tempo constante. Não existe requisição anônima nem outra forma de credencial.
- **Cofre do cliente** (uma origem por execução, sem alternativa automática): no Windows, o **Gerenciador de
  Credenciais** (credencial genérica `dante-cli`, cifrada pela DPAPI do usuário, sem roaming); no Linux/macOS,
  `~/.config/dante/token-remoto` (ou `$XDG_CONFIG_HOME/dante/token-remoto`) com permissão 600, recusado se grupo ou
  outros puderem lê-lo, se for link simbólico ou se o diretório dele for gravável por grupo ou outros sem sticky bit
  (#365; a CLI recusa e não corrige permissão). `DANTE_REMOTO_TOKEN_ARQUIVO=<caminho absoluto>` escolhe
  explicitamente um arquivo (no Windows, o arquivo herda a ACL da pasta e a CLI não a confere: prefira o padrão). Se a
  origem não tem credencial, o comando sai com 5 sem enviar nada. O token nunca entra por argumento nem por variável
  de ambiente.
- **Canal**: só `https://`; `http://` apenas para `localhost`/loopback (túnel local). O certificado é validado pelo
  sistema, sem opção de ignorá-lo; redirecionamentos não são seguidos; usuário/senha na URL são recusados.
- **Revogação**: no host, `CliRemota:Clientes:<cliente>:Revogado=true` (ou remover o cliente). A configuração é
  relida a cada requisição: com `appsettings.json`, vale na requisição seguinte; com variável de ambiente, no próximo
  início da WebApi. Para trocar o token, revogue o hash antigo, apague a credencial do cofre e gere outra.

### Configurar o cliente no Windows (PowerShell)

```powershell
# 1. Publicar a CLI (como na seção Executar) e deixar dante.exe no PATH.
# 2. Gerar a credencial: o token vai para o Gerenciador de Credenciais; só o hash aparece.
dante remoto credencial gerar
# sha256:3f5c…   ← entregue este valor ao operador do host (não é segredo; o token não sai do cofre)

# 3. Apontar para o host e escolher o modo remoto (no perfil do PowerShell, para valer sempre).
[Environment]::SetEnvironmentVariable('DANTE_REMOTO_URL', 'https://<host>/', 'User')
[Environment]::SetEnvironmentVariable('DANTE_MODO', 'remoto', 'User')
# (ou só nesta sessão: $env:DANTE_REMOTO_URL = 'https://<host>/'; $env:DANTE_MODO = 'remoto')

# 4. Consultar.
dante esteira plano --repo dante --grupo engenharia --issue 359
$plano = dante esteira plano --repo dante --grupo engenharia --issue 359 --json | ConvertFrom-Json
switch ($LASTEXITCODE) {
  0 { "aguardando autorização humana: $($plano.hashDaIdentidade)" }
  3 { "bloqueado: $($plano.bloqueadores -join ',')" }
  5 { Write-Error "credencial recusada (gere, declare o hash no host ou confira a revogação)" }
  6 { Write-Error "host indisponível, endpoint desabilitado, TLS ou limite de taxa" }
  default { Write-Error "falhou ($LASTEXITCODE)" }
}

# Remover a credencial local (depois de revogar o hash no host):
cmdkey /delete:dante-cli
```

`--modo local` numa chamada ignora `DANTE_MODO=remoto` só naquela chamada.

### Configurar o cliente no Linux/macOS (Bash)

```bash
dante remoto credencial gerar            # grava ~/.config/dante/token-remoto (600) e imprime sha256:…
export DANTE_REMOTO_URL=https://<host>/
dante esteira plano --modo remoto --repo dante --grupo engenharia --issue 359 --json > plano.json
case $? in
  0) echo "aguardando autorização humana" ;;
  3) jq -r '.bloqueadores | join(",")' plano.json ;;
  5) echo "credencial recusada" >&2 ;;
  6) echo "falha do transporte remoto" >&2 ;;
  *) echo "falhou" >&2 ;;
esac
```

Para trocar: revogue o hash no host, `rm ~/.config/dante/token-remoto` e gere de novo.

### Configurar o host (pendente de autorização operacional)

O endpoint só existe com `CliRemota:Habilitada=true` na configuração do processo da `Dante.WebApi`. Sem isso, a
rota responde 404 e nenhum esquema de autenticação é composto. Com ele, a configuração é conferida na partida (pelo
menos um cliente; hash `sha256:` com 64 hexadecimais minúsculos e não repetido; nome do cliente `a-z0-9-`; aliases
válidos; permissão `esteira.plano.ler`; `LimitePorMinuto` de 1 a 600, padrão 30; `TentativasNaoAutenticadasPorMinuto`
de 1 a 600, padrão 10) e, inválida, impede a WebApi de subir.

```bash
# Exemplo de variáveis no ambiente da WebApi (NÃO aplicado no homelab):
CliRemota__Habilitada=true
CliRemota__LimitePorMinuto=30
CliRemota__TentativasNaoAutenticadasPorMinuto=10
CliRemota__Clientes__notebook__HashDoToken=sha256:<hash impresso pelo cliente>
CliRemota__Clientes__notebook__Repositorios__0=@dante
CliRemota__Clientes__notebook__Permissoes__0=esteira.plano.ler
# revogar:
CliRemota__Clientes__notebook__Revogado=true
```

Para o plano remoto ser o mesmo do local, a WebApi precisa da mesma configuração do plano que o Worker usa (banco,
`IntegracaoDeCodigo`, `IntegracaoDeCi`, `SandboxDeSo`, App de leitura) e do mesmo usuário. O endpoint aceita só HTTPS
ou conexões de loopback; `X-Forwarded-*` não é considerado. Um proxy TLS local (como o Tailscale Serve, terminando
TLS com certificado válido e encaminhando para `http://127.0.0.1:<porta>`) satisfaz essa regra sem abrir a WebApi na
rede. Qual exposição usar (Tailscale, porta, certificado) é a decisão operacional pendente.

### Endpoint

`GET /api/cli/v1/esteira/plano?repo=@dante&grupo=engenharia[&issue=359][&sha=<sha>]`

- gramática fechada: só esses quatro parâmetros, uma vez cada, nas mesmas regras do parser (alias com `@` minúsculo,
  grupo do cadastro, Issue positiva, SHA completo minúsculo); fora disso, 400 sem eco;
- 401 com `WWW-Authenticate: Bearer` (sem credencial, malformada, desconhecida ou revogada), 403 (repositório fora do
  cliente, ou sem TLS fora de loopback), 429 (limite), 500 sem detalhe; todos em ProblemDetails;
- limite antes de autenticar (#365, AD-88): toda requisição a `/api/cli` reserva uma tentativa da **origem da
  conexão** (IPv4 pelo endereço, IPv6 pelo /64; `X-Forwarded-*` e cabeçalhos do Tailscale ignorados) antes do TLS e
  do token; só autenticar devolve. Passadas `TentativasNaoAutenticadasPorMinuto` na janela de um minuto, **qualquer**
  requisição daquela origem sai 429 com `Retry-After` até a janela acabar, inclusive com token válido (o 429 não diz
  nada da credencial), com um único aviso de auditoria. Atrás de um proxy local, todas as origens são `loopback` e
  dividem esse limite. O cliente autenticado segue no `LimitePorMinuto` próprio;
- 200 com o JSON v1 e `Cache-Control: no-store`;
- auditoria na categoria `Dante.WebApi.CliRemota`: plano servido (cliente, repositório, Issue, situação, hash da
  identidade), credencial recusada (motivo e IP de origem), acesso negado e origem que esgotou as tentativas (uma vez
  por janela); nunca o token nem o hash.

## `dante cadastro` (#373)

Cadastro administrativo **local** de agentes e grupos, sem Telegram, sobre os mesmos `ICadastroDeAgentesAppService` e
`ICadastroDeGruposAppService` do bot e pela mesma composição do modo local (AD-89). A CLI só traduz o JSON para os
DTOs: versões imutáveis, hash, capacidades, revisor sem escrita, confinamento de escrita do host e confirmação do hash
na ativação são as regras do domínio. Não existe no modo remoto nem na WebApi; nunca migra o banco; não inicia Worker,
esteira, sessão ou turno.

```bash
dante cadastro agente criar --arquivo codex-revisor.json --autor dono --banco 127.0.0.1:55434/dante_lab_e4
dante cadastro grupo criar --arquivo engenharia.json --autor dono --banco 127.0.0.1:55434/dante_lab_e4
#   → mostra a versão 1 NÃO ativada, o hash completo e o comando de ativação
dante cadastro grupo ativar engenharia --versao 1 --hash 0123456789ab --autor dono --banco 127.0.0.1:55434/dante_lab_e4
dante cadastro listar --banco 127.0.0.1:55434/dante_lab_e4 [--arquivados] [--json]
```

Só estas quatro operações: sem editar, desativar, arquivar ou forçar. `--json` sai no formato `dante.cadastro/v1`.

**Configuração e conferências**, todas antes de abrir conexão (código 4, mensagem fixa, nenhum valor exibido):

| Item | Regra |
| --- | --- |
| `ConnectionStrings__Dante` | só do **ambiente do processo**; no `appsettings.json` ao lado do executável é recusada; nunca argumento ou JSON |
| `--banco host:porta/database` | igual ao destino da conexão (host TCP único, porta e database) **e** presente em `CadastroLocal__BancosPermitidos` (lista separada por vírgula; vazia recusa tudo). A porta **5432** (banco canônico) é sempre recusada nesta versão, mesmo se permitida |
| `--autor <apelido>` | `CadastroLocal__Autores__<apelido>__Id` com ID positivo, e esse ID presente em `CadastroLocal__ProprietariosPermitidos` (IDs separados por vírgula). Na ausência dessa configuração, o cadastro usa a lista legada `Telegram__AllowedUserIds`. A associação é declarada à mão; nada vem do login do SO ou do GitHub, e nenhum ID aparece na saída |
| migrations | o ledger (`orquestracao`) sem migrations pendentes; o cadastro nunca migra |
| `DANTE_MODO` | diferente de `local` recusa o cadastro (código 2), sem cair para o local |

Exemplo em um subshell com a conexão do laboratório em um arquivo de modo 0600 e um ID de proprietário de exemplo:

```bash
( set -a; . ~/.config/dante/lab-e4/cadastro.env; set +a
  export CadastroLocal__BancosPermitidos=127.0.0.1:55434/dante_lab_e4
  export CadastroLocal__Autores__dono__Id=42 CadastroLocal__ProprietariosPermitidos=42
  dante cadastro listar --banco 127.0.0.1:55434/dante_lab_e4 )
```

**Arquivo de entrada**: JSON regular de até 64 KiB, que espelha os DTOs (camelCase, enums por nome). Membro
desconhecido, propriedade repetida, `null` em lista ou campo obrigatório, enum numérico e enum que não seja exatamente
um nome declarado (nomes combinados por vírgula, outra caixa) são recusados (código 2) — inclusive autor, banco
ou credencial no arquivo. Sem `modelo`/`esforco`, o agente usa o padrão do driver e nenhum processo é iniciado; com
eles, o catálogo da CLI do driver é consultado ao salvar (processo efêmero, sem turno), e a CLI avisa.

```json
{ "handle": "codex-revisor", "nome": "Revisor Codex",
  "configuracao": { "driver": "Codex", "capacidades": ["Revisar"], "podeEscrever": false,
                    "perfilPadrao": "Plan", "perfilMaximo": "Plan", "repositorios": ["@dante"] } }
```

Concessões da [AD-116](../context/decisoes/AD-116.md), opcionais: `skills` (nome e SHA-256 da versão da skill),
`conectores` (nome e ferramentas permitidas) e `memoria` (`Nenhuma`, `Leitura` ou `LeituraECaptura`, que exige a
ferramenta `Brain`). Concessão repetida, vazia ou malformada é recusada. Por enquanto só são guardadas e exibidas.

```json
{ "handle": "prospector",
  "configuracao": { "driver": "Claude", "capacidades": ["Atender", "Produzir"], "ferramentas": ["Brain"],
                    "instrucoes": "Prospecção B2B.", "memoria": "Leitura",
                    "skills": [ { "nome": "roteiro-de-contato", "hash": "<sha-256 em hex minúsculo>" } ],
                    "conectores": [ { "nome": "crm", "ferramentas": ["listar_contatos", "criar_nota"] } ] } }
```

```json
{ "nome": "engenharia",
  "configuracao": {
    "participantes": [ { "papel": "implementador", "handle": "codex-implementador", "podeEscrever": true },
                       { "papel": "revisor", "handle": "codex-revisor", "podeEscrever": false } ],
    "roteiro": [ { "tipo": "Implementar", "papel": "implementador" }, { "tipo": "Revisar", "papel": "revisor" },
                 { "tipo": "Corrigir", "papel": "implementador" }, { "tipo": "AprovacaoHumana" } ],
    "rodadasDeRevisaoMaximas": 1, "repositorios": ["@dante"] } }
```

**Auditoria local**: cada gravação acrescenta a intenção (antes da transação) e o resultado (`gravado`, `recusado`,
`falha`, `interrompido`) em `~/.local/state/dante/cadastro-local.jsonl` (diretório 700, arquivo 600; um existente mais
aberto ou link recusa o cadastro), com `origem: cli-local`, usuário do SO, uid, host, apelido e ID do autor, destino
sem credencial e o alvo. O banco grava só `id_do_autor`, sem o canal: a auditoria é o complemento local, **não é
imutável nem prova criptográfica de identidade**. Se a intenção não puder ser gravada, nada é cadastrado.

**Independência do revisor (#374)**: o mesmo agente (mesmo `IdAgente`) como implementador e revisor é recusado pelo
domínio ao criar e ao ativar o grupo ("implementador e revisor precisam ser agentes distintos"). A CLI não tem regra
própria: a recusa sai com o código 7, sem nada gravado e com o resultado `recusado` na auditoria.

## `dante web` (#405)

Administra, **só no host**, a entrada do dono na interface web ([AD-136](../context/decisoes/AD-136.md)). Lê a mesma
configuração do modo local (`appsettings.json` ao lado do executável e ambiente), exige `AcessoWeb__Habilitado=true` e
`AcessoWeb__Diretorio` (o mesmo da WebApi) e recusa `DANTE_MODO` diferente de `local`. Não fala com a WebApi pela rede.

```bash
dante web codigo gerar              # código de uso único no stdout (ex.: K7QM-2HXR); gerar outro invalida o anterior
dante web sessoes listar            # Id, criação, renovação, expiração e limite de cada sessão ativa
dante web sessoes revogar <id>      # a próxima requisição dessa sessão é recusada, mesmo depois de reiniciar
dante web sessoes revogar --todas
```

Falha de configuração ou estado inseguro/corrompido sai com o código 4, sem gravar nada.

## Próximos comandos

A migração dos comandos de consulta do Telegram para a CLI (`/uso`, `/execucao`, `/acoes`, `/grupo`, `/github`) fica
para issues posteriores, uma decisão por comando, sem remover o Telegram enquanto ele for usado. Comandos que mudam
estado (aprovar, executar, mutar o GitHub) exigem antes a decisão de identidade e autorização do operador na CLI. O
cadastro (#373) é a primeira gravação pela CLI, só local e com autor da allowlist; editar, desativar e arquivar ficam
para depois.

## Testes

| Teste | Cobre |
| --- | --- |
| `CliDoDanteTests` | parser (válidos, inválidos, credenciais recusadas sem eco), códigos de saída, stdout/stderr, texto, JSON v1, sanitização de texto hostil e segredos, configuração inválida, falha interna, Ctrl+C, composição local sem banco nem App (sem rede e sem processo) e o executável real como processo filho |
| `CliRemotaTests` | endpoint desabilitado por padrão (404, sem esquema de autenticação); sem credencial, malformada, desconhecida, duplicada e revogada (401), revogação em tempo de execução; repositório fora do cliente (403); sem TLS só loopback; gramática fechada (400 sem eco); limite de taxa (429); erro interno sem detalhe; configuração inválida impede a partida; auditoria sem token; limite antes de autenticar (#365): 401 até o limite e 429 igual para qualquer credencial, um aviso por janela, cliente válido não consome, origens independentes, IPv6 por /64, cabeçalhos ignorados, revogada e HTTP fora de loopback contam, 100 tentativas concorrentes com limite 10 e revogação concorrente; TLS real num Kestrel de loopback com certificado autoassinado (recusado pelo cliente de produção sem enviar o token; aceito com o certificado fixado). CLI remota contra a WebApi em memória: mesmo JSON e texto da fonte local, `DANTE_MODO` e `--modo`, cada falha com 5 ou 6 sem fallback, credencial local inutilizável sem envio, resposta hostil sanitizada, URL insegura (4), escolha do cofre, `credencial gerar` (600, só o hash, sem sobrescrever), cofre com link simbólico ou diretório alheio recusado na leitura, na gravação e na CLI, blob do Gerenciador de Credenciais malformado nunca tratado como ausente, e a composição real sem banco nem App, sem processo |
| `CadastroLocalTests` | gramática do cadastro (quatro operações, nada de `--modo`, credencial, editar ou forçar), `DANTE_MODO` remoto recusado, destino e conexão (só ambiente, `--banco` igual à conexão, allowlist vazia, porta 5432 sempre recusada, socket Unix, vários hosts, conexão malformada), autor (allowlist local, ID positivo, presença na allowlist do proprietário, entrada malformada), JSON estrito (membro desconhecido, autor ou credencial no arquivo, enum numérico, `null`, comentário, tamanho, link, diretório), todos antes de compor e sem exibir senha ou IDs; auditoria 700/600 com intenção e resultado e recusa de arquivo ou diretório abertos e de link; a WebApi sem dependência de cadastro e só com `GET /health` e `GET` do plano |
| `PlanoDaEsteiraPostgreSqlTests.Cadastro` | ponta a ponta com PostgreSQL 17 descartável: agentes e grupo criados, listados e ativados pela CLI (prefixo de 12 do hash) dão ao plano os gates (c) e (d) satisfeitos; `id_do_autor` é o da allowlist e não aparece na saída; auditoria com 8 linhas `cli-local`; recusas do domínio (duplicado, revisor com escrita, implementador Claude, agente inexistente, hash errado ou curto, versão ou grupo inexistentes, versão já ativa) saem 7 com o banco idêntico; banco com migrations pendentes recusado sem ser migrado; mesmo agente como implementador e revisor (#374) sai 7 com o banco idêntico e a recusa na auditoria, e com revisor distinto o mesmo implementador cria e ativa o grupo |
| `PlanoDaEsteiraPostgreSqlTests.Cli` | ponta a ponta com PostgreSQL 17 (`DANTE_TEST_POSTGRES`) e GitHub simulado pela `FonteLocalDoPlanoDaEsteira` e pela `FonteRemotaDoPlanoDaEsteira` contra a WebApi: texto e JSON, mesmo plano e hash nos dois modos, SHA base mudado, grupo inexistente e Issue sem autorização; em todos, nenhuma escrita no GitHub, banco idêntico e nenhum processo |

Os testes não dependem de shell: rodam igual em Linux e Windows. O CI manual roda só em Linux (runner self-hosted); a
CLI **não foi validada num Windows real**, nem o Gerenciador de Credenciais (`CredReadW`/`CredWriteW`) nem o modo
remoto contra um host real.

### Smoke do cliente (#365)

`deploy/cli-remota/smoke-cliente.sh` (Bash) e `deploy/cli-remota/smoke-cliente.ps1` (PowerShell 5.1 e 7) publicam a
CLI numa pasta temporária (ou usam um executável dado), geram uma credencial de teste num cofre em arquivo temporário
e conferem, sem host, serviço, porta ou rede externa: `--version`; credencial por argumento recusada sem eco (2);
`DANTE_MODO` inválido (2); `credencial gerar` imprimindo só o hash do token e sem sobrescrever (4); remoto sem URL,
com `http://` fora de loopback, com usuário/senha ou query (4); porta fechada (6, stdout vazio, sem cair para o
local); cofre sem credencial (5). O Bash confere também 600/700 e recusa de cofre legível pelo grupo, link simbólico e
diretório gravável pelo grupo (5). Cada linha diz `ok`/`FALHA`, nunca o conteúdo da credencial; código 0 só com tudo
`ok`.

```bash
deploy/cli-remota/smoke-cliente.sh                       # publica e testa o cliente
DANTE_SMOKE_EXE=/caminho/dante deploy/cli-remota/smoke-cliente.sh
```

```powershell
# No Windows, também o Gerenciador de Credenciais real (alvo dante-cli): CredWriteW, não sobrescrever, CredReadW e,
# apagada a credencial de teste, 5. Uma credencial dante-cli que já exista não é tocada (a verificação sai "pulado").
powershell -ExecutionPolicy Bypass -File deploy\cli-remota\smoke-cliente.ps1 -GerenciadorDeCredenciais
pwsh -File deploy\cli-remota\smoke-cliente.ps1 -GerenciadorDeCredenciais
```

Com `--url`/`-Url` (só depois de uma ativação autorizada; ver o [checklist](cli-remota-ativacao.md#5-primeiro-uso-e-smoke-contra-o-host)),
o smoke consulta o host com a credencial do cofre do usuário, sem lê-la: plano 0 ou 3 no v1, credencial não declarada
5, `http://` recusado pelo cliente 4 e, com `--url-nome-errado`/`-UrlNomeErrado`, nome fora do certificado 6.

Execução registrada: o smoke Bash, sem host, deu 17/17 no homelab em 2026-12-03 (#365). O smoke PowerShell **não foi
executado** (nem no Windows, nem com PowerShell 7 no Linux), e o modo `--url` dos dois não foi executado (não há host
ativo). O roteiro manual da #361 em Bash, executado no homelab em 2026-12-02 com a configuração do serviço (sem banco,
App nem política), deu código 3, stderr vazio e os gates (a)–(e) não configurados ou indeterminados, sem rede.

## Operação supervisionada no Worker local (#369)

Veja [o fluxo da Issue ao CI](esteira-supervisionada.md) para entender o que cada etapa autoriza e quando parar.

`dante supervisionar` conecta a CLI ao Worker existente no Linux. Habilite apenas no
Worker dedicado, depois da revisão e da autorização para a janela operacional:

```ini
CliSupervisionada__Habilitada=true
CliSupervisionada__UidDoOperador=<UID numérico da conta dedicada>
```

O Worker exige `Orquestracao__Habilitada=true`, contenção estrita e o UID da própria
conta dedicada. O socket fica em `/run/user/<UID>/dante-supervisao/worker.sock`
(diretórios 0700, socket 0600). Execute o cliente sob essa conta e no namespace de
montagem do Worker. Reserve o acesso a essa conta a operadores autorizados. No
piloto, mantenha esse diretório fora das montagens de escritor e revisor. A rede,
os sockets de lançamento dos agentes e a composição do Telegram continuam com
suas próprias configurações. A CLI utiliza apenas o socket Unix para estes
comandos e dispensa credenciais do GitHub, CI e banco no processo cliente.

O cliente roda no próprio host, sob a conta dedicada, a partir do publish da CLI que ela
consegue ler. Nos passos abaixo, `dante` abrevia:

```bash
sudo -u <conta-dedicada> /usr/bin/dotnet <publish-da-cli>/Dante.Cli.dll
```

Não inicie o Worker com `PrivateMounts`, `PrivateTmp` ou outro namespace de montagem
próprio: o cliente ficaria em namespace diferente e seria recusado.

Antes do piloto #385, conclua as credenciais dedicadas de GitHub App e CI, confirme
a identidade Git da entrega (`Orquestracao__Entrega__AutorNome` e
`Orquestracao__Entrega__AutorEmail`), o acesso da App para claim/push/PR, a
elegibilidade da Issue pela política da esteira (labels incluídas), a cota fresca de cada papel e os demais gates da #369.
Somente após a autorização específica, inicie o Worker na janela homologada.

1. Execute `dante supervisionar plano @dante engenharia 385` e confira o plano e
   seu `hashDaIdentidade`. Use
   `dante supervisionar preparar @dante engenharia 385 <uuid> <hash-do-plano> 'Documentar o fluxo supervisionado conforme a #385.'`.
   Gere o UUID uma vez (por exemplo, `uuidgen`) e reenvie os mesmos argumentos em
   caso de perda de resposta. Guarde o código `E…`. A preparação deixa o roteiro
   na fila, aguardando o claim.
2. Execute `dante supervisionar claim <E…> @dante 385`. Para essa e cada outra
   ação protegida, confira o ID, o alvo, os parâmetros, o prazo e o hash exibidos.
   Use `dante supervisionar aprovar <uuid-da-acao> <hash>` e depois
   `dante supervisionar executar <uuid-da-acao>`. Confirme o resultado com
   `dante supervisionar acao <uuid-da-acao>`.
3. Execute `dante supervisionar iniciar <E…> <uuid-do-claim-executado>` e
   acompanhe com `dante supervisionar estado <E…>`. Confira o veredito
   independente, a branch da worktree e o hash revisado. Decida com
   `artefato-aprovar <E…> <hash-do-artefato>`,
   `artefato-corrigir <E…> <hash-do-artefato> '<instrução>'` ou
   `artefato-recusar <E…>`. Se o artefato mudou, use `artefato-revisar <E…>`
   para obter uma nova revisão dentro do mesmo roteiro. Se a execução falhou porque
   o revisor não registrou veredito, use `revisao-refazer <E…> <hash-completo>`
   ([quando usar](esteira-supervisionada.md#5-conferir-a-revisão-independente)).
4. Solicite `entrega <E…>`, `publicar <E…> @dante 385 <branch>` e
   `pr <E…> @dante 385 <branch>`, nessa ordem. Aprove e execute cada pedido
   separadamente. Use a branch mostrada no estado do roteiro.
5. Confira o check com `dante supervisionar ci @dante <pr> <sha-da-publicacao>`.
   A CLI retorna 0 apenas para o check completo, bem-sucedido e correlacionado com
   o SHA informado. Use o SHA aprovado para a publicação e confira o mesmo SHA no
   pedido da PR. O merge é decisão humana.

Use `estado`, `acoes` e `acao` após perda de conexão ou reinício. A recuperação
do Worker precede o atendimento do socket. Uma ação incerta requer conferência do
efeito antes de qualquer novo pedido. Ctrl+C encerra a espera da CLI. Um pedido
completo já aceito continua sujeito ao gateway e ao prazo do Worker.

Testes: `SocketDaSupervisaoTests` (desligada por padrão, exigências da habilitação, permissões, peer, mensagens
inválidas, instância única, reinício) e `RoteiroPelaFilaEndToEndTests.Supervisao` (PostgreSQL: espera do claim,
duplicidade, hash, reinício, entrega, cancelamento e autoria no ledger). A recusa dos dois papéis no sandbox real é
opt-in: `DANTE_TEST_OS_SANDBOX=1 dotnet test --filter FullyQualifiedName~SocketDaSupervisaoTests`.

### Operação permanente de um projeto (#480, AD-154)

Uma configuração por projeto, sem lista de Issues, total nem prazo. Vale até você pausar ou revogar.

```bash
dante supervisionar operacao-propor @dante engenharia 6 3 todas    # até 6 demandas em andamento e 3 sessões de agente
dante supervisionar autorizacao-confirmar <uuid> <hash>            # o hash mostrado pela proposta
dante supervisionar operacao-capacidade <uuid> 4 2                 # vale já, sem outro hash; reduzir não cancela nada
dante supervisionar autorizacao-pausar <uuid>                      # retomar ou revogar, como nas autorizações com prazo
```

Havendo autorização em vigor no projeto, com prazo ou permanente, a proposta já a substitui, e o que está em curso segue na mesma
execução. Só política, grupos e ações pedem outra proposta.

### Autorização prévia com prazo (#369, AD-97)

```bash
dante supervisionar autorizacao-propor @dante engenharia 2 10 7 todas     # 2 ao mesmo tempo, até 10 Issues, 7 dias
dante supervisionar autorizacao-confirmar <uuid> <hash>                    # o hash mostrado pela proposta
dante supervisionar autorizacoes                                           # limites, situação e Issues assumidas
dante supervisionar autorizacao-pausar <uuid>                              # vale na hora; retomar ou revogar depois
```

A proposta lê a política e a versão ativa dos grupos naquele momento. Se qualquer uma mudar, proponha outra. As ações podem ser
listadas no lugar de `todas`; o merge não existe na lista. Um último argumento opcional restringe a Issues específicas (`12,15`).

Trocar com a fila andando (#452, AD-143): a nova cita a que está em vigor e vale no lugar dela ao ser confirmada. O que estava em curso ou
à espera segue na mesma execução; `n:refazer` recomeça a Issue do zero, depois de a execução antiga falhar ou ser cancelada.

```bash
dante supervisionar cancelar E10
dante supervisionar autorizacao-substituir <uuid-em-vigor> engenharia 3 50 30 todas 401,403,407:refazer,452
dante supervisionar autorizacao-confirmar <uuid-da-nova> <hash>
```

### Execução contínua (#369, AD-99)

No Worker: `Orquestracao__Esteira__Habilitada=true`. `RitmoSegundos` (10) e `SelecaoSegundos` (120) são opcionais. Para uma Issue ser
assumida, o projeto precisa de:

1. política em `<diretório das políticas>/<alias>.json`, com `prioridades` se quiser ordenar por label;
2. validação em `<alias>.validacao.json` (para .NET, `deploy/esteira/preparar-base.sh`);
3. grupo ativo e operação permanente (ou autorização com prazo) confirmada;
4. Issue com `status:ready` (e `esteira:autorizada`, se a política a exigir), `## Dependências` declaradas e descrição escrita por um autorizador.

```bash
dante supervisionar esteira                # projetos, último motivo da seleção, vagas das contas e Issues assumidas
dante supervisionar esteira-retomar E12    # depois de resolver o que parou a Issue
dante supervisionar esteira-relatorio                          # últimas 24 h, em texto
dante supervisionar esteira-relatorio 2026-12-20 2026-12-21    # período; --json dá os mesmos dados em JSON
```

O relatório (#478, AD-153) só lê o ledger. Por projeto e no total: Issues assumidas, entregues, paradas e encerradas no período, PRs
com CI verde, revisões e correções por entregue, validações, recuperações automáticas e intervenções humanas. Por provedor: horas de
vaga disponíveis e ocupadas, e as ociosas por motivo, separadas entre com trabalho elegível (o número que importa) e sem. Antes do
primeiro marco gravado é "sem medição"; Worker parado é indisponível, nunca ocioso. Datas `aaaa-mm-dd` ou `aaaa-mm-ddThh:mm`, com
fuso opcional; sem fuso, a hora do host. O período vai até 31 dias. O painel mostra o resumo das últimas 24 h na terceira linha.

### Painel interativo: `dante tui` (#369, AD-100)

Mesmos requisitos de `dante supervisionar`. Seções em `1` a `5` ou Tab, setas para escolher, Enter para o detalhe, `q` para sair. As teclas
de cada seção aparecem no rodapé:

| Seção | Teclas |
| --- | --- |
| Projetos | `a` propor e confirmar a operação, `c` mudar a capacidade, `p` pausar, `r` retomar, `x` revogar |
| Grupos | `n` criar por JSON, `a` ativar a versão atual, `d` desativar, `r` reativar |
| Agentes | `n` criar por JSON, `d` desativar, `r` reativar |
| Execuções | `c` cancelar, `r` retomar uma Issue parada da esteira |
| Aprovações | `a` aprovar (ações são executadas em seguida), `x` recusar |

Editar um grupo ou agente existente continua no Telegram; correção com instrução, em `artefato-corrigir`.

O painel acompanha os eventos ao vivo (#410, AD-135): com a conexão viva, o rodapé mostra "ao vivo" e a tela é consultada de novo só
quando chega evento das suas execuções (e a cada 15 s por segurança). Se a conexão cai, a tela volta na hora à consulta a cada 3 s e
reconecta sozinha; se nem a consulta responde, a tela esvazia, inclusive contas, esteira e hora da última atualização. Fora do painel,
`dante supervisionar eventos [cursor]` escreve uma linha JSON por quadro, `{ cursor, eventos }`; passe o último cursor recebido para retomar
sem perder nem repetir. Cada evento traz só sequência, tipo, código da execução, número da etapa, os estados de uma transição (`de`,
`para`), o motivo de um pedido de cancelamento e a hora.
