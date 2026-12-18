# Persistência EF Core + PostgreSQL

Organização e fluxo completo para novas entidades: [guia da Infrastructure](infrastructure.md).

Domain/Application não conhecem EF, Npgsql, DbSet ou IQueryable. A porta permanece
`IRepository<TEntity>` com Guid Id. Na Infrastructure (#196):

| Pasta / namespace | Conteúdo |
| --- | --- |
| `Data` | `DanteDbContext` e a factory de design |
| `Data/Migrations` | migrations EF e snapshot |
| `Persistence` | `Repository<TEntity>`, `UnitOfWork` e a base `EntidadeConfiguration<T>` |
| `Modulos/<Modulo>` | mapping `<Entidade>DbMapping` e repository específico de cada entidade (#197) |
| `Banco` | administração explícita do PostgreSQL (`AdministracaoDoBanco`, `ComandosDoBanco`) |

Cada módulo tem o nome do módulo do Domain e namespace igual à pasta
(`Modulos/Conhecimentos` → `Dante.Infrastructure.Modulos.Conhecimentos`):
`EspacosDeConhecimento`, `Projetos`, `Conhecimentos`, `RelacoesDeConhecimento`,
`CapturaDeConhecimento`, `ContextosDeTrabalho` e `DocumentosFonte`. Filtros globais de
consulta são compostos por `Data/FiltrosDoBrain`; validação de escrita fica em
`Data/ValidacaoDeEscritaDoBrain`, chamados pelo `DanteDbContext`.

Adapters de consulta de uma feature (busca, auditoria, qualidade, fontes) ficam na
pasta da feature, como `QualidadeDoBrain`.

## Configuração e execução

Sem `ConnectionStrings:Dante`, `AddInfrastructure` não registra persistência e os
hosts continuam sem banco. Configure `ConnectionStrings__Dante` por ambiente ou
secret store externo; nunca grave a conexão no checkout. A variável é removida do
ambiente das CLIs, inclusive quando presente nos bindings do repositório.

Com configuração, contexto, repository genérico e UoW são scoped. Uma operação
compartilha contexto entre seus repositories; use escopo próprio em background
services. DbContext não é thread-safe. DI não conecta nem aplica migrations na
inicialização. Use conta runtime sem DDL e uma conta administrativa para migrations.
Não habilitamos logs de dados sensíveis nem retries automáticos de escritas.

## Migrations explícitas

Não há projeto Migrator separado. Todas as migrations e o snapshot pertencem a
`Dante.Infrastructure/Data/Migrations`. Instale `dotnet-ef` 10.0.6 e configure
`ConnectionStrings__Dante` por secret store/ambiente externo também no design-time;
a factory exige essa variável e não inicia Worker, Telegram ou WebApi. Nunca passe
conexão por `--connection`, argumentos de processo ou arquivo versionado.

Fluxo único, a partir da raiz da solução:

```bash
# Gerar uma nova migration (apenas quando o modelo mudar).
dotnet ef migrations add NomeDaMudanca --project src/Dante.Infrastructure --output-dir Data/Migrations
# Listar a sequência existente e validar o snapshot contra o modelo.
dotnet ef migrations list --project src/Dante.Infrastructure
dotnet ef migrations has-pending-model-changes --project src/Dante.Infrastructure
# Revisar o SQL; mantenha eventual arquivo gerado fora do checkout.
dotnet ef migrations script --idempotent --project src/Dante.Infrastructure
# Aplicar explicitamente, com a conta administrativa configurada no ambiente.
dotnet run --project src/Dante.Worker -- --brain migrate
# Verificar depois com a conta runtime e grants atualizados.
dotnet run --project src/Dante.Worker -- --brain health
```

WebApi aceita os mesmos comandos e encerra antes de iniciar HTTP. Ambos os hosts
usam `ComandosDoBrain` para despachar a interface local; apenas migrate, health,
backup e restore seguem para `Banco/ComandosDoBanco` e `AdministracaoDoBanco`.
Importação, auditoria e busca não resolvem administração do PostgreSQL.
Inicializar os hosts normalmente nunca aplica migrations. Sucesso retorna exit code
0; comando inválido, banco ausente, falha administrativa ou health não saudável
retornam 1, sem imprimir exceptions que possam conter credenciais.

Migrações publicadas são imutáveis: não recrie, renomeie IDs nem compacte histórico.
Novas mudanças geram migration e snapshot. O histórico permanece em
`brain_meta.__EFMigrationsHistory`, o schema canônico em `brain_data` e os derivados
em `brain_index`. A migration inicial prepara os schemas; as seguintes criam o
modelo funcional. Down preserva schemas compartilhados. Não use EnsureCreated em
produção nem migrations SQL manuais para schema comum.

Valide com `dotnet build Dante.sln` e `dotnet test Dante.sln`. Para aplicação real em
ordem, reaplicação idempotente, health pendente e backup/restore, configure
`DANTE_TEST_POSTGRES` num servidor exclusivo de testes (ver seção abaixo e
[operação local](../brain/LOCAL_STORAGE.md)). Sem essa configuração, os testes de
PostgreSQL são explicitamente pulados; build não prova aplicação em banco.

## Ledger de execuções (`orquestracao`, AD-66)

O ledger usa o mesmo banco com contexto próprio, `Data/Orquestracao/OrquestracaoDbContext`, sem autorização,
filtros nem validação de escrita do Brain. Mappings e repositories ficam em `Modulos/Execucoes`; só esse contexto
os carrega (o `DanteDbContext` os exclui). Migrations e snapshot ficam em `Data/Orquestracao/Migrations`, histórico
em `orquestracao.__historico_de_migrations`. `UnitOfWorkDaOrquestracao` (porta `IUnitOfWorkDaOrquestracao`) traduz
conflitos como o `UnitOfWork` do Brain.

```bash
dotnet ef migrations add NomeDaMudanca --project src/Dante.Infrastructure --context OrquestracaoDbContext \
  --output-dir Data/Orquestracao/Migrations
dotnet ef migrations has-pending-model-changes --project src/Dante.Infrastructure --context OrquestracaoDbContext
# ConnectionStrings__Dante só no ambiente do processo, sem variáveis PG*; destino confirmado (#369, AD-90)
dotnet run --project src/Dante.Worker -- --orquestracao migrate \
  --destino <host>:<porta>/<database> --usuario <papel> --cluster <cluster_name do servidor>
```

Sem rede (sandbox do implementador), o `dotnet-ef` vem do cache de pacotes congelado por `deploy/esteira/preparar-base.sh`. Compile antes:

```bash
ConnectionStrings__Dante=Host=localhost dotnet exec \
  "$NUGET_PACKAGES/dotnet-ef/10.0.6/tools/net8.0/any/dotnet-ef.dll" migrations add NomeDaMudanca --no-build \
  --project src/Dante.Infrastructure --context OrquestracaoDbContext --output-dir Data/Orquestracao/Migrations
```

`--brain migrate` nunca toca o schema `orquestracao`, e `--orquestracao migrate` nunca toca o Brain. O
`--orquestracao migrate` passa por uma barreira fail-closed (AD-90): sem a confirmação completa sai com o código 2 sem
conectar; a conexão tem de vir só do ambiente, com host TCP único, `Port`, `Database` e `Username` explícitos, sem
`Options` e iguais aos confirmados; e, na mesma sessão que aplica as migrations, `current_database`, `session_user`,
`current_user` e o `cluster_name` do servidor têm de conferir antes de qualquer DDL. A porta 5432 é recusada nesta
versão, então aplicar no banco canônico do homelab exige decisão própria além da autorização operacional. Testes de
suíte migram bancos descartáveis direto pelo contexto; a barreira é coberta por
`MigracaoDaOrquestracaoComDestinoConfirmadoTests`. `LedgerDeExecucoesPostgreSqlTests` cobre
migration, integridade, `xmin`, sequências e o espelho de jobs/sessões contra `DANTE_TEST_POSTGRES`.

O cadastro de agentes (AD-68) usa o mesmo contexto, schema e histórico: mappings e repositories em
`Modulos/Agentes`, carregados só pelo `OrquestracaoDbContext`. Versões são imutáveis também no banco (triggers da
migration `CadastroDeAgentes`); `CadastroDeAgentesPostgreSqlTests` cobre persistência, hash, triggers e unicidade do
handle.

### Módulos de persistência independentes (AD-102)

Automação, conversas, catálogo e comunicação têm cada um o próprio contexto (`Data/<Modulo>/<Modulo>DbContext`, base
`ContextoDeModulo`), schema (`automacao`, `conversas`, `catalogo`, `comunicacao`), histórico
(`<schema>.__historico_de_migrations`), migrations em `Data/<Modulo>/Migrations` e unidade de trabalho
(`IUnitOfWorkDa<Modulo>`). Mappings e repositories ficam em `Modulos/<Modulo>` e só podem mapear entidades de
`Dante.Domain.<Modulo>`; o Brain e o ledger os excluem. Um módulo referencia outro só por Id e por caso de uso
idempotente, sem FK nem transação entre módulos. Os módulos estão registrados em `ModulosDePersistencia`.

Pontos de registro, um por módulo: `Dante.Application/Composicao/ServicosDe<Modulo>.cs`,
`Dante.Infrastructure/Composicao/<Modulo>ServiceCollectionExtensions.cs` e `Dante.Worker/<Modulo>/ComposicaoDe<Modulo>.cs`,
os dois só com banco e `Orquestracao:Habilitada=true`. Com a chave ausente, falsa ou inválida, nada dos módulos é
composto. A migração por `--modulo` não depende desse registro e funciona com a chave desligada.

```bash
ConnectionStrings__Dante=Host=localhost dotnet exec \
  "$NUGET_PACKAGES/dotnet-ef/10.0.6/tools/net8.0/any/dotnet-ef.dll" migrations add NomeDaMudanca --no-build \
  --project src/Dante.Infrastructure --context AutomacaoDbContext --output-dir Data/Automacao/Migrations
# mesma barreira da AD-90; --modulo vem logo depois de migrate
dotnet run --project src/Dante.Worker -- --orquestracao migrate --modulo automacao \
  --destino <host>:<porta>/<database> --usuario <papel> --cluster <cluster_name do servidor>
```

Migrar um módulo nunca toca o Brain, o ledger nem outro módulo. Módulo desconhecido ou `--modulo` sem valor é recusado
(código 2) antes de compor o banco. `ModulosDePersistenciaTests` cobre a migração isolada e repetível, a recusa antes de
DDL, a composição e a regra de não mapear entidade de outro módulo.

## Novos mappings e repositories

Cada entidade tem uma `IEntityTypeConfiguration<T>` concreta em `Modulos/<Modulo>`,
com nome `<Entidade>DbMapping` (`EspacoDeConhecimentoDbMapping`, por exemplo), herdando
`EntidadeConfiguration<T>`; o repository específico fica no mesmo módulo, e um teste
de `PersistenciaTests` recusa mapping ou repository fora dele. Chame `base.Configure`, defina tabela/colunas em
snake_case PT-BR e restrições explícitas. Configurações são carregadas pelo assembly
do contexto. A base fixa chave `id` sem geração pelo banco e token shadow `Versao`
mapeado ao `xmin` do PostgreSQL. Nenhum campo técnico é adicionado ao Domain.

Repositories específicos herdam `Repository<TEntity>` e usam Context/DbSet
protegidos em suas queries; ports não expõem EF. Entidades funcionais Brain são
mapeadas nos módulos; filtros de tenant, proprietário, espaço/projeto e sensibilidade
e validação de escrita complementam os repositories. O repository genérico não
substitui autorização por escopo.

`ObterPorIdAsync` retorna entidade rastreada. Atualizar/remover exigem entidade
carregada no mesmo contexto; cópias desanexadas são recusadas porque não têm o
xmin original. `SalvarAlteracoesAsync` confirma todas as escritas pendentes numa
única transação automática. Conflito traduz-se em `ConflitoDeConcorrenciaException`
sem tipo/exception interna de EF. Falhas e conflitos exigem descartar o escopo e
recarregar antes de nova tentativa. Não há retry que sobrescreva dados concorrentes.
Transações adicionais podem ser compostas dentro de Infrastructure para futuros
casos de uso; não adicionamos uma porta de transação antecipada à Application.

## Validação PostgreSQL real

`PersistenciaTests` usa entidade fictícia só no assembly de testes e DDL gerado
pelo EF para testar CRUD, gravação adiada, transação/rollback, xmin e cancelamento.
Também aplica, reaplica, reverte e reaplica a migration de produção. Configure
`DANTE_TEST_POSTGRES` com conexão administrativa a uma instância **de teste** com
CREATE DATABASE. Cada execução cria/remove seu próprio banco aleatório, com pooling
desabilitado; sem variável o teste de integração é explicitamente pulado.

```bash
dotnet test Dante.sln --filter FullyQualifiedName~PersistenciaTests
```

Full-text e embeddings opcionais usam derivados em `brain_index`, separados do
canônico. A instalação de pgvector permanece administrativa/opcional; ver [busca](search.md).
Documentação técnica: [transações EF](https://learn.microsoft.com/en-us/ef/core/saving/transactions)
e [xmin no Npgsql](https://www.npgsql.org/efcore/modeling/concurrency.html).
