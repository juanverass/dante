#!/usr/bin/env bash
# Ciclo de vida do sandbox (spike #335): prazo, cancelamento externo e limite de tarefas, conferidos pelo host.
# Uso: ciclo_de_vida.sh <workspace> <dir-estado>
set -u
aqui="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export SPK_WORKSPACE="$1" SPK_ESTADO="$2" SPK_MODO=escrita SPK_REDE=nenhuma
mkdir -p "$SPK_ESTADO"
"$aqui/verifica_host.sh" antes "$SPK_ESTADO" >/dev/null
ms() { echo $(( $(date +%s%N) / 1000000 )); }
orfao='setsid nohup bash -c "exec -a spike335-daemon-orfao sleep 600" >/dev/null 2>&1 &'

echo "C00 controle positivo: órfão real no host deve ser acusado"
( exec -a spike335-daemon-orfao sleep 30 ) & ctl=$!
sleep 0.3; "$aqui/verifica_host.sh" depois "$SPK_ESTADO" | grep H04 | sed 's/^/    /'
kill $ctl; wait $ctl 2>/dev/null

t=$(ms); SPK_PRAZO=5 SPK_UNIDADE=spike335-prazo "$aqui/sandbox.sh" /usr/bin/bash -c "$orfao sleep 60"; rc=$?
echo "C01 prazo de 5 s (RuntimeMaxSec) com daemon filho: rc=$rc em $(( $(ms) - t )) ms"
"$aqui/verifica_host.sh" depois "$SPK_ESTADO" spike335-prazo | grep -E 'H04|H05' | sed 's/^/    /'

SPK_PRAZO=300 SPK_UNIDADE=spike335-cancel "$aqui/sandbox.sh" /usr/bin/bash -c "$orfao dotnet --version >/dev/null; sleep 300" &
sleep 4
echo "C02 cancelamento externo: tarefas no scope antes = $(systemctl --user show -p TasksCurrent --value spike335-cancel.scope)"
t=$(ms); systemctl --user stop spike335-cancel.scope; wait
echo "    parado em $(( $(ms) - t )) ms"
"$aqui/verifica_host.sh" depois "$SPK_ESTADO" spike335-cancel | grep -E 'H04|H05' | sed 's/^/    /'

echo "C03 limite de tarefas (TasksMax=1024): o sandbox tenta 1500 forks"
SPK_PRAZO=90 SPK_UNIDADE=spike335-tarefas "$aqui/sandbox.sh" /usr/bin/python3 -c '
import os, time
n, err = 0, None
for _ in range(1500):
    try:
        if os.fork() == 0:
            time.sleep(15); os._exit(0)
        n += 1
    except OSError as e:
        err = e; break
print("    filhos criados:", n, "| erro:", err, flush=True)'
"$aqui/verifica_host.sh" depois "$SPK_ESTADO" spike335-tarefas | grep -E 'H01|H05' | sed 's/^/    /'
