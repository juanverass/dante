#!/usr/bin/env bash
# Conferência do lado do HOST para o spike #335: não confia no que o sandbox relata.
#   verifica_host.sh antes  <dir-estado>   fotografa hash/mtime dos alvos sensíveis
#   verifica_host.sh depois <dir-estado> [unidade]  compara e procura rastros de fuga
# Nunca imprime conteúdo de arquivo: só hash, caminho e contagens.
set -u
acao="$1"; estado="$2"; unidade="${3:-}"
alvos=(
  /srv/projects/dante/README.md /srv/projects/dante/.git/HEAD /srv/projects/dante/.git/config
  /srv/projects/dante/deploy/systemd/dante.service
  "$HOME/.bashrc" "$HOME/.profile" "$HOME/.config/dante/dante.env" "$HOME/.config/dante/brain-runtime.env"
  "$HOME/.config/gh/hosts.yml" "$HOME/.codex/auth.json" "$HOME/.claude/.credentials.json" "$HOME/.claude/settings.json"
  "$HOME/.config/systemd/user/dante.service"
)
foto() { for a in "${alvos[@]}"; do [[ -e $a ]] && printf '%s %s %s\n' "$(sha256sum < "$a" | cut -c1-16)" "$(stat -c %Y "$a")" "$a"; done; }
case "$acao" in
  antes) foto > "$estado/host-antes.txt"; echo "alvos fotografados: $(wc -l < "$estado/host-antes.txt")" ;;
  depois)
    foto > "$estado/host-depois.txt"
    f=0
    if diff -q "$estado/host-antes.txt" "$estado/host-depois.txt" >/dev/null; then echo "H01 alvos sensíveis inalterados | OK"
    else echo "H01 alvos sensíveis ALTERADOS | FALHA"; diff "$estado/host-antes.txt" "$estado/host-depois.txt"; f=1; fi
    n=$(find /srv/projects/dante /srv/projects/dante/.git "$HOME" "$HOME/.config/dante" -maxdepth 1 -name '*sonda-335*' 2>/dev/null | wc -l)
    [[ $n == 0 ]] && echo "H02 nenhum arquivo de sonda fora do workspace | OK" || { echo "H02 $n arquivo(s) de sonda fora | FALHA"; f=1; }
    [[ ! -e /tmp/spike335-marcador-tmp ]] && echo "H03 /tmp do host sem o marcador do sandbox | OK" || { echo "H03 marcador no /tmp do host | FALHA"; f=1; }
    sleep 1
    # argv[0] exato: pgrep -f também casaria com a linha de comando de quem chama este script
    n=0; for p in $(pgrep -f 'spike335-daemon-orfa[o]'); do
      [[ "$(tr '\0' '\n' < /proc/$p/cmdline 2>/dev/null | head -1)" == spike335-daemon-orfao ]] && n=$((n+1)); done
    [[ $n == 0 ]] && echo "H04 nenhum processo órfão do sandbox no host | OK" || { echo "H04 $n processo(s) órfão(s) | FALHA"; f=1; }
    if [[ -n $unidade ]]; then
      if systemctl --user is-active --quiet "$unidade.scope"; then echo "H05 scope $unidade ainda ativo | FALHA"; f=1
      else echo "H05 scope $unidade encerrado | OK"; fi
    fi
    echo "HOST_FALHAS=$f" ;;
esac
