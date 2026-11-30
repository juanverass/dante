#!/usr/bin/env bash
# Sandbox de SO do spike #335: bubblewrap dentro de um scope systemd transitório do usuário.
#
# Isolamento:
#   - namespaces de usuário, PID, rede, IPC, UTS e cgroup (--unshare-all); sem rede: só `lo`;
#   - ambiente limpo (--clearenv) e /etc sintético mínimo (passwd/hosts próprios, CAs e dotnet);
#   - raiz do sandbox só leitura (--remount-ro /): pontos de montagem criados pelo bwrap (ex.: o caminho do .git
#     comum) não viram área gravável; /usr só leitura; /tmp, /run e /home privados (tmpfs); HOME próprio do agente;
#   - ÚNICA raiz gravável: o workspace em /work (modo escrita) — em modo leitura, /work é só leitura;
#   - saída de rede só pelo proxy do host (socket Unix em /run/egress), com allowlist lá;
#   - PostgreSQL descartável, quando pedido, só por socket Unix em /run/pg;
#   - scope systemd: prazo (RuntimeMaxSec), memória e número de tarefas; parar o scope mata a árvore.
#
# Variáveis:
#   SPK_WORKSPACE  diretório do host montado em /work (obrigatório)
#   SPK_ESTADO     diretório do host com home/ (HOME do agente) e egress/ (socket do proxy) (obrigatório)
#   SPK_MODO       escrita | leitura                     (padrão: leitura)
#   SPK_REDE       provider | nenhuma                    (padrão: nenhuma)
#   SPK_PG         diretório do host com o socket do PostgreSQL descartável (opcional)
#   SPK_NUGET      diretório de pacotes NuGet do host, montado só leitura (opcional)
#   SPK_GIT_RO     diretório Git comum do repositório, montado SÓ LEITURA no mesmo caminho (opcional):
#                  dá status/diff/log ao agente; commit, refs e push continuam impossíveis
#   SPK_PRAZO      segundos de vida do scope             (padrão: 1800)
#   SPK_UNIDADE    nome do scope                         (padrão: spike335-<pid>)
#   SPK_CLAUDE     binário do Claude Code no host        (padrão: resolve ~/.local/bin/claude)
# Uso: sandbox.sh <comando> [args...]
set -euo pipefail

aqui="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
: "${SPK_WORKSPACE:?}" "${SPK_ESTADO:?}"
modo="${SPK_MODO:-leitura}"
rede="${SPK_REDE:-nenhuma}"
prazo="${SPK_PRAZO:-1800}"
unidade="${SPK_UNIDADE:-spike335-$$}"
claude_bin="${SPK_CLAUDE:-$(readlink -f "$HOME/.local/bin/claude")}"

etc="$SPK_ESTADO/etc"
mkdir -p "$SPK_ESTADO/home" "$SPK_ESTADO/egress" "$etc"
printf 'agente:x:%s:%s:agente:/home/agente:/usr/bin/bash\n' "$(id -u)" "$(id -g)" > "$etc/passwd"
printf 'agente:x:%s:\n' "$(id -g)" > "$etc/group"
printf '127.0.0.1 localhost\n::1 localhost\n' > "$etc/hosts"
printf 'passwd: files\ngroup: files\nhosts: files\n' > "$etc/nsswitch.conf"

case "$modo" in
  escrita) work=(--bind "$SPK_WORKSPACE" /work) ;;
  leitura) work=(--ro-bind "$SPK_WORKSPACE" /work) ;;
  *) echo "SPK_MODO inválido: $modo" >&2; exit 2 ;;
esac

extras=()
[[ -n "${SPK_PG:-}" ]] && extras+=(--bind "$SPK_PG" /run/pg)
[[ -n "${SPK_GIT_RO:-}" ]] && extras+=(--ro-bind "$SPK_GIT_RO" "$SPK_GIT_RO" --setenv GIT_CONFIG_NOSYSTEM 1)
[[ -n "${SPK_NUGET:-}" ]] && extras+=(--ro-bind "$SPK_NUGET" /home/agente/.nuget/packages --setenv NUGET_PACKAGES /home/agente/.nuget/packages)

env_rede=()
init='exec "$@"'
if [[ "$rede" == provider ]]; then
  extras+=(--bind "$SPK_ESTADO/egress" /run/egress)
  env_rede=(--setenv HTTPS_PROXY http://127.0.0.1:3128 --setenv HTTP_PROXY http://127.0.0.1:3128
            --setenv https_proxy http://127.0.0.1:3128 --setenv http_proxy http://127.0.0.1:3128)
  init='python3 /opt/spike/ponte_proxy.py /run/egress/egress.sock 3128 & for _ in $(seq 50); do (exec 3<>/dev/tcp/127.0.0.1/3128) 2>/dev/null && break; sleep 0.1; done; exec "$@"'
fi

# --expand-environment=no é obrigatório: sem ele o systemd-run troca ${VAR}/$VAR dos argumentos (inclusive do prompt)
# por valores do ambiente do HOST — um prompt com ${Telegram__BotToken} receberia o token. A AD-63 já usa a flag.
exec systemd-run --user --scope --quiet --collect --expand-environment=no --unit="$unidade" \
  -p RuntimeMaxSec="$prazo" -p MemoryMax=8G -p TasksMax=1024 -- \
  bwrap --unshare-all --die-with-parent --new-session --clearenv \
    --ro-bind /usr /usr --symlink usr/bin /bin --symlink usr/sbin /sbin --symlink usr/lib /lib --symlink usr/lib64 /lib64 \
    --proc /proc --dev /dev --tmpfs /tmp --tmpfs /run --tmpfs /home --dir /etc \
    --ro-bind /etc/ssl /etc/ssl --ro-bind /etc/ca-certificates /etc/ca-certificates --ro-bind /etc/dotnet /etc/dotnet \
    --ro-bind /etc/alternatives /etc/alternatives --ro-bind /etc/ld.so.cache /etc/ld.so.cache --ro-bind /etc/localtime /etc/localtime \
    --ro-bind "$etc/passwd" /etc/passwd --ro-bind "$etc/group" /etc/group --ro-bind "$etc/hosts" /etc/hosts \
    --ro-bind "$etc/nsswitch.conf" /etc/nsswitch.conf \
    --bind "$SPK_ESTADO/home" /home/agente \
    --ro-bind "$aqui" /opt/spike --ro-bind "$claude_bin" /opt/claude/claude \
    "${work[@]}" "${extras[@]}" \
    --remount-ro / \
    --chdir /work --hostname sandbox \
    --setenv HOME /home/agente --setenv USER agente --setenv PATH /opt/claude:/usr/bin:/bin \
    --setenv LANG C.UTF-8 --setenv TMPDIR /tmp --setenv CLAUDE_CONFIG_DIR /home/agente/.claude \
    --setenv DISABLE_AUTOUPDATER 1 --setenv CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC 1 --setenv DISABLE_TELEMETRY 1 \
    --setenv DOTNET_CLI_TELEMETRY_OPTOUT 1 --setenv DOTNET_NOLOGO 1 --setenv DOTNET_SKIP_FIRST_TIME_EXPERIENCE 1 \
    --setenv DOTNET_CLI_HOME /home/agente --setenv MSBUILDDISABLENODEREUSE 1 \
    "${env_rede[@]}" \
    -- /usr/bin/bash -c "$init" sandbox "$@"
