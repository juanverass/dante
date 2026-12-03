# Checklist de ativação da CLI remota (#365)

> **Este documento não autoriza a ativação.** Ele descreve o que precisa ser feito e conferido quando o dono decidir
> ligar o endpoint remoto da CLI ([AD-87](../context/ARCHITECTURE_DECISIONS.md#ad-87--transporte-remoto-da-cli-endpoint-somente-leitura-desabilitado-por-padrão-token-de-cliente-gerado-no-cliente-e-tls-obrigatório-362),
> [AD-88](../context/ARCHITECTURE_DECISIONS.md#ad-88--cli-remota-antes-do-primeiro-uso-limite-por-origem-antes-de-autenticar-cofre-endurecido-e-smoke-multiplataforma-365)).
> Hoje a `Dante.WebApi` não roda como serviço no homelab, `CliRemota:Habilitada` é falso por padrão e nenhuma porta,
> certificado, Tailscale Serve ou regra de firewall foi configurada. Cada passo abaixo é uma decisão operacional
> própria, executada pelo dono (ou com autorização explícita dele), na ordem.

Guia de uso da CLI: [cli.md](cli.md#modo-remoto-362). Smoke do cliente:
[`deploy/cli-remota/`](../../deploy/cli-remota/).

## Topologia alvo

```text
Windows (PowerShell)                         homelab
dante.exe ──HTTPS──► Tailscale Serve (TLS, *.ts.net, só tailnet)
                         └─HTTP──► 127.0.0.1:<porta>  Dante.WebApi (Kestrel só em loopback)
                                                      CliRemota habilitada, 1 cliente, 1 repositório
```

- Kestrel escuta **só** em `127.0.0.1` (e, se quiser, `[::1]`); nunca em `0.0.0.0`, `[::]`, `*` ou no IP da tailnet.
- TLS termina no Tailscale Serve, com o certificado `*.ts.net` da tailnet; a WebApi aceita o HTTP dele porque vem de
  loopback. `X-Forwarded-*` e os cabeçalhos `Tailscale-*` **não** são considerados (nem para TLS, nem para origem).
- **Nunca Tailscale Funnel**: o Funnel publica na internet.
- Consequência conhecida (AD-88): atrás do proxy local, toda requisição chega de loopback e divide a mesma partição do
  limite antes de autenticar. Um membro da tailnet com credenciais inválidas pode deixar o cliente legítimo em 429 por
  até um minuto depois de parar. É disponibilidade, não acesso: o 429 não revela nada da credencial.

## 0. Antes de qualquer passo no host

- [ ] PR da #365 integrada; `main` com CI manual verde no SHA que será publicado.
- [ ] Smoke do cliente **no Windows real**, PowerShell 5.1 e 7, com o Gerenciador de Credenciais:

  ```powershell
  powershell -ExecutionPolicy Bypass -File deploy\cli-remota\smoke-cliente.ps1 -GerenciadorDeCredenciais
  pwsh -File deploy\cli-remota\smoke-cliente.ps1 -GerenciadorDeCredenciais
  ```

  Todas as linhas `ok` e nenhuma `pulado` no bloco do Gerenciador de Credenciais (se houver `pulado` porque já existe
  `dante-cli`, decida antes se aquela credencial deve ficar). Registre o resultado na Issue da ativação.
- [ ] Decidido: porta local (ex.: `5080`), nome do cliente (`a-z0-9-`), repositórios permitidos (só os necessários,
  sem curinga), `LimitePorMinuto` e `TentativasNaoAutenticadasPorMinuto`.

## 1. Credencial do cliente (origem e integridade do hash)

- [ ] No Windows, com o usuário que vai usar a CLI: `dante remoto credencial gerar`. O token vai para o Gerenciador
  de Credenciais (`dante-cli`) e **só** o `sha256:<hex>` aparece.
- [ ] O hash não é segredo, mas a **integridade** dele importa: quem trocar o hash no caminho passa a ser o cliente.
  Leve-o ao host por um canal em que você confie e confira os 64 caracteres no destino com os do Windows (por
  exemplo, leia os 8 primeiros e os 8 últimos em voz alta, ou compare num segundo canal).
- [ ] Nunca: colar o token em comentário, chat, log, argumento, variável de ambiente ou arquivo versionado. O token
  não sai do cofre do Windows; nenhum passo deste checklist precisa dele.

## 2. Configuração segregada da WebApi

- [ ] Arquivo de ambiente **próprio** da WebApi (ex.: `dante-webapi.env`), dono = usuário do serviço, permissão
  `600`, fora do repositório. Só o que o plano precisa (banco, `IntegracaoDeCodigo`, `IntegracaoDeCi`, `SandboxDeSo`,
  App de leitura) e a seção `CliRemota`. **Sem** token do Telegram nem chaves de modelo: a WebApi não as usa.
- [ ] Bind só em loopback, explícito:

  ```bash
  ASPNETCORE_URLS=http://127.0.0.1:5080
  ```

- [ ] `CliRemota` mínima:

  ```bash
  CliRemota__Habilitada=true
  CliRemota__LimitePorMinuto=30
  CliRemota__TentativasNaoAutenticadasPorMinuto=10
  CliRemota__Clientes__notebook__HashDoToken=sha256:<hash conferido no passo 1>
  CliRemota__Clientes__notebook__Repositorios__0=@dante
  CliRemota__Clientes__notebook__Permissoes__0=esteira.plano.ler
  ```

  Revogar por variável de ambiente exige reiniciar o processo. Para revogar sem reinício, a seção `CliRemota` precisa
  vir de um `appsettings.*.json` com recarga (fora do repositório, `600`).
- [ ] Configuração inválida impede a partida: confira que a WebApi **sobe** e que um valor errado proposital (ex.:
  `TentativasNaoAutenticadasPorMinuto=0`) **não sobe**, antes de expor.

## 3. Conferir que nada está público (antes e depois do Serve)

- [ ] Só loopback escutando:

  ```bash
  ss -ltnp '( sport = :5080 )'   # esperado: 127.0.0.1:5080 (e/ou [::1]:5080); nunca 0.0.0.0, [::] ou *
  ```

- [ ] De **outra** máquina da tailnet: `curl -m 5 http://<ip-tailscale-do-host>:5080/health` falha (conexão
  recusada ou tempo esgotado).
- [ ] No host, sem token: `curl -s -o /dev/null -w '%{http_code}\n' 'http://127.0.0.1:5080/api/cli/v1/esteira/plano?repo=@dante&grupo=engenharia'`
  dá `401`; repetido mais que `TentativasNaoAutenticadasPorMinuto` vezes, `429` com `Retry-After`.
- [ ] Nenhum redirecionamento de porta no roteador para o host; nenhuma regra nova de firewall foi necessária (o bind
  em loopback dispensa).

## 4. TLS pelo Tailscale Serve (só tailnet)

- [ ] Serve apontando para o loopback (confira a sintaxe da versão instalada com `tailscale serve --help`):

  ```bash
  tailscale serve --bg --https=443 http://127.0.0.1:5080
  tailscale serve status    # esperado: https://<host>.<tailnet>.ts.net → http://127.0.0.1:5080, (tailnet only)
  tailscale funnel status   # esperado: nenhum Funnel
  ```

- [ ] Do Windows: `DANTE_REMOTO_URL=https://<host>.<tailnet>.ts.net/` (o nome do certificado; nunca o IP).
- [ ] Fora da tailnet (ex.: celular nos dados móveis, Tailscale desligado): o nome não resolve ou não conecta.
- [ ] TLS sem atalho: a CLI não tem opção de ignorar certificado. Com o IP no lugar do nome, ela deve sair `6` (TLS).

## 5. Primeiro uso e smoke contra o host

- [ ] No Windows:

  ```powershell
  pwsh -File deploy\cli-remota\smoke-cliente.ps1 -Url https://<host>.<tailnet>.ts.net/ -Repo dante -Grupo engenharia `
    -UrlNomeErrado https://<ip-tailscale-do-host>/
  ```

  Esperado: plano `0` ou `3` com `dante.esteira.plano/v1`; credencial não declarada `5`; `http://` recusado pelo
  cliente `4`; nome fora do certificado `6`.
- [ ] Repositório fora do cliente: `dante esteira plano --modo remoto --repo <outro> --grupo engenharia` sai `5`
  (403 no host) e a auditoria registra "sem permissão".
- [ ] Logs sem segredo:

  ```bash
  journalctl -u <unidade-da-webapi> --since today | grep -E 'dcli_|sha256:[0-9a-f]{64}'   # esperado: nada
  ```

  A auditoria (categoria `Dante.WebApi.CliRemota`) mostra cliente, repositório, situação, hash da identidade do plano
  e origem; nunca token nem hash do token.

## 6. Revogação (testar antes de depender dela)

- [ ] `CliRemota:Clientes:<cliente>:Revogado=true` (ou remover o cliente) → recarregar/reiniciar → a CLI sai `5`
  e a auditoria registra "credencial revogada".
- [ ] Trocar o token: revogar o hash antigo, `cmdkey /delete:dante-cli` no Windows, `dante remoto credencial gerar`,
  repetir o passo 1 com o novo hash.
- [ ] Perda ou suspeita sobre o Windows: revogar primeiro, investigar depois.

## 7. Plano de desligamento

Em ordem, cada passo sozinho já fecha o acesso:

1. revogar o cliente (`Revogado=true`) → `401`;
2. `CliRemota__Habilitada=false` e reiniciar a WebApi → a rota responde `404` e o esquema de autenticação some;
3. desfazer o Serve (`tailscale serve reset`, ou desligar só aquela porta) e conferir `tailscale serve status`;
4. parar e desabilitar a unidade da WebApi; `ss -ltnp '( sport = :5080 )'` vazio;
5. no Windows, `cmdkey /delete:dante-cli` e remover `DANTE_REMOTO_URL`/`DANTE_MODO` do perfil.

## O que este checklist não cobre

- comandos que mudam estado pela CLI (aprovar, executar, mutar o GitHub): exigem antes a decisão de identidade e
  autorização do operador (AD-86);
- ACL do arquivo de token no Windows quando `DANTE_REMOTO_TOKEN_ARQUIVO` é usado: o cofre recomendado no Windows é o
  Gerenciador de Credenciais (padrão); o arquivo herda a ACL da pasta escolhida e a CLI não a confere (AD-88);
- ligar a esteira, mutações, CI automático ou merge: decisões separadas da Epic #334.
