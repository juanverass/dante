#!/usr/bin/bash
# Com rede e sem privilégios: congela num diretório do host o que um projeto Node usa sem rede (o Node da versão pedida, conferido
# pelo SHASUMS256 oficial, e o node_modules do package-lock.json commitado) e escreve a validação do projeto (AD-98, AD-146).
# Rode de novo, com outro destino, quando o projeto mudar de dependências ou de Node. Scripts: os do package.json, na ordem.
#
#   preparar-base-node.sh <@alias> <checkout> <versão-do-node> <destino-novo> <diretório-das-políticas> <script>...
set -Eeuo pipefail
umask 077
export LC_ALL=C
uso() { sed -n '2,7p' "$0" >&2; exit 2; }
[[ $EUID != 0 && $# -ge 6 && $1 =~ ^@[a-z][a-z0-9_]*$ && $3 =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || uso
alias_=$1 repo=$(realpath -- "$2") versao=$3 destino=$(realpath -m -- "$4") politicas=$(realpath -- "$5")
shift 5
# A política aceita até dez etapas com nomes distintos (ConfiguracaoDaValidacao): "instalar" e até nove scripts, cujo nome de
# etapa troca ':' por '-'. Conferido antes de baixar ou publicar qualquer coisa, para nunca gerar uma política que o Worker recusa.
(( $# <= 9 )) || { echo "No máximo 9 scripts além de instalar (a validação aceita até 10 etapas); recebidos $#." >&2; exit 2; }
declare -A etapas=([instalar]=instalar)
for script in "$@"; do
    [[ $script =~ ^[a-z][a-z0-9:_-]{0,39}$ && $script != tudo && $script != instalar ]] || { echo "Script inválido: $script" >&2; exit 2; }
    nome=${script//:/-}
    [[ -z ${etapas[$nome]+x} ]] || { echo "Os scripts $script e ${etapas[$nome]} viram a mesma etapa $nome na validação." >&2; exit 2; }
    etapas[$nome]=$script
done
aqui=$(realpath -- "$(dirname -- "${BASH_SOURCE[0]}")")
case $(uname -m) in x86_64) arquitetura=x64 ;; aarch64) arquitetura=arm64 ;; *) echo "Arquitetura sem Node oficial." >&2; exit 1 ;; esac
[[ -f $repo/package.json && -f $repo/package-lock.json ]] || { echo "Sem package.json e package-lock.json em $repo" >&2; exit 1; }
[[ ! -e $destino ]] || { echo "Já existe: $destino" >&2; exit 1; }
arquivo=$politicas/${alias_#@}.validacao.json
[[ ! -e $arquivo ]] || { echo "Já existe: $arquivo" >&2; exit 1; }
mkdir -p -- "$(dirname -- "$destino")"
t=$(mktemp -d "$(dirname -- "$destino")/.base.XXXXXX")
trap 'chmod -R u+w -- "$t" 2>/dev/null; rm -rf -- "$t"' EXIT
# Node oficial, conferido pelo hash publicado junto da versão.
pacote=node-v$versao-linux-$arquitetura.tar.xz
curl -fsSL --proto '=https' -o "$t/$pacote" "https://nodejs.org/dist/v$versao/$pacote"
curl -fsSL --proto '=https' -o "$t/SHASUMS256.txt" "https://nodejs.org/dist/v$versao/SHASUMS256.txt"
(cd "$t" && grep -E "  $pacote\$" SHASUMS256.txt | sha256sum -c --quiet -) || { echo "Hash do Node não confere." >&2; exit 1; }
mkdir "$t/node"
tar -xJf "$t/$pacote" -C "$t/node" --strip-components=1 --no-same-owner
rm -f -- "$t/$pacote" "$t/SHASUMS256.txt"
export PATH="$t/node/bin:$PATH" npm_config_cache="$t/npm-cache" npm_config_audit=false npm_config_fund=false \
    npm_config_update_notifier=false NEXT_TELEMETRY_DISABLED=1
# Um clone limpo: instala o que está commitado, exatamente como o package-lock.json manda, sem tocar no checkout.
git clone --quiet --no-hardlinks "$repo" "$t/fonte"
for script in "$@"; do
    node -e 'const s = require(process.argv[1]).scripts || {}; process.exit(s[process.argv[2]] ? 0 : 1)' \
        "$t/fonte/package.json" "$script" || { echo "O package.json não tem o script $script." >&2; exit 1; }
done
(cd "$t/fonte" && npm ci --no-audit --no-fund --loglevel=error)
mv -- "$t/fonte/node_modules" "$t/node_modules"
(cd "$t/fonte" && sha256sum package-lock.json | cut -d' ' -f1) > "$t/package-lock.sha256"
printf '%s\n' "$@" > "$t/scripts"
rm -rf -- "$t/fonte" "$t/npm-cache"
install -m 0500 "$aqui/validar-node.sh" "$t/validar.sh"
# Só leitura também no host: nada dentro da base muda depois de congelada.
chmod -R a-w -- "$t"
mv -T -- "$t" "$destino"
trap - EXIT
python3 -I - "$destino" "$@" > "$arquivo" <<'P'
import json, sys
base, scripts = sys.argv[1], sys.argv[2:]
etapa = lambda script: {"nome": script.replace(":", "-"), "comando": ["/usr/bin/bash", "/base/node/validar.sh", script]}
print(json.dumps({"versao": 1, "prazoMinutos": 30, "memoriaMiB": 8192, "tarefas": 4096,
                  "montagens": [{"origem": base, "destino": "/base/node"}],
                  "etapas": [etapa("instalar")] + [etapa(s) for s in scripts]}, indent=2))
P
echo "Base em $destino; validação de $alias_ em $arquivo"
echo "Para o implementador usar a mesma base (AD-146), no ambiente do Worker:"
echo "  SandboxDeSo__Projetos__${alias_#@}__Montagens__0__Origem=$destino"
echo "  SandboxDeSo__Projetos__${alias_#@}__Montagens__0__Destino=/base/node"
echo "  SandboxDeSo__Projetos__${alias_#@}__Validacao=/usr/bin/bash /base/node/validar.sh tudo"
