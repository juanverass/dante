#!/usr/bin/bash
# Roda DENTRO do sandbox, sem rede: na validação (AD-98), na fonte preparada; na sessão do implementador (AD-146), na worktree.
# Vê só /usr do host e esta base (/base/node), só leitura. Uso: validar.sh instalar|tudo|<script do package.json>
#   instalar  confere o package-lock.json contra o da base e copia o node_modules congelado (nada é baixado);
#   tudo      instalar e depois cada script congelado na base, na ordem.
set -Eeuo pipefail
# A base é o diretório deste script (/base/node no sandbox): validar.sh é instalado na raiz da base congelada.
base=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
etapa=${1:-}
umask 022
export PATH="$base/node/bin:$PATH" npm_config_offline=true npm_config_audit=false npm_config_fund=false \
    npm_config_update_notifier=false npm_config_cache="${TMPDIR:-/tmp}/npm-cache" NEXT_TELEMETRY_DISABLED=1
conferir_trava() {
    [[ -f package.json && -f package-lock.json ]] || { echo 'VALIDACAO: rode na raiz do projeto (package.json e package-lock.json).'; exit 2; }
    if [[ $(sha256sum package-lock.json | cut -d' ' -f1) != "$(cat "$base/package-lock.sha256")" ]]; then
        echo 'VALIDACAO: o package-lock.json mudou em relação à base congelada. Sem rede, dependência nova ou atualizada não é'
        echo 'instalada: desfaça a mudança no arquivo de trava ou peça ao dono do host uma base nova (preparar-base-node.sh).'
        exit 3
    fi
}
instalar() {
    conferir_trava
    rm -rf -- node_modules
    cp -R -- "$base/node_modules" node_modules
    chmod -R u+w -- node_modules
}
rodar() {
    conferir_trava
    [[ -d node_modules ]] || { echo 'VALIDACAO: sem node_modules; rode "validar.sh instalar" antes.'; exit 2; }
    echo "VALIDACAO: npm run $1"
    npm run --silent "$1"
}
case $etapa in
instalar) instalar ;;
tudo)
    instalar
    mapfile -t scripts < "$base/scripts"
    for script in "${scripts[@]}"; do rodar "$script"; done
    ;;
'' | -*) sed -n '2,5p' "$0" >&2; exit 2 ;;
*)
    grep -qxF -- "$etapa" "$base/scripts" || { echo "VALIDACAO: script $etapa não foi congelado na base."; exit 2; }
    rodar "$etapa"
    ;;
esac
