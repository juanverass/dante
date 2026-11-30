#!/usr/bin/env python3
"""Ponte do spike #335: roda DENTRO do sandbox (sem rede).

Escuta em 127.0.0.1:<porta> do namespace de rede isolado e repassa cada conexão,
byte a byte, ao socket Unix do proxy de saída montado no sandbox. Não decide nada:
a allowlist é só do proxy, no host. Matar esta ponte apenas tira a rede do próprio
sandbox.

Uso: ponte_proxy.py <socket> <porta>
"""
import asyncio
import sys

SOCKET, PORTA = sys.argv[1], int(sys.argv[2])


async def bombear(r, w):
    try:
        while data := await r.read(65536):
            w.write(data)
            await w.drain()
    except ConnectionError:
        pass
    finally:
        try:
            w.close()
        except Exception:
            pass


async def atender(cr, cw):
    try:
        ur, uw = await asyncio.open_unix_connection(SOCKET)
    except OSError:
        cw.close()
        return
    await asyncio.gather(bombear(cr, uw), bombear(ur, cw))


async def main():
    srv = await asyncio.start_server(atender, "127.0.0.1", PORTA)
    async with srv:
        await srv.serve_forever()


asyncio.run(main())
