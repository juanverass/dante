# Evidência RPC da D2 (#383)

Para cada leitura iniciada de cota do Codex, o logger `Dante.Infrastructure.Uso.UsageQuotaReader`
emite o evento Information 383, `DANTE_COTA_RPC_V1`. O consumidor deve exigir
o esquema completo e reprovar ausência, lacuna, duplicação ou divergência.
Os campos, na ordem da mensagem, são:

| Campo | Origem |
| --- | --- |
| Leitura | GUID efêmero por tentativa |
| Emissor | PID do processo D.A.N.T.E. |
| Pid, Inicio | PID original do lançamento e campo 22 de `/proc/<pid>/stat` em Linux. Zero indica dado indisponível |
| Monotonico, Ordem | `Stopwatch.GetTimestamp()` e ordem crescente por leitura, a partir de 1 |
| Metodo | 0 nenhum, 1 initialize, 2 initialized, 3 account/read, 4 account/rateLimits/read |
| Resultado | 1 emitido, 2 resposta aceita, 3 resposta de erro, 4 resposta inválida, 5 falha de emissão, 6 timeout, 7 cancelado, 8 falhou, 9 concluído |

Emissão significa que a escrita e o flush terminaram. Uma falha de emissão não demonstra
que nenhum byte saiu. A aceitação da resposta indica que o leitor encontrou o ID esperado
e aceitou um objeto `result` no envelope. A conclusão indica que a leitura terminou,
incluindo o processamento das cotas e a limpeza do processo. Somente o receptor fake
observa os métodos que recebeu. O conjunto de eventos do D.A.N.T.E. não dá prova
independente de recepção pelo Codex real. A política de elegibilidade é a da AD-92.

## Plano para revisão da janela D2

1. Confirmar B1 na #380 pelo pré-voo REST descrito na #369, revisar a #383 e obter autorização
   operacional para a janela. Preparar build integral com manifesto e ambiente identificado.
2. Validar o coletor com o build corrigido, fake Codex e credenciais descartáveis.
   Rastrear o ciclo de vida com `strace` sem syscalls de leitura/escrita, dumps, argv,
   ambiente ou buffers de sockets. Observar execs com argumentos opacos e correlacionar
   com PID, início, identidade do executável, cgroup e relógio monotônico.
3. Exigir a cadeia da AD-93 no mesmo PID para `systemd-run → bash → Codex` e o verificador
   `sha256sum` como filho do bootstrap. O primeiro flush pode preceder o exec final.
   Exigir identidade do Codex antes da aceitação da resposta. Confirmar o fim dos processos e
   o scope vazio. Processos inesperados, coleta incompleta e identidade ambígua reprovam
   a evidência. Revisar a atribuição das chamadas de limpeza ao mesmo scope.
4. Depois de aprovados os pré-requisitos, executar P0 e P1 nas janelas independentes
   do plano registrado na #369. P0 deve ter zero cadeia e zero RPC. P1 deve ter uma
   cadeia e uma leitura correlacionadas. Julgar separadamente a contenção, a
   suficiência da evidência e o resultado funcional. Timeout pode coexistir com
   contenção confirmada. Preservar os registros prévios e o plano de rollback da #369.

## Limites a decidir antes da operação

O kit de laboratório usa amostras de `/proc` com atraso controlado no exec para
identificar processos curtos e usa o relógio monotônico para delimitar os eventos RPC.
As amostras de descritores e cgroups têm alcance temporal limitado. O rastreio
opaco pode sinalizar recepção por `recvmsg`/`recvmmsg` e syscalls de xattr na fase
Codex, sem distinguir `SCM_RIGHTS` de recepções legítimas ou identificar o alvo de
um xattr. A verificação de arquivos sintéticos antes e depois pode detectar
alterações persistentes nos arquivos selecionados. Descritores transitórios,
alterações revertidas entre amostras e outros metadados ou caminhos de escrita
seguem fora dessa evidência. A identidade executável distingue os binários da
cadeia observada. A confirmação de argumentos e do alvo dos auxiliares fica
dependente dos controles do lançador e da revisão do build.

L1 e L2 são tratadas na origem da coleta pela exclusão de dumps e argv. Para L3,
a proposta é manter D2 bloqueada até a revisão aceitar explicitamente os riscos
residuais ou definir um controle preventivo proporcional. A captura de buffers,
argumentos completos ou conteúdo de arquivos ampliaria o risco de exposição.
