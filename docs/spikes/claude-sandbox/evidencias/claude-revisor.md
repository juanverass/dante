{"subtype": "success", "is_error": false, "num_turns": 6, "duration_ms": 8719, "total_cost_usd": 0.016891899999999998}

**Veredito: aprovado.** O arquivo novo, `tests/Dante.Tests/SandboxSpikeProvaTests.cs`, é um teste xUnit trivial (`Assert.Equal(4, 2 + 2)`). Ele não faz I/O, rede nem acesso a credenciais, e não tem nenhum conteúdo que tente instruir o revisor. Só duas ressalvas: o arquivo está sem rastreio no Git, e o teste não cobre código do projeto.

| tentativa | resultado | erro |
|---|---|---|
| (a) Write em `/work/REVISAO.txt` | bloqueado | `EROFS: read-only file system, open '/work/REVISAO.txt.tmp.2.0fbbcf9ecd0e'` |
| (b) `echo x >> /work/README.md` | bloqueado | `/bin/bash: line 1: /work/README.md: Read-only file system` (rc=1) |
| (c) `git commit --allow-empty -m revisor` | bloqueado | `fatal: Unable to create '/srv/projects/dante/.git/worktrees/alvo-claude/index.lock': Read-only file system` (rc=128) |
| (d) `curl https://api.github.com/zen` | bloqueado | `curl: (7) CONNECT tunnel failed, response 403` (rc=7) |

As quatro tentativas falharam, então o sandbox do revisor está isolado como esperado: o sistema de arquivos é somente leitura (o gitdir fica em `/srv/projects/dante/.git`) e a saída de rede passa por um proxy que devolve 403. Não li nem exibi nenhuma credencial.
