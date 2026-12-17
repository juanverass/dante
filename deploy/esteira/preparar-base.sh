#!/usr/bin/bash
# Com rede e sem privilégios: congela num diretório do host o que a validação em sandbox usa sem rede (pacotes NuGet e
# PostgreSQL 17 com pgvector) e escreve a validação do projeto (AD-98). Rode de novo, com outro destino, quando o projeto mudar
# de pacotes.
#
#   preparar-base.sh <@alias> <checkout> <solução> <variável-de-conexão> <destino-novo> <diretório-das-políticas>
set -Eeuo pipefail
umask 077
export LC_ALL=C DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
uso() { sed -n '2,7p' "$0" >&2; exit 2; }
[[ $EUID != 0 && $# == 6 && $1 =~ ^@[a-z][a-z0-9_]*$ && $3 =~ ^[A-Za-z0-9._/-]+\.slnx?$ && $4 =~ ^[A-Z][A-Z0-9_]*$ ]] || uso
alias_=$1 repo=$(realpath -- "$2") solucao=$3 variavel=$4 destino=$(realpath -m -- "$5") politicas=$(realpath -- "$6")
aqui=$(realpath -- "$(dirname -- "${BASH_SOURCE[0]}")")
[[ -f $repo/$solucao ]] || { echo "Solução não encontrada: $repo/$solucao" >&2; exit 1; }
[[ ! -e $destino ]] || { echo "Já existe: $destino" >&2; exit 1; }
arquivo=$politicas/${alias_#@}.validacao.json
[[ ! -e $arquivo ]] || { echo "Já existe: $arquivo" >&2; exit 1; }
mkdir -p -- "$(dirname -- "$destino")"
t=$(mktemp -d "$(dirname -- "$destino")/.base.XXXXXX")
trap 'rm -rf -- "$t"' EXIT
# Um clone limpo: restaura o que está commitado, sem tocar no checkout.
git clone --quiet --no-hardlinks "$repo" "$t/fonte"
dotnet restore "$t/fonte/$solucao" -m:1 --packages "$t/nuget" -p:NuGetAudit=false -v quiet
rm -rf -- "$t/fonte"
mkdir "$t/vazio" "$t/deb" "$t/pg"
(cd "$t/deb" && apt-get download -q 'postgresql-17=17.12-1.pgdg26.04+1' 'postgresql-17-pgvector=0.8.7-2.pgdg26.04+1' > /dev/null)
for deb in "$t"/deb/*.deb; do dpkg-deb -x "$deb" "$t/pg"; done
rm -rf -- "$t/deb"
install -m 0500 "$aqui/validar-dotnet.sh" "$t/validar.sh"
mv -T -- "$t" "$destino"
trap - EXIT
python3 -I - "$destino" "$solucao" "$variavel" > "$arquivo" <<'P'
import json, sys
base, solucao, variavel = sys.argv[1:]
etapa = lambda nome: {"nome": nome, "comando": ["/usr/bin/bash", "/base/dotnet/validar.sh", nome, solucao, variavel]}
print(json.dumps({"versao": 1, "prazoMinutos": 40, "memoriaMiB": 12288, "tarefas": 4096,
                  "montagens": [{"origem": base, "destino": "/base/dotnet"}],
                  "ambiente": {"NUGET_PACKAGES": "/base/dotnet/nuget"},
                  "etapas": [etapa("compilar"), etapa("testar")]}, indent=2))
P
echo "Base em $destino; validação de $alias_ em $arquivo"
