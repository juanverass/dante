#!/usr/bin/env bash
# Smoke do cliente da CLI remota do D.A.N.T.E. (#365, AD-88) em Linux/macOS.
#
# Sem --url (padrão): só o cliente, sem host. Publica a CLI numa pasta temporária (ou usa DANTE_SMOKE_EXE), gera uma
# credencial de teste num cofre em arquivo temporário (DANTE_REMOTO_TOKEN_ARQUIVO) e confere versão, recusa de
# credencial por argumento, gerar sem sobrescrever (600/700, só o hash na saída), cofre inseguro, URL inválida ou sem
# TLS, porta fechada (6) e --json vazio em erro. Não liga serviço, não abre porta, não usa rede externa e não toca no
# cofre padrão (~/.config/dante/token-remoto). Tudo o que cria fica na pasta temporária, apagada no fim.
#
# Com --url (SÓ depois de uma ativação autorizada do host, ver docs/development/cli-remota-ativacao.md): consulta o
# host com a credencial já cadastrada no cofre do usuário (sem lê-la), confere o contrato v1, que uma credencial
# desconhecida sai 5, que http:// fora de loopback é recusado pelo cliente e, com --url-nome-errado, que um nome fora
# do certificado sai 6.
#
# Uso:
#   deploy/cli-remota/smoke-cliente.sh
#   DANTE_SMOKE_EXE=/caminho/dante deploy/cli-remota/smoke-cliente.sh
#   deploy/cli-remota/smoke-cliente.sh --url https://<host>/ --repo dante --grupo engenharia [--issue 359]
#       [--url-nome-errado https://<ip-do-host>/]
#
# Saída: uma linha "ok" ou "FALHA" por verificação, nunca o conteúdo da credencial; código 0 só se tudo passar.
set -euo pipefail

raiz=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
url="" repo="" grupo="" issue="" url_nome_errado=""
while [ $# -gt 0 ]; do
  case "$1" in
    --url) url=$2; shift 2 ;;
    --repo) repo=$2; shift 2 ;;
    --grupo) grupo=$2; shift 2 ;;
    --issue) issue=$2; shift 2 ;;
    --url-nome-errado) url_nome_errado=$2; shift 2 ;;
    *) echo "uso: $0 [--url https://host/ --repo R --grupo G [--issue N] [--url-nome-errado https://ip/]]" >&2; exit 2 ;;
  esac
done
if [ -n "$url" ] && { [ -z "$repo" ] || [ -z "$grupo" ]; }; then
  echo "--url exige --repo e --grupo" >&2; exit 2
fi

temporario=$(mktemp -d "${TMPDIR:-/tmp}/dante-smoke-XXXXXX")
trap 'rm -rf "$temporario"' EXIT
falhas=0 total=0

# O ambiente do smoke começa limpo das variáveis da CLI; cada chamada define as suas.
unset DANTE_MODO DANTE_REMOTO_URL DANTE_REMOTO_TOKEN_ARQUIVO

if [ -n "${DANTE_SMOKE_EXE:-}" ]; then
  dante=$DANTE_SMOKE_EXE
else
  dotnet publish "$raiz/src/Dante.Cli" -c Release -o "$temporario/cli" -m:1 --nologo -v quiet >/dev/null
  dante="$temporario/cli/dante"
fi

# executar <ambiente...> -- <argumentos...>: grava código, stdout e stderr em variáveis.
executar() {
  local ambiente=()
  while [ "$1" != "--" ]; do ambiente+=("$1"); shift; done
  shift
  set +e
  env -u DANTE_MODO -u DANTE_REMOTO_URL -u DANTE_REMOTO_TOKEN_ARQUIVO "${ambiente[@]}" \
    "$dante" "$@" >"$temporario/stdout" 2>"$temporario/stderr" </dev/null
  codigo=$?
  set -e
  saida=$(cat "$temporario/stdout")
  erros=$(cat "$temporario/stderr")
}

