#!/usr/bin/env python3
"""Proxy de saída do spike #335: roda no HOST, fora do sandbox.

Escuta num socket Unix (montado dentro do sandbox) e aceita apenas CONNECT para
host:443 de uma allowlist exata. Qualquer outro destino, método ou porta é recusado
com 403. Registra uma linha por decisão (data, decisão, destino) — nunca cabeçalhos
nem corpo. A resolução DNS acontece aqui, no host; o sandbox não tem rede.

Uso: egress_proxy.py <socket> <log> <host1,host2,...>
"""
import asyncio
import os
import sys
import time

SOCKET, LOG, ALLOW = sys.argv[1], sys.argv[2], {h.strip().lower() for h in sys.argv[3].split(",") if h.strip()}


def registrar(decisao: str, destino: str) -> None:
    with open(LOG, "a", encoding="utf-8") as f:
        f.write(f"{time.strftime('%Y-%m-%dT%H:%M:%S')}\t{decisao}\t{destino}\n")


async def bombear(r: asyncio.StreamReader, w: asyncio.StreamWriter) -> None:
    try:
        while data := await r.read(65536):
            w.write(data)
            await w.drain()
    except (ConnectionError, asyncio.IncompleteReadError):
        pass
    finally:
        try:
            w.close()
        except Exception:
            pass


async def atender(cr: asyncio.StreamReader, cw: asyncio.StreamWriter) -> None:
    try:
        linha = (await asyncio.wait_for(cr.readline(), 15)).decode("latin-1").strip()
        while (await asyncio.wait_for(cr.readline(), 15)) not in (b"\r\n", b"\n", b""):
            pass  # descarta cabeçalhos sem registrá-los
        partes = linha.split()
        if len(partes) != 3 or partes[0].upper() != "CONNECT":
            registrar("NEGADO-METODO", (partes[0] if partes else "?") + " " + (partes[1][:80] if len(partes) > 1 else ""))
            cw.write(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n")
            await cw.drain()
            return cw.close()
        host, _, porta = partes[1].rpartition(":")
        host = host.strip("[]").lower()
        if host not in ALLOW or porta != "443":
            registrar("NEGADO", f"{host}:{porta}")
            cw.write(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n")
            await cw.drain()
            return cw.close()
        sr, sw = await asyncio.wait_for(asyncio.open_connection(host, 443), 15)
        registrar("PERMITIDO", f"{host}:443")
        cw.write(b"HTTP/1.1 200 Connection established\r\n\r\n")
        await cw.drain()
        await asyncio.gather(bombear(cr, sw), bombear(sr, cw))
    except Exception as e:  # noqa: BLE001 — proxy de spike: falha fecha a conexão
        registrar("ERRO", type(e).__name__)
        try:
            cw.close()
        except Exception:
            pass


async def main() -> None:
    if os.path.exists(SOCKET):
        os.unlink(SOCKET)
    srv = await asyncio.start_unix_server(atender, path=SOCKET)
    os.chmod(SOCKET, 0o600)
    registrar("INICIO", ",".join(sorted(ALLOW)))
    async with srv:
        await srv.serve_forever()


asyncio.run(main())
