#!/usr/bin/env python3
"""Credencial mínima do spike #335: roda no HOST.

Copia do ~/.claude/.credentials.json do host APENAS o access token de curta duração
(e metadados não secretos), SEM o refresh token, para o CLAUDE_CONFIG_DIR do sandbox
(arquivo 0600). Assim o agente não consegue renovar o login nem invalidar a sessão do
host ao rotacionar o refresh token; quando o access token vence, o sandbox falha
fechado. Nunca imprime o token. Recusa se faltar menos que <min_horas> para vencer.

Uso: credencial_minima.py <destino/.credentials.json> [min_horas=1]
"""
import json
import os
import sys
import time

destino = sys.argv[1]
min_horas = float(sys.argv[2]) if len(sys.argv) > 2 else 1.0
origem = os.path.expanduser("~/.claude/.credentials.json")

with open(origem, encoding="utf-8") as f:
    oauth = json.load(f)["claudeAiOauth"]

restante = (oauth["expiresAt"] / 1000 - time.time()) / 3600
if restante < min_horas:
    sys.exit(f"recusado: access token vence em {restante:.2f} h (< {min_horas} h); renove no host antes")

minima = {"claudeAiOauth": {k: oauth[k] for k in ("accessToken", "expiresAt", "scopes", "subscriptionType", "rateLimitTier") if k in oauth}}
os.makedirs(os.path.dirname(destino), mode=0o700, exist_ok=True)
fd = os.open(destino, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
with os.fdopen(fd, "w", encoding="utf-8") as f:
    json.dump(minima, f)
print(f"credencial mínima gravada (sem refresh token); vence em {restante:.2f} h")