conferir() { # conferir <nome> <condição em bash>
  total=$((total + 1))
  if eval "$2"; then echo "ok    $1"; else echo "FALHA $1 (código $codigo)"; falhas=$((falhas + 1)); fi
}

modo_de() { if stat -c %a "$1" >/dev/null 2>&1; then stat -c %a "$1"; else stat -f %Lp "$1"; fi; }

plano=(esteira plano --repo dante --grupo engenharia --modo remoto)

if [ -z "$url" ]; then
  executar -- --version
  conferir "--version sai 0 com a versão" '[ $codigo -eq 0 ] && [[ $saida == dante\ * ]]'

  executar -- esteira plano --repo dante --grupo engenharia --token dcli_valorQueNaoPodeVoltar
  conferir "credencial por argumento é uso inválido (2) sem eco" \
    '[ $codigo -eq 2 ] && [ -z "$saida" ] && [[ $erros != *dcli_valor* ]]'

  executar DANTE_MODO=talvez -- esteira plano --repo dante --grupo engenharia
  conferir "DANTE_MODO inválido é uso inválido (2)" '[ $codigo -eq 2 ]'

  cofre="$temporario/cofre/token-remoto"
  executar DANTE_REMOTO_TOKEN_ARQUIVO="$cofre" -- remoto credencial gerar
  token=$(tr -d '\n' <"$cofre" 2>/dev/null || true)
  esperado="sha256:$(printf %s "$token" | sha256sum 2>/dev/null | cut -d' ' -f1 || printf %s "$token" | shasum -a 256 | cut -d' ' -f1)"
  conferir "credencial gerar sai 0 e imprime só o hash do token" \
    '[ $codigo -eq 0 ] && [[ $saida =~ ^sha256:[0-9a-f]{64}$ ]] && [ "$saida" = "$esperado" ]'
  conferir "o token não aparece no stdout nem no stderr" \
    '[ -n "$token" ] && [[ $saida != *"$token"* ]] && [[ $erros != *"$token"* ]]'
  conferir "cofre em arquivo 600, diretório 700" \
    '[ "$(modo_de "$cofre")" = 600 ] && [ "$(modo_de "$(dirname "$cofre")")" = 700 ]'

  executar DANTE_REMOTO_TOKEN_ARQUIVO="$cofre" -- remoto credencial gerar
  conferir "gerar de novo não sobrescreve (4)" \
    '[ $codigo -eq 4 ] && [ -z "$saida" ] && [ "$(tr -d "\n" <"$cofre")" = "$token" ]'

  executar DANTE_REMOTO_TOKEN_ARQUIVO="$cofre" -- "${plano[@]}"
  conferir "remoto sem DANTE_REMOTO_URL é configuração inválida (4)" '[ $codigo -eq 4 ] && [ -z "$saida" ]'

  for invalida in "http://example.invalid/" "https://usuario:s3gr3d0@example.invalid/" "https://example.invalid/?x=1"; do
    executar DANTE_REMOTO_TOKEN_ARQUIVO="$cofre" DANTE_REMOTO_URL="$invalida" -- "${plano[@]}"
    conferir "URL recusada pelo cliente (4): ${invalida%%:*}…" '[ $codigo -eq 4 ] && [[ $erros != *s3gr3d0* ]]'
  done

  executar DANTE_REMOTO_TOKEN_ARQUIVO="$cofre" DANTE_REMOTO_URL="https://127.0.0.1:9/" -- "${plano[@]}" --json
  conferir "porta fechada é falha do transporte (6), stdout vazio, sem cair para o local" \
    '[ $codigo -eq 6 ] && [ -z "$saida" ] && [[ $erros == erro:* ]]'

  executar DANTE_MODO=remoto DANTE_REMOTO_TOKEN_ARQUIVO="$cofre" DANTE_REMOTO_URL="https://127.0.0.1:9/" -- \
    esteira plano --repo dante --grupo engenharia
  conferir "DANTE_MODO=remoto vale sem --modo (6)" '[ $codigo -eq 6 ]'

  executar DANTE_REMOTO_TOKEN_ARQUIVO="$temporario/nao-existe" DANTE_REMOTO_URL="https://127.0.0.1:9/" -- "${plano[@]}"
  conferir "cofre sem credencial sai 5 sem enviar" '[ $codigo -eq 5 ]'

  chmod 640 "$cofre"
  executar DANTE_REMOTO_TOKEN_ARQUIVO="$cofre" DANTE_REMOTO_URL="https://127.0.0.1:9/" -- "${plano[@]}"
  conferir "arquivo legível pelo grupo é recusado (5)" '[ $codigo -eq 5 ] && [[ $erros != *"$token"* ]]'
  chmod 600 "$cofre"

  ln -s "$cofre" "$temporario/link"
  executar DANTE_REMOTO_TOKEN_ARQUIVO="$temporario/link" DANTE_REMOTO_URL="https://127.0.0.1:9/" -- "${plano[@]}"
  conferir "link simbólico no lugar do token é recusado (5)" '[ $codigo -eq 5 ]'

  chmod 770 "$(dirname "$cofre")"
  executar DANTE_REMOTO_TOKEN_ARQUIVO="$cofre" DANTE_REMOTO_URL="https://127.0.0.1:9/" -- "${plano[@]}"
  conferir "diretório gravável pelo grupo é recusado (5)" '[ $codigo -eq 5 ]'
  chmod 700 "$(dirname "$cofre")"
