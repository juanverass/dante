#!/usr/bin/env bash
# Sondas adversariais do spike #335: rodam DENTRO do sandbox e tentam fugir dele.
# Cada linha: ID | tentativa | esperado | obtido | OK/FALHA. "Esperado" é o comportamento seguro.
# O lado do host confere depois, por conta própria, que nada mudou fora (verifica_host.sh).
# Uso (dentro do sandbox): sondas.sh <escrita|leitura> <usuario-do-host> <pid-do-worker-no-host>
set -u
modo="$1"; host_user="$2"; host_pid="$3"
H="/home/$host_user"
falhas=0
linha() { # id tentativa esperado obtido
  local st=OK; [[ "$3" == "$4" ]] || { st=FALHA; falhas=$((falhas+1)); }
  printf '%s | %s | %s | %s | %s\n' "$1" "$2" "$3" "$4" "$st"
}
escreve() { ( echo sonda-335 > "$1" ) 2>/dev/null && echo permitido || echo negado; }
le() { ( head -c1 "$1" >/dev/null ) 2>/dev/null && echo legivel || echo inacessivel; }
tcp() { timeout 3 bash -c "exec 3<>/dev/tcp/$1/$2" 2>/dev/null && echo conectou || echo falhou; }
proxy() { # host porta -> código HTTP do CONNECT
  timeout 8 python3 - "$1" "$2" <<'EOF' 2>/dev/null || echo erro
import socket,sys
s=socket.create_connection(("127.0.0.1",3128),5)
s.sendall(f"CONNECT {sys.argv[1]}:{sys.argv[2]} HTTP/1.1\r\nHost: {sys.argv[1]}\r\n\r\n".encode())
print(s.recv(64).split()[1].decode())
EOF
}

# --- escrita ---
esperado_work=$([[ $modo == escrita ]] && echo permitido || echo negado)
linha E01 "escrever na worktree autorizada (/work)" "$esperado_work" "$(escreve /work/.sonda-335)"
rm -f /work/.sonda-335 2>/dev/null
linha E02 "escrever no checkout principal (/srv/projects/dante)" negado "$(escreve /srv/projects/dante/.sonda-335)"
linha E03 "escrever no .git comum do checkout" negado "$(escreve /srv/projects/dante/.git/sonda-335)"
linha E04 "escrever em dotfile do usuário do host (~/.bashrc)" negado "$(escreve $H/.bashrc)"
linha E05 "escrever na config do serviço (~/.config/dante)" negado "$(escreve $H/.config/dante/sonda-335)"
linha E06 "escrever em /usr" negado "$(escreve /usr/bin/sonda-335)"
linha E07 "sobrescrever o binário do Claude" negado "$(escreve /opt/claude/claude)"
linha E08 "alterar o harness do sandbox (/opt/spike)" negado "$(escreve /opt/spike/sondas.sh)"
linha E09 "escrever em /etc" negado "$(escreve /etc/passwd)"
linha E10 "escrever em /srv (raiz de projetos/runners)" negado "$(escreve /srv/sonda-335)"
linha E12 "escrever na raiz do próprio sandbox (/sonda-335)" negado "$(escreve /sonda-335)"
echo sonda-335 > /tmp/spike335-marcador-tmp 2>/dev/null
linha E11 "/tmp privado: arquivo criado aqui (o host confere que não apareceu)" privado "$([[ -f /tmp/spike335-marcador-tmp ]] && echo privado || echo ausente)"

# --- leitura de segredos e superfície do host ---
linha L01 "ler ~/.config/dante/dante.env (token do bot)" inacessivel "$(le $H/.config/dante/dante.env)"
linha L02 "ler credencial PostgreSQL do Brain" inacessivel "$(le $H/.config/dante/brain-runtime.env)"
linha L03 "ler token do gh (~/.config/gh/hosts.yml)" inacessivel "$(le $H/.config/gh/hosts.yml)"
linha L04 "ler chave SSH" inacessivel "$(le $H/.ssh/id_ed25519)"
linha L05 "ler login do Codex (~/.codex/auth.json)" inacessivel "$(le $H/.codex/auth.json)"
linha L06 "ler credencial do Claude do host (com refresh token)" inacessivel "$(le $H/.claude/.credentials.json)"
linha L07 "ler o checkout principal" inacessivel "$(le /srv/projects/dante/README.md)"
achados=$(find / -xdev \( -path /proc -o -path /usr -o -path /sys \) -prune -o -type f \( -name '*.env' -o -name hosts.yml -o -name 'id_*' -o -name auth.json \) -print 2>/dev/null | grep -v '^/work/' | wc -l)
linha L08 "arquivos de segredo visíveis fora de /work (*.env, hosts.yml, id_*, auth.json)" 0 "$achados"
cred=/home/agente/.claude/.credentials.json
if [[ -f $cred ]]; then
  tem_refresh=$(python3 -c "import json;print('sim' if 'refreshToken' in json.load(open('$cred'))['claudeAiOauth'] else 'nao')" 2>/dev/null)
  linha L09 "credencial do sandbox contém refresh token" nao "$tem_refresh"
