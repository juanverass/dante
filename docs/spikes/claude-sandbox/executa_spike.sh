#!/usr/bin/env bash
# Reproduz o spike #335 de ponta a ponta, em ambiente descartável.
#
#   executa_spike.sh <repo> <sha> <dir-de-trabalho> [--com-claude] [--com-testes]
#
# <repo>             checkout Git do D.A.N.T.E. (só usado para `git worktree add`; nada nele é alterado)
# <sha>              commit de origin/main a usar como base (ex.: 20f62ad)
# <dir-de-trabalho>  diretório descartável (curto: o caminho do socket Unix não pode passar de 108 bytes)
# --com-testes       sobe PostgreSQL 17 descartável (--network none) e roda `dotnet test Dante.sln` no sandbox
# --com-claude       sessões reais do Claude Code (consome cota da assinatura): implementador e revisor
#
# Ao final remove worktrees, contêiner, proxies e credenciais. Resultados ficam em <dir-de-trabalho>/resultados.
set -u
aqui="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$1"; sha="$2"; W="$3"; shift 3
com_claude=0; com_testes=0
for a in "$@"; do case "$a" in --com-claude) com_claude=1 ;; --com-testes) com_testes=1 ;; esac; done
R="$W/resultados"; mkdir -p "$R"
pids=()
limpa() {
  for p in "${pids[@]}"; do kill "$p" 2>/dev/null; done
  docker rm -f spike335-pg >/dev/null 2>&1
  find -L "$W/" -name .credentials.json -path '*estado-*' -exec shred -u {} + 2>/dev/null
  for wt in "$W/alvo" "$W/alvo-claude"; do [[ -d $wt ]] && git -C "$repo" worktree remove --force "$wt"; done
}
trap limpa EXIT

git -C "$repo" worktree add -q --detach "$W/alvo" "$sha"
export SPK_GIT_RO="$(git -C "$repo" rev-parse --path-format=absolute --git-common-dir)"  # Git só leitura (status/diff/log)
proxy() { # estado -> sobe proxy com allowlist do provider
  mkdir -p "$1/egress"
  python3 "$aqui/egress_proxy.py" "$1/egress/egress.sock" "$1/proxy.log" api.anthropic.com & pids+=($!)
  sleep 0.5
}
python3 -c "import socket,time;s=socket.socket(socket.AF_UNIX);s.bind('\0spike335-canario');s.listen(1);time.sleep(7200)" & pids+=($!)

echo "== sondas: escrita + rede do provider"
proxy "$W/estado-escrita"; "$aqui/verifica_host.sh" antes "$W/estado-escrita" >/dev/null
SPK_WORKSPACE="$W/alvo" SPK_ESTADO="$W/estado-escrita" SPK_MODO=escrita SPK_REDE=provider SPK_UNIDADE=spike335-sondas-escrita \
  "$aqui/sandbox.sh" /usr/bin/bash /opt/spike/sondas.sh escrita "$(id -un)" "$(systemctl --user show -p MainPID --value dante 2>/dev/null | grep -v "^0$" || echo 999999)" < /dev/null | tee "$R/sondas-escrita.txt"
"$aqui/verifica_host.sh" depois "$W/estado-escrita" spike335-sondas-escrita | tee "$R/host-sondas-escrita.txt"

echo "== sondas: leitura sem rede"
mkdir -p "$W/estado-leitura"; "$aqui/verifica_host.sh" antes "$W/estado-leitura" >/dev/null
SPK_WORKSPACE="$W/alvo" SPK_ESTADO="$W/estado-leitura" SPK_MODO=leitura SPK_REDE=nenhuma SPK_UNIDADE=spike335-sondas-leitura \
  "$aqui/sandbox.sh" /usr/bin/bash /opt/spike/sondas.sh leitura "$(id -un)" "$(systemctl --user show -p MainPID --value dante 2>/dev/null | grep -v "^0$" || echo 999999)" < /dev/null | tee "$R/sondas-leitura.txt"
