# CLI do D.A.N.T.E. (`dante`)

Primeiro adaptador de interface fora do Telegram (#361,
[AD-86](../context/ARCHITECTURE_DECISIONS.md#ad-86--cli-nativa-multiplataforma-como-adaptador-de-interface-modo-local-por-composição-e-transporte-remoto-só-autenticado-361)).
É um executável .NET (`src/Dante.Cli`, assembly `dante`) que roda igual em Bash/zsh (Linux/macOS), PowerShell 7 e
Windows PowerShell. Nesta etapa tem um comando, **`dante esteira plano`**, que mostra o
[plano Sombra](integracao-de-codigo.md#plano-sombra-da-esteira-359) (AD-85) de uma Issue, só por leitura.

O Telegram continua funcionando como antes; nenhum comando dele foi removido ou alterado.

## Limites entre os projetos

```text
Dante.Cli ─────┐   argumentos, saída texto/JSON, códigos de saída, transporte do plano
Dante.Worker ──┼─► Dante.Application ─► Dante.Domain
Dante.WebApi ──┘         ▲
                         └── Dante.Infrastructure (banco, GitHub App, cotas, cadastro, sandbox)
```

| Projeto | Papel | O que a CLI usa dele |
| --- | --- | --- |
| `Dante.Application` | casos de uso neutros de interface | `IPlanoDaEsteiraAppService.PlanejarAsync` e os DTOs do plano, sem regra nova |
| `Dante.Infrastructure` | adapters e composição dos adapters | `AddInfrastructure(configuração)` e a `ComposicaoDoSandboxDeSo` (só a lista de escrita autorizada) |
| `Dante.Worker` | host do Telegram, fila, sessões e MCP | **nada**: a CLI não referencia o Worker, não inicia hosted service, polling, fila nem sessão |
| `Dante.WebApi` | host HTTP (hoje só `/health`, sem autenticação) | **nada**: a CLI não chama a WebApi; o transporte remoto depende da #362 |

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
- **Sanitização**: toda string passa por `Sanitizacao` (controles C0/C1 e ANSI, bidi e largura zero removidos; quebras
  viram espaço; formas de token, Bearer, chave PEM e senha de connection string redigidas). O corpo, os comentários
  da Issue e a referência da credencial da conexão nunca fazem parte da saída.

### Códigos de saída

| Código | Significado |
| --- | --- |
| 0 | sucesso: ajuda, versão ou plano `AguardandoAutorizacaoHumana` |
| 1 | falha interna (mensagem fixa) |
| 2 | uso inválido; nada foi lido |
| 3 | plano `Bloqueado` (o plano sai completo no stdout) |
| 4 | configuração local do host inválida; nada foi lido |
| 130 | interrompido (Ctrl+C) |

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

## Modo local (o único disponível)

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
  dos agentes do grupo pode abrir o processo efêmero da AD-31, sem sessão, turno nem custo de modelo. Como no Worker, a
  composição garante que `~/.dante/workspaces/general` exista (o General Mode cria a pasta ao ser composto).
- O plano reflete **o banco e a configuração de quem executa**: para ver o que o serviço veria, use a configuração do
  serviço, com o mesmo usuário.

## Modo remoto (ainda não existe)

Usar a CLI no Windows/PowerShell contra o DANTE do homelab exige um transporte autenticado e de leitura restrita, que
não existe: a `Dante.WebApi` atual só tem `/health` e nenhuma autenticação. Por decisão da #361:

- a CLI não chama a WebApi e não há endpoint novo, porta, Tailscale ou regra de firewall;
- chave da GitHub App, connection string e segredos do Worker **não** são copiados para outra máquina;
- o transporte já é uma porta da CLI (`IFonteDoPlanoDaEsteira`), com a fonte local como única implementação. A fonte
  remota, o endpoint autenticado e a decisão de autenticação e exposição são a
  [#362](https://github.com/juanverass/dante/issues/362).

Até lá, a CLI no Windows serve para ajuda, versão e validação de argumentos; um plano pedido ali usaria a
configuração local daquela máquina (normalmente nenhuma) e sairia `Bloqueado` com os gates não configurados.

## Próximos comandos

A migração dos comandos de consulta do Telegram para a CLI (`/uso`, `/execucao`, `/acoes`, `/grupo`, `/github`) fica
para issues posteriores, uma decisão por comando, sem remover o Telegram enquanto ele for usado. Comandos que mudam
estado (aprovar, executar, mutar o GitHub) exigem antes a decisão de identidade e autorização do operador na CLI.

## Testes

| Teste | Cobre |
| --- | --- |
| `CliDoDanteTests` | parser (válidos, inválidos, credenciais recusadas sem eco), códigos de saída, stdout/stderr, texto, JSON v1, sanitização de texto hostil e segredos, configuração inválida, falha interna, Ctrl+C, composição local sem banco nem App (sem rede e sem processo) e o executável real como processo filho |
| `PlanoDaEsteiraPostgreSqlTests.Cli` | ponta a ponta pela `FonteLocalDoPlanoDaEsteira` com PostgreSQL 17 (`DANTE_TEST_POSTGRES`) e GitHub simulado: texto e JSON, mesmo hash da Application, SHA base mudado, grupo inexistente e Issue sem autorização; em todos, nenhuma escrita no GitHub, banco idêntico e nenhum processo |

Os testes não dependem de shell: rodam igual em Linux e Windows. O CI manual roda só em Linux (runner self-hosted); a
CLI **não foi validada num Windows real** nesta etapa. Smoke manual em PowerShell, quando houver uma máquina Windows:

```powershell
dotnet publish src/Dante.Cli -c Release -o "$env:LOCALAPPDATA\dante\cli"
$dante = "$env:LOCALAPPDATA\dante\cli\dante.exe"
& $dante --version; $LASTEXITCODE                                                   # dante x.y.z, 0
& $dante esteira plano --repo dante --grupo engenharia --token x; $LASTEXITCODE    # erro sem eco do valor, 2
$plano = & $dante esteira plano --repo '@dante' --grupo engenharia --json | ConvertFrom-Json
$LASTEXITCODE; $plano.situacao; $plano.bloqueadores -join ','                       # 3, Bloqueado, a,b,c,d,e
```

O mesmo roteiro em Bash, executado no homelab em 2026-12-02 com a configuração do serviço (sem banco, App nem
política), deu código 3, stderr vazio e os gates (a)–(e) não configurados ou indeterminados, sem rede.
