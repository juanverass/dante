# Integração de CI — ativação, leitura, problemas e liberação

Guia de uso da integração de CI do D.A.N.T.E. (Epic #234, validação na #242, liberação na [AD-174](../context/decisoes/AD-174.md)). O
detalhe técnico de contratos, mapeamento e política de API está em [ci](ci.md); o padrão de workflows dos repositórios observados, em
[ci-multirepo](ci-multirepo.md).

O CI continua sendo do GitHub. O D.A.N.T.E. **lê** o estado do CI de uma PR, explica uma falha e, onde o dono do host declarar, dispara o
CI manual de uma PR da esteira. Ele não reexecuta, não cancela, não comenta, não faz merge e não decide nada pelo resultado do CI: a PR vai
à revisão humana sem esperar o CI (AD-163), e só a revisão humana devolve a PR à correção (AD-165).

## Requisitos

| Item | Por quê |
| --- | --- |
| repositório cadastrado (`/repo add`) com o `dono/repositorio` do GitHub | a identidade de CI vem do cadastro (AD-07); sem ele, "não configurado" |
| workflow do GitHub Actions no repositório | sem workflow, a resposta é "o repositório não tem workflow de CI configurado" |
| um fine-grained token por conexão, restrito aos repositórios dela | a credencial é por conexão, nunca um token pessoal global |
| variáveis de ambiente do Worker (ou `appsettings`) | a conexão é configuração do host, nunca do Telegram |
| saída HTTPS do Worker para `api.github.com`, `*.actions.githubusercontent.com` e `*.blob.core.windows.net` | API e download de logs |

Runner GitHub-hosted ou self-hosted não muda nada: a leitura é a mesma.

## Como ativar

1. **Cadastre** o repositório com o `dono/repositorio` (`/repo show @alias` mostra o valor gravado).
2. **Crie o token** (GitHub → Settings → Developer settings → Fine-grained tokens), só com os repositórios da conexão e as permissões de
   [leitura](#permissões).
3. **Configure a conexão** no ambiente do Worker. O token fica só na variável do host; a configuração guarda a referência:

   ```bash
   IntegracaoDeCi__Conexoes__pessoal__Credencial=secret://host/DANTE_CI_GITHUB_TOKEN
   IntegracaoDeCi__Conexoes__pessoal__Repositorios=@dante,@fitnessapp
   DANTE_CI_GITHUB_TOKEN=<token>
   ```

   Um repositório é liberado por **uma** conexão. Repositório vinculado a outro (AD-58) precisa aparecer pelo próprio alias.
4. **Reinicie o Worker.** Configuração malformada (valor do token no lugar da referência, conexão sem repositório, alias fora do formato ou
   id repetido) é recusada ao compor o provedor, e o erro aparece no log do Worker.
5. **Teste** pelo Telegram com uma PR que tenha CI: `/ci @alias 12`. Depois, `/ci diagnostico @alias 12` numa PR com falha.
6. **Opcional — disparo do CI manual** de PRs da esteira (#417): declare `IntegracaoDeCi__Disparos__…` e libere `disparar_ci` na conexão de
   código, como em [ci](ci.md#disparo-do-ci-manual-417-ad-132). Projeto com CI automático em `pull_request` não precisa disso.

Para desativar, remova a seção `IntegracaoDeCi__Conexoes__…` e reinicie: toda consulta passa a responder "não configurado", sem rede.

## Permissões

Token da conexão de CI, por repositório selecionado, **só leitura**:

| Permissão | Nível | Sem ela |
| --- | --- | --- |
| Metadata | read | nada funciona (obrigatória no GitHub) |
| Actions | read | "sem permissão para ler o CI deste repositório" |
| Pull requests | read | "A conexão de CI não tem permissão para ler o PR" |
| Checks | read | o diagnóstico segue só com o log, sem as anotações do provedor (cobrança, runner perdido) |

Nenhuma escrita. O disparo do CI manual usa a GitHub App da conexão de **código**, com `actions: write`, nunca este token.

## Lendo a resposta

`/ci @alias 12` mostra o CI do **commit atual** da PR. Execuções de commits anteriores, de outra PR com o mesmo commit e tentativas
substituídas por uma reexecução não contam.

| Texto no Telegram | Significa | O que fazer |
| --- | --- | --- |
| `tudo passou` | todos os workflows do commit terminaram em sucesso | revisar; o verde não avalia proteção da branch, checks obrigatórios nem revisões |
| `falhou.` | algum workflow do commit falhou | `/ci diagnostico @alias 12` |
| `em andamento` | algum workflow está rodando | perguntar de novo depois |
| `aguardando runner` | há job esperando um runner | se o job esperar mais de 15 min nesta tentativa, o diagnóstico aponta runner indisponível |
| `na fila` | o GitHub ainda não começou (inclui PR de fork esperando aprovação e `waiting` de environment) | aprovar a execução no GitHub, se for o caso |
| `cancelado.` / `expirou (tempo limite do CI).` | execução cancelada ou encerrada por tempo | reexecutar no GitHub ou diagnosticar (tempo esgotado) |
| `ainda não há execução de CI para este commit.` | existe workflow, mas nada rodou no commit atual (ou tudo foi `skipped`) | conferir o gatilho do workflow; um commit novo não herda o verde do anterior |
| `o repositório não tem workflow de CI configurado.` | não há workflow no repositório | criar o workflow ([ci-multirepo](ci-multirepo.md)) |
| `sem permissão … Isso não quer dizer que o CI falhou.` | o token não lê Actions | corrigir as permissões do token |
| `o provedor limitou as consultas; tente de novo …` | limite de taxa do GitHub | esperar o prazo indicado |
| `não consegui saber o resultado agora …` | GitHub fora do ar, resposta incompleta ou que não confere | tentar de novo; persistindo, ver [problemas](#problemas-comuns) |
| `tentativa N` na linha do workflow | o resultado é da reexecução N | — |

Nenhum estado "não sei" (sem permissão, indisponível, limite de taxa) é apresentado como falha.

### Diagnóstico

`/ci diagnostico @alias 12` (ou "por que o CI do PR 12 do @alias falhou?") classifica até 4 jobs com falha do commit atual:

| Causa | Sugestão |
| --- | --- |
| compilação falhou / há teste reprovado | corrigir o código |
| disco ou memória do runner | verificar o runner |
| Docker, pacote ou serviço externo, runtime do host | rodar o CI de novo, sem mudar o código |
| runner sumiu ou nenhum runner pegou o job | verificar o runner |
| cobrança ou limite de minutos (só por anotação do GitHub em job que nem começou) | verificar a conta |
| log expirado, ausente ou negado | abrir o log e investigar |
| sem padrão conhecido | abrir o log e investigar |

O diagnóstico só lê e diz a confiança. Se a PR receber um commit durante a leitura, o resultado é descartado ("recebeu um commit novo").

## Problemas comuns

| Resposta ou sintoma | Causa provável | Como resolver |
| --- | --- | --- |
| `O CI de @x não está configurado neste D.A.N.T.E.` | nenhuma conexão libera o alias, o cadastro não tem `dono/repositorio`, a variável do token não existe no host, ou duas conexões liberam o mesmo alias | conferir `IntegracaoDeCi__Conexoes__*__Repositorios`, `/repo show @x` e a variável; deixar uma conexão por alias |
| o mesmo, para um repositório vinculado | vinculado não herda a conexão do principal | liberar o alias vinculado numa conexão |
| `A conexão de CI do host não pode consultar @x` | cadastro com outro `dono/repositorio` que o consultado, ou token recusado (401) | atualizar o cadastro; renovar o token |
| `Não encontrei o PR #n em @x` | PR inexistente ou token sem acesso ao repositório | conferir o número e os repositórios do token |
| `Repositório @x não cadastrado.` | alias fora do cadastro | `/repos`, `/repo add` |
| `De qual repositório é o PR #n?` | sem alias, sem sessão ativa e sem `/use` | `/ci @alias n` |
| resposta `Inconsistente` ("não confere") | repositório renomeado ou transferido (3xx), ou resposta que não bate com o pedido | atualizar o cadastro com o nome atual |
| `aguardando runner` por muito tempo | runner self-hosted desligado, offline ou sem o rótulo pedido | ligar o serviço do runner; conferir `runs-on` |
| diagnóstico `sem log` | log expirado (retenção do GitHub), sem permissão ou fora do ar | reexecutar para ter log novo; conferir Actions: read |
| não há execução associada à PR ("não aparecem ligadas a este PR") | o GitHub não liga a execução à PR (ex.: fork, PR fechada, `push` em vez de `pull_request`) | conferir o gatilho `pull_request`; o resultado fica indisponível, nunca inventado |
| a resposta demora até 45 s e as mensagens seguintes esperam | GitHub lento; a consulta roda no fluxo do Telegram | esperar; "não consegui consultar a tempo" encerra a espera |

O texto nunca traz token, endpoint da API, stack trace nem trecho de log cru; falha inesperada registra só o tipo da exceção no log do
Worker.

## D.A.N.T.E. desligado

O CI roda inteiro no GitHub. Nenhum workflow do repositório nem dos exemplos chama, espera ou autentica no D.A.N.T.E., e o D.A.N.T.E. não
publica check obrigatório. Com o Worker parado, as PRs continuam recebendo CI normalmente. Na volta não há fila a reconciliar: a próxima
consulta lê o estado atual no GitHub, com o cache e o histórico de diagnósticos vazios. O que o Worker perdeu é só o histórico dos últimos
diagnósticos da PR, que vive em memória.

## Validação (#242)

Cada cenário da Issue passa pela cadeia inteira de produção (cadastro, conexões, transporte com a política de repetição, adapter do GitHub
Actions, acompanhamento, diagnóstico e texto do Telegram) contra a API simulada do GitHub, em `ValidacaoDoCiPontaAPontaTests`. Os contratos e
as regras de cada peça têm testes próprios.

| Cenário | Testes |
| --- | --- |
| GitHub-hosted e self-hosted com a mesma leitura | `ValidacaoDoCiPontaAPontaTests.HostedESelfHostedDaoAMesmaLeituraEOMesmoDiagnostico`, `CommitsEquivalentesEmRepositoriosDiferentesDaoAMesmaLeituraCadaUmComOProprioSha`, `ORoteiroDoRepositorioHostedTrocaTodosOsRunnersDoExemplo`; `ProvedorDeCiGitHubActionsTests.ConsultaMapeiaExecucoesTentativasJobsEtapasEUrlsOficiais` |
| success, failure, pending, cancelled, skipped, neutral, timed_out, action_required | `CadaEstadoDoCiChegaAoCheckEAoDiagnosticoDaPr`; `ProvedorDeCiGitHubActionsTests.StatusEConclusaoDoProvedorViramEstadosDeclarados` |
| runner offline | `RunnerOfflineEsperaComoAguardandoRunnerEDepoisDoLimiteViraDiagnostico`, `FilaSemJobOuAguardandoAprovacaoNaoViraRunnerOffline`, `NaTentativaMistaSoOJobQueEsperaRunnerViraRunnerIndisponivel`, `AEsperaPorRunnerEhMedidaNaTentativaAtualENaoNaCriacaoDoRunOriginal`; `DiagnosticoDeCiTests.SoJobQueEsperaRunnerNaTentativaAtualViraRunnerIndisponivel`; `RunnerPerdidoDuranteOJobVemDaAnotacaoDoProvedor` |
| no-runs e sem workflow | `SemExecucaoESemWorkflowSaoEstadosDiferentesENuncaSucesso` |
| re-run e commit novo na mesma PR | `ReexecucaoENovoCommitNaMesmaPrValemSoParaOHeadETentativaAtuais`; `AcompanhamentoDeCiTests.CommitNovoNoPrNaoHerdaOSucessoDoCommitAnterior` |
| logs ausentes, expirados ou negados | `LogAusenteExpiradoOuNegadoNaoMudaOEstadoDoJobNemInventaCausa` |
| permissão insuficiente, rate limit, provedor fora do ar | `PermissaoInsuficienteNuncaViraFalhaDoCi`, `LimiteDeTaxaDizQuandoTentarDeNovoSemPrenderAConsulta`, `ProvedorForaDoArRepeteComBackoffEDepoisFicaIndisponivel` |
| job sem step conhecido | `JobSemEtapaNemPadraoConhecidoFicaIndeterminado` |
| quota e infraestrutura | `CotaSoEAfirmadaPeloProvedorEmJobQueNemComecou`, `WorkflowQueFalhaPorInfraOuRecursoNaoVoltaComoErroDeCodigo`; `DiagnosticoDeCiTests` |
| stack traces e prompt injection | `StackTraceCredencialEInstrucaoNoLogSaoSoDado`; `DiagnosticoDeCiTests.InstrucaoECredencialNoLogSaoSoDado` |
| repositórios múltiplos e isolamento de credenciais | `VariosRepositoriosUsamCadaUmSoACredencialDaPropriaConexao` |
| aliases vinculados e falta de autorização | `VinculadoForaDoCadastroSemConexaoOuSemCredencialNaoChegamARede`; `ProvedorDeCiGitHubActionsTests` (isolamento por conexão) |
| commit SHA divergente | `ShaDivergenteNuncaPassaPeloDoHeadAtual`; `AcompanhamentoDeCiTests.MesmoShaEmDoisPrsAExecucaoDoPrVizinhoNaoAfetaOConsultado` |
| fluxo supervisionado na mesma branch/PR, limites, aprovação, interrupção e recuperação | `DevolucaoPelaRevisaoTests` (`ACorrecaoUsaAMesmaPrEBranchEVoltaARevisaoSemConsultarOCi`, `SemValidacaoOuComRodadasEsgotadasACorrecaoNaoEhPublicada`, `OLimiteEsgotadoEncerraATentativaEUmaRevisaoNovaDevolveDeNovo`, `ComEfeitoIncertoACorrecaoEsperaODono`, `ErroOuCancelamentoInterrompemComOMotivo`, `AInterrupcaoDepoisDaRetomadaDevolveAIssueARevisaoQuandoAPrPermite`, `ODiagnosticoDoCiEntraLimitadoESoDoHeadDaCorrecao`); `EntregaSemEsperarOCiTests` |
| D.A.N.T.E. desligado e reconciliação | `ComODanteDesligadoOCiSegueEAVoltaLeOEstadoAtualSemMemoriaDoProcessoAnterior`, `OsWorkflowsDoRepositorioEDosExemplosRodamSemODante`; `EntregaSemEsperarOCiTests.AEsteiraNaoDependeDoAcompanhamentoDoCi` |

A validação achou uma divergência entre as fixtures e o adapter real: o GitHub devolve o run `queued` e o job `queued` quando nenhum runner
pega o trabalho, e o adapter mantinha a tentativa em `NaFila`. O check nunca chegava a "aguardando runner" e o diagnóstico nunca apontava
runner indisponível, que só os testes com porta falsa exercitavam. Agora a tentativa em fila com job esperando runner é `AguardandoRunner`;
fila sem job ou à espera de aprovação continua `NaFila`. O diagnóstico aponta runner indisponível só nos jobs que esperam runner (numa
tentativa mista, o job à espera de aprovação fica de fora) e conta a espera desde a entrada do job na fila ou o início da tentativa
atual, nunca desde a criação do run original: uma reexecução recém-enfileirada não acusa horas sem runner. Sem essa referência numa
reexecução, a duração não é afirmada e o diagnóstico não aponta runner.

### Cenário com o GitHub real

Pendente até o ambiente de teste estar preparado, e executado pelo dono do host. São **dois repositórios descartáveis**, cada um cadastrado e
liberado numa conexão com um token de leitura só dele:

| Repositório | Runner | Para quê |
| --- | --- | --- |
| `@teste-self` (privado) | self-hosted que o dono possa parar e religar, com os rótulos do [exemplo](ci-multirepo-exemplos/exemplo-ci-dotnet.yml) | runner offline, reexecução, Worker desligado |
| `@teste-hosted` (público, sem runner self-hosted registrado) | só GitHub-hosted | comparação com o self-hosted e PR de fork |

PR de fork **nunca** roda em `@teste-self`: código de fork não executa em runner self-hosted ([ci-multirepo](ci-multirepo.md#prs-externos-e-forks)).

**Preparar `@teste-hosted` antes da primeira PR.** Copie o [exemplo](ci-multirepo-exemplos/exemplo-ci-dotnet.yml) e o reutilizável que ele
chama e troque **todos** os runners, não só o input do chamador: o input `runner: '["self-hosted","Linux","X64","docker"]'` vira
`runner: '["ubuntu-latest"]'`, e cada `runs-on: [self-hosted, Linux, X64]` (os jobs `migrations` e `resultado`) vira `runs-on: ubuntu-latest`.
Um job que sobrar com `self-hosted` fica na fila para sempre, porque esse repositório não tem runner. Rode
`python3 verificar-runs-on.py <raiz-de-@teste-hosted> --modo hosted`: ele confere cada job, inclusive os do reutilizável, e tem de passar sem
erro antes de abrir qualquer PR nesse repositório, a do cenário 1 e a de fork.

**1. Mesmo resultado nos dois tipos de runner.** O mesmo workflow de exemplo, com a mesma PR (mesmo conteúdo) nos dois repositórios; só os
runners mudam.

| Passo | Esperado |
| --- | --- |
| PR com teste verde nos dois, `/ci @teste-self N` e `/ci @teste-hosted M` | `tudo passou` nos dois, com as mesmas linhas de workflow e job |
| commitar o mesmo teste quebrado nas duas PRs e, ao terminar, `/ci diagnostico` em cada uma | "Há teste reprovado", confiança alta, sugestão corrigir, nos dois |

Cada resposta traz o SHA do commit do próprio repositório (`Commit atual:` e `commit …` no diagnóstico), e commits equivalentes em
repositórios diferentes costumam ter hashes diferentes. Confira cada SHA contra o head da respectiva PR no GitHub, e não entre si.
Depois compare as duas respostas ignorando alias, número da PR, SHA, número da execução e links: estado do CI, linhas de workflow e
job, etapa que falhou, causa, confiança e sugestão têm de ser iguais. Diferença em qualquer um deles é divergência; SHA ou número de
execução diferente entre os dois repositórios não é.

**2. Self-hosted (`@teste-self`).** A consulta só lê execuções do commit atual da PR. Por isso a reexecução com o runner parado é do run do
**head atual**, e nenhum commit entra na PR entre o passo 1 da tabela e a religação do runner.

| Passo | Esperado |
| --- | --- |
| com a PR falhando, commitar e perguntar durante a execução | `em andamento`, só do commit novo |
| ao terminar, reexecutar o job pelo GitHub | a linha mostra `tentativa 2` |
| sem novo commit, esperar a tentativa 2 terminar e o run desse head ter sido criado há mais de 15 min | o head da PR ainda é o mesmo SHA |
| parar o serviço do runner e reexecutar **esse mesmo run** pelo GitHub | `aguardando runner`, `tentativa 3`; logo após a reexecução, o diagnóstico **não** aponta runner, embora o run tenha mais de 15 min |
| com o runner ainda parado, esperar 15 min da reexecução | o diagnóstico aponta runner indisponível, com a espera contada desde a reexecução |
| **religar o serviço do runner** e conferir que ele aparece `Idle` em Settings → Actions → Runners | o job em fila começa a rodar |
| parar o Worker, commitar a correção, esperar o CI terminar no GitHub, religar o Worker e perguntar | `tudo passou` do commit atual, sem resíduo do anterior |
| com o token ainda com `Actions: read`, perguntar e conferir que a resposta lista as execuções | a leitura funciona antes de fechar a PR |
| fechar a PR e perguntar por ela | registrar se o GitHub associa a execução à PR (`pull_requests`) |
| **por último**, tirar `Actions: read` do token e perguntar | "sem permissão … não quer dizer que o CI falhou" |
| devolver `Actions: read` ao token | a consulta volta a ler as execuções |

O runner precisa estar religado antes do passo do Worker parado: sem ele, o commit fica `aguardando runner` e o passo não prova nada. A
permissão sai só no fim porque, sem ela, a consulta não lê as execuções e o passo da PR fechada não teria o que observar.

**3. Fork (`@teste-hosted`).** Com a preparação acima já verificada, e com uma conta que não tenha escrita no repositório, abrir uma PR de
fork.

| Passo | Esperado |
| --- | --- |
| perguntar antes de aprovar o workflow | `na fila`, com a observação de aprovação pendente |
| aprovar a execução e perguntar ao terminar | o resultado, ou "não aparecem ligadas a este PR" se o GitHub não associar a execução à PR; registrar qual |

Registre o resultado e a data na Issue #242. Um passo que divergir do esperado vira Issue antes do estágio seguinte da liberação.

## Riscos residuais e liberação

Riscos que a validação simulada não elimina e o plano de liberação em estágios estão na [AD-174](../context/decisoes/AD-174.md).