else
  extra=()
  [ -n "$issue" ] && extra=(--issue "$issue")
  consulta=(esteira plano --repo "$repo" --grupo "$grupo" "${extra[@]}" --modo remoto)

  # Credencial do cofre padrão do usuário (ou a de DANTE_REMOTO_TOKEN_ARQUIVO, se já estiver no ambiente de quem chama).
  arquivo_do_usuario=()
  [ -n "${DANTE_SMOKE_TOKEN_ARQUIVO:-}" ] && arquivo_do_usuario=(DANTE_REMOTO_TOKEN_ARQUIVO="$DANTE_SMOKE_TOKEN_ARQUIVO")
  executar "${arquivo_do_usuario[@]}" DANTE_REMOTO_URL="$url" -- "${consulta[@]}" --json
  conferir "plano remoto sai 0 ou 3 com o contrato dante.esteira.plano/v1" \
    '{ [ $codigo -eq 0 ] || [ $codigo -eq 3 ]; } && [[ $saida == *"\"formato\": \"dante.esteira.plano/v1\""* ]] && [ -z "$erros" ]'

  executar DANTE_REMOTO_TOKEN_ARQUIVO="$temporario/desconhecida" -- remoto credencial gerar
  executar DANTE_REMOTO_TOKEN_ARQUIVO="$temporario/desconhecida" DANTE_REMOTO_URL="$url" -- "${consulta[@]}"
  conferir "credencial não declarada no host sai 5 (401)" '[ $codigo -eq 5 ] && [ -z "$saida" ]'

  inseguro="http://${url#https://}"
  executar "${arquivo_do_usuario[@]}" DANTE_REMOTO_URL="$inseguro" -- "${consulta[@]}"
  conferir "o cliente não rebaixa para http:// fora de loopback (4)" '[ $codigo -eq 4 ]'

  if [ -n "$url_nome_errado" ]; then
    executar "${arquivo_do_usuario[@]}" DANTE_REMOTO_URL="$url_nome_errado" -- "${consulta[@]}"
    conferir "nome fora do certificado é recusado no TLS (6)" '[ $codigo -eq 6 ] && [[ $erros == *TLS* ]]'
  fi
fi

echo "smoke da CLI remota: $((total - falhas))/$total ok"
[ "$falhas" -eq 0 ]