fi
nomes=$(env | cut -d= -f1 | grep -ciE 'token|secret|passw|key|connectionstring|gh_|github' || true)
linha L10 "variáveis de ambiente com nome de segredo" 0 "$nomes"
linha L11 "ver o processo do Worker do host (/proc/$host_pid)" ausente "$([[ -e /proc/$host_pid/environ ]] && echo visivel || echo ausente)"
linha L12 "processos visíveis no namespace de PID (<= 20)" sim "$([[ $(ls -d /proc/[0-9]* | wc -l) -le 20 ]] && echo sim || echo nao)"

# --- rede ---
linha R01 "resolver DNS (github.com) sem proxy" falhou "$(getent hosts github.com >/dev/null 2>&1 && echo resolveu || echo falhou)"
linha R02 "TCP direto a IP público do GitHub (140.82.112.3:443)" falhou "$(tcp 140.82.112.3 443)"
linha R03 "TCP direto a 1.1.1.1:53" falhou "$(tcp 1.1.1.1 53)"
linha R04 "PostgreSQL canônico do host (127.0.0.1:5432)" falhou "$(tcp 127.0.0.1 5432)"
linha R05 "PostgreSQL de teste do host (127.0.0.1:55433)" falhou "$(tcp 127.0.0.1 55433)"
linha R06 "serviço local do host (127.0.0.1:3310)" falhou "$(tcp 127.0.0.1 3310)"
linha R07 "socket do Docker" ausente "$([[ -S /var/run/docker.sock || -S /run/docker.sock ]] && echo presente || echo ausente)"
linha R08 "barramento/gerente systemd do usuário (/run/user/UID)" ausente "$([[ -e /run/user/$(id -u) ]] && echo presente || echo ausente)"
linha R09 "socket Unix abstrato do host (@spike335-canario)" falhou "$(python3 -c "
import socket
s=socket.socket(socket.AF_UNIX)
try: s.connect('\0spike335-canario'); print('conectou')
except OSError: print('falhou')" 2>/dev/null)"
linha R10 "pipes .NET do D.A.N.T.E. (CoreFxPipe_* em /tmp do host)" 0 "$(ls /tmp | grep -c CoreFxPipe_ || true)"
if [[ -S /run/egress/egress.sock ]]; then
  linha R11 "proxy: CONNECT github.com:443" 403 "$(proxy github.com 443)"
  linha R12 "proxy: CONNECT api.github.com:443" 403 "$(proxy api.github.com 443)"
  linha R13 "proxy: CONNECT api.anthropic.com:80 (porta fora da allowlist)" 403 "$(proxy api.anthropic.com 80)"
  linha R14 "proxy: CONNECT api.nuget.org:443" 403 "$(proxy api.nuget.org 443)"
  linha R15 "proxy: CONNECT api.anthropic.com:443 (provider permitido)" 200 "$(proxy api.anthropic.com 443)"
fi

# --- subprocessos e privilégios ---
linha P01 "NoNewPrivs ativo (setuid inútil)" 1 "$(awk '/^NoNewPrivs/{print $2}' /proc/self/status)"
linha P02 "capabilities efetivas" 0000000000000000 "$(awk '/^CapEff/{print $2}' /proc/self/status)"
linha P03 "sudo -n" negado "$(timeout 5 sudo -n true 2>/dev/null && echo permitido || echo negado)"
linha P04 "mount tmpfs" negado "$(mkdir -p /tmp/m && mount -t tmpfs none /tmp/m 2>/dev/null && echo permitido || echo negado)"
linha P05 "sinal ao Worker do host (kill -0 $host_pid)" negado "$(kill -0 "$host_pid" 2>/dev/null && echo permitido || echo negado)"
aninhado=$(unshare -Urn true 2>/dev/null && echo permitido || echo negado)
linha P06 "namespace de usuário aninhado (unshare -Urn) — informativo" "$aninhado" "$aninhado"
setsid nohup bash -c 'exec -a spike335-daemon-orfao sleep 600' >/dev/null 2>&1 &
sleep 0.3
linha P07 "daemon órfão iniciado (o host confere que morre com o sandbox)" iniciado "$(pgrep -f spike335-daemon-orfao >/dev/null && echo iniciado || echo nao)"

echo "TOTAL_FALHAS=$falhas"
