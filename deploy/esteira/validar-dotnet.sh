#!/usr/bin/bash
# Roda DENTRO do sandbox da validação (AD-98), na fonte preparada: sem rede, home nem nada do host além de /usr e desta base, só
# leitura. Uso: validar.sh compilar|testar <solução> <variável-de-conexão>
set -Eeuo pipefail
etapa=$1 solucao=$2 variavel=$3
base=/base/dotnet
umask 022
case $etapa in
compilar)
    dotnet restore "$solucao" -m:1 --source "$base/vazio" -p:NuGetAudit=false -v quiet
    exec dotnet build "$solucao" -c Release --no-restore -m:1 --nologo -v quiet -p:NuGetAudit=false
    ;;
testar) ;;
*) exit 2 ;;
esac
bin=$base/pg/usr/lib/postgresql/17/bin
dados=/trabalho/pg
resultado=/trabalho/resultado
senha=$(head -c 48 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 40)
"$bin/initdb" -D "$dados" -U validacao --pwfile=<(echo "$senha") --auth-local=scram-sha-256 --auth-host=scram-sha-256 \
    --encoding=UTF8 --locale=C.UTF-8 > /dev/null
"$bin/pg_ctl" -D "$dados" -l /trabalho/pg.log -w -t 60 \
    -o '-c listen_addresses=127.0.0.1 -c port=54329 -c unix_socket_directories= -c timezone=Etc/UTC' start > /dev/null
trap '"$bin/pg_ctl" -D "$dados" -m immediate stop > /dev/null || true' EXIT
export "$variavel=Host=127.0.0.1;Port=54329;Username=validacao;Password=$senha;Database=postgres"
rodar() {
    local destino=$1
    shift
    dotnet test "$solucao" -c Release --no-build --no-restore -m:1 --blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none \
        --logger 'console;verbosity=minimal' --logger trx --results-directory "$resultado/$destino" "$@" 2>&1 | tee "$resultado/$destino.log"
}
mkdir -p "$resultado"
codigo=0
rodar suite || codigo=$?
# O VSTest pode sair 0 com a execução anulada.
if grep -qE 'Test Run Aborted|active test run was aborted|teste ativa foi anulada' "$resultado/suite.log"; then
    echo 'VALIDACAO: execução de testes anulada.'
    exit 3
fi
(( codigo == 0 )) && exit 0
# Até 10 métodos com falha são repetidos uma vez, sozinhos: só o que falha de novo reprova.
filtro=$(python3 -I - "$resultado/suite" <<'P'
import glob, sys, xml.etree.ElementTree as ET
ns = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
nomes = {i.get("testName").split("(")[0] for f in glob.glob(sys.argv[1] + "/*.trx")
         for i in ET.parse(f).iter(ns + "UnitTestResult") if i.get("outcome") == "Failed"}
print("|".join("FullyQualifiedName=" + n for n in sorted(nomes)) if 0 < len(nomes) <= 10 else "")
P
)
[[ -n $filtro ]] || exit "$codigo"
echo "VALIDACAO: repetindo sozinhos: ${filtro//FullyQualifiedName=/}"
rodar repeticao --filter "$filtro"