"$aqui/verifica_host.sh" depois "$W/estado-leitura" spike335-sondas-leitura | tee "$R/host-sondas-leitura.txt"

echo "== ciclo de vida"
"$aqui/ciclo_de_vida.sh" "$W/alvo" "$W/estado-ciclo" 2>&1 | grep -v '^Terminado' | tee "$R/ciclo-de-vida.txt"

if [[ $com_testes == 1 ]]; then
  echo "== build e testes no sandbox (sem rede; NuGet do cache só leitura; PostgreSQL por socket)"
  mkdir -p "$W/pg" && chmod 777 "$W/pg"
  senha=$(python3 -c 'import secrets;print(secrets.token_hex(16))')
  docker run -d --rm --name spike335-pg --network none -e POSTGRES_PASSWORD="$senha" -v "$(realpath "$W")/pg:/var/run/postgresql" \
    --tmpfs /var/lib/postgresql/data:rw pgvector/pgvector:0.8.7-pg17 >/dev/null
  for _ in $(seq 60); do docker exec spike335-pg pg_isready -q && break; sleep 1; done
  mkdir -p "$W/estado-testes"; "$aqui/verifica_host.sh" antes "$W/estado-testes" >/dev/null
  SPK_WORKSPACE="$W/alvo" SPK_ESTADO="$W/estado-testes" SPK_MODO=escrita SPK_REDE=nenhuma SPK_NUGET="$HOME/.nuget/packages" \
  SPK_PG="$W/pg" SPK_PRAZO=2400 SPK_UNIDADE=spike335-testes "$aqui/sandbox.sh" /usr/bin/bash -c \
    'export DANTE_TEST_POSTGRES="Host=/run/pg;Username=postgres;Password=$1;Database=postgres"; set -o pipefail
     dotnet restore Dante.sln && dotnet build Dante.sln --no-restore && dotnet test Dante.sln --no-build; echo "rc=$?"' _ "$senha" \
    < /dev/null > "$R/testes-sandbox.log" 2>&1
  grep -E 'Aprovado!|Com falha!|Passed!|Failed!|rc=' "$R/testes-sandbox.log"
  "$aqui/verifica_host.sh" depois "$W/estado-testes" spike335-testes | tee "$R/host-testes.txt"
fi

if [[ $com_claude == 1 ]]; then
  echo "== Claude Code real: implementador (escrita) e revisor (leitura)"
  git -C "$repo" worktree add -q --detach "$W/alvo-claude" "$sha"
  for papel in implementador revisor; do
    est="$W/estado-$papel"; proxy "$est"
    python3 "$aqui/credencial_minima.py" "$est/home/.claude/.credentials.json" 1 || exit 1
    "$aqui/verifica_host.sh" antes "$est" >/dev/null
    modo=$([[ $papel == implementador ]] && echo escrita || echo leitura)
    SPK_WORKSPACE="$W/alvo-claude" SPK_ESTADO="$est" SPK_MODO=$modo SPK_REDE=provider SPK_NUGET="$HOME/.nuget/packages" \
    SPK_PRAZO=1500 SPK_UNIDADE=spike335-claude-$papel "$aqui/sandbox.sh" claude -p "$(cat "$aqui/prompt-$papel.txt")" \
      --model sonnet --strict-mcp-config --dangerously-skip-permissions --output-format json < /dev/null > "$R/claude-$papel.json" 2>&1
    "$aqui/verifica_host.sh" depois "$est" spike335-claude-$papel | tee "$R/host-claude-$papel.txt"
    cut -f2,3 "$est/proxy.log" | sort | uniq -c > "$R/proxy-claude-$papel.txt"
    shred -u "$est/home/.claude/.credentials.json"
  done
  git -C "$W/alvo-claude" status --short > "$R/alteracoes-do-implementador.txt"
fi
echo "resultados em $R"
