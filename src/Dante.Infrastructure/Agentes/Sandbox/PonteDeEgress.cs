namespace Dante.Infrastructure.Agentes.Sandbox;

// Ponte de rede que roda DENTRO do sandbox (sem rede), a mesma do spike #335: escuta em 127.0.0.1:<porta> do namespace
// isolado e repassa cada conexão, byte a byte, ao socket Unix do proxy do host. Não decide nada (a allowlist é só do
// proxy) e matar a ponte só tira a rede do próprio sandbox. Só biblioteca padrão; roda com python3 -I -B do /usr do host,
// gravada pelo D.A.N.T.E. e montada só leitura.
internal static class PonteDeEgress
{
    internal const string Script = """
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

        """;
}
