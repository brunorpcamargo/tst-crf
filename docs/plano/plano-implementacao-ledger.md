# Plano de implementação — Ledger (C# 14 / .NET 10)

- **Status:** Implementado — plano original preservado como histórico; ver [Adendo: estado implementado](#adendo--estado-implementado-2026-12-28)
- **Data:** 2026-12-26
- **Repositório:** `/run/media/brike/Trabalho/02.Repo/tst-crf`
- **Referências:** `docs/contexto/contexto.md`, `docs/contexto/arquitetura.drawio`, `infra/compose.yaml`, `infra/.env.example`

> Os ADRs citados no apêndice também estão materializados em arquivos separados em `docs/adr/`.

## 1. Objetivo

Implementar o monorepo .NET/C# 14 com:

- pacote NuGet de contratos compartilhados (`Ledger.Contracts`);
- `Ledger.Api` em Vertical Slice;
- `Ledger.Worker.Outbox` para publicar comandos pendentes gravados no MongoDB;
- `Ledger.Worker.Movimentacoes` para consumir comandos e aplicar transferências no PostgreSQL em transação ACID;
- extrato operacional no MongoDB;
- job em lote `Ledger.ExtratoExport` para exportar o extrato do mês anterior ao Delta Lake/MinIO, consumido pelo dbt já existente em `infra/dbt/`;
- testes unitários, integração/E2E e suporte ao teste de carga JMeter com 10 contas distintas.

O resultado deve garantir:

1. débito na conta de origem e crédito na conta de destino sem duplicação;
2. saldos somente no PostgreSQL e extrato somente no MongoDB/Delta;
3. em erro, saldos não afetados ou compensados;
4. correlação ponta a ponta (`correlationId`/`traceId`);
5. idempotência com hash e TTL padrão de 1 hora;
6. retry, backoff, circuit breaker, timeout e rate limit configuráveis por ambiente;
7. comunicação interna restrita a gRPC;
8. contratos limpos, tipos `sealed` por padrão e consumo local de NuGet;
9. suporte a 10 a 100 req/s com pico de 200 req/s e 10 contas.

## 2. Premissas e restrições

- “Versão 14” será interpretada como **C# 14 / .NET 10** (`net10.0`, `LangVersion=14.0`), pois não existe “.NET 14”.
- O ambiente atual não possui `dotnet`, daemon Docker, `make` ou `java`; a implementação e a validação real dependem de ambiente com SDK .NET 10 e Docker.
- Não usar nuvem, Terraform, Kubernetes, CI/CD, observabilidade externa, TLS/TDE, gateway ou CDC/streaming/fanout.
- Não commitar nem fazer push sem solicitação explícita.
- MongoDB do Compose é standalone; não depender de transações multi-documento. Usar operações atômicas de documento e índices únicos.
- Valores monetários em centavos inteiros (`long`/`int64`) nos contratos; `decimal` apenas onde estritamente necessário na borda, sempre com formatação invariante.
- A API publica somente HTTP em `127.0.0.1`; comunicação entre serviços usa gRPC na porta interna configurável (`GRPC_PORT`, default `8082`).
- RabbitMQ permanece no caminho assíncrono: API → MongoDB outbox → worker-outbox → RabbitMQ → worker-movimentacoes.

## 3. Estrutura da solução

```text
src/
  Ledger.Contracts/
  Ledger.Api/
  Ledger.Worker.Movimentacoes/
  Ledger.Worker.Outbox/
  Ledger.ExtratoExport/
tests/
  Ledger.UnitTests/
  Ledger.IntegrationTests/
local-nuget/
Directory.Build.props
Directory.Packages.props
NuGet.Config
Ledger.sln
```

Arquivos raiz:

- `Directory.Build.props`: `TargetFramework=net10.0`, `LangVersion=14.0`, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `IsPackable=false` por padrão.
- `Directory.Packages.props`: gerenciamento central de versões, sem versões flutuantes.
- `NuGet.Config`: limpar fontes remotas e apontar para `./local-nuget` no build desta execução.
- `Ledger.Contracts.csproj`: `IsPackable=true`, versão SemVer (`1.0.0` inicial), geração de código gRPC e empacotamento dos contratos compilados.

Regra de tipos: `sealed record` para DTOs/eventos, `sealed class` para handlers, serviços, consumidores, publishers, options e políticas. Exceções: tipos gerados por ferramentas (protobuf/DI) e pontos de extensão inevitáveis do framework.

## 4. Contratos da API e gRPC

### 4.1 HTTP externo

`POST /api/v1/clientes`

```json
{
  "id": "uuid",
  "nome": "Conta 1",
  "saldoInicialCentavos": 100000
}
```

- Criação idempotente pelo `id`; repetição devolve a conta existente.
- Deve gerar lançamento inicial e extrato correspondente quando o saldo inicial for maior que zero.

`POST /api/v1/movimentacoes`

```json
{
  "contaOrigemId": "uuid",
  "contaDestinoId": "uuid",
  "valorCentavos": 1050
}
```

- Headers obrigatórios: `X-Idempotency-Key` (UUID ou string não vazia) e `X-Correlation-Id` (opcional; gerado se ausente).
- Validações: valor > 0, contas distintas, UUIDs válidos, payload bem-formado.
- Resposta: `202 Accepted` com `operationId`, `status` e `correlationId`.
- `GET /api/v1/movimentacoes/{id}` consulta o status consolidado.
- `GET /api/v1/clientes/{contaId}/saldo` consulta saldo no PostgreSQL via gRPC.
- `GET /api/v1/clientes/{contaId}/extrato?mes=YYYY-MM` consulta extrato no MongoDB via gRPC.
- `GET /health` e healthchecks de containers permanecem HTTP local; não são comunicação de negócio entre serviços.

### 4.2 Contratos compartilhados (`Ledger.Contracts`)

- DTOs HTTP em `Ledger.Contracts.V1` como `sealed record`.
- Eventos de integração (`MovimentacaoSolicitada`, `ExtratoAtualizado`, etc.) como `sealed record`.
- Serviços gRPC definidos em `.proto` e compilados para o DLL do pacote.
- Sem dependências de ASP.NET, Npgsql, MongoDB, RabbitMQ ou Redis no pacote.
- Utilitário de hash canônico com apenas BCL, para garantir o mesmo cálculo na API e no worker.
- O pacote não contém lógica de domínio, repositórios ou opções de infraestrutura.

### 4.3 gRPC interno

- API → `worker-movimentacoes`: `CriarConta`, `ConsultarSaldo`, `ConsultarExtrato`, `ConsultarMovimentacao`.
- `worker-movimentacoes` deve ser cliente/servidor gRPC escutando em `Grpc__Port` (`8082`) e mantendo health HTTP local em `:8081`.
- Endereço configurável por env, por exemplo `Grpc__MovimentacoesAddress=http://worker-movimentacoes:8082`.
- Em réplicas, usar resolução DNS do Compose/Docker com balanceamento client-side round-robin; sem load balancer externo.
- Timeouts/deadlines e metadados de correlação (`x-correlation-id`, `traceparent`) em todas as chamadas.

## 5. Fluxo transacional e consistência

### 5.1 Aceitação da transferência

1. Middleware da API resolve `correlationId` e `traceId`/`spanId` via `Activity` e `ILogger` scope.
2. Validação de entrada.
3. Cálculo do hash SHA-256 canônico do payload (sem `correlationId`).
4. Idempotência:
   - Redis com script Lua atômico: cria chave `idem:{scope}:{key}` com hash/status/operationId e TTL `Idempotency__HashTtlHours` (default 1h);
   - mesma chave + mesmo hash: devolve a mesma operação;
   - mesma chave + hash diferente: `409 Conflict`;
   - MongoDB com índice único por `idempotencyKey` como garantia durável;
   - se a inserção no MongoDB falhar, remover a marca do Redis por compare-and-delete.
5. Insere documento na coleção de outbox do MongoDB (`MONGO_OUTBOX_DB`, `MONGO_OUTBOX_COLLECTION`) com status `Pending`, tentativas, `nextAttemptAt`, `correlationId` e payload.
6. Devolve `202` com `operationId`.

### 5.2 Publicação pela outbox

- `worker-outbox` faz polling a cada `Outbox__PollIntervalMs`.
- Claim atômico de lote usando `findOneAndUpdate` (status + lease/owner + `leaseExpiresAt`) para suportar réplicas sem duplicar publicação.
- Publica no RabbitMQ com publisher confirms e mensagens persistentes.
- Em sucesso: marca `Published` com timestamp.
- Em falha: incrementa tentativa, calcula backoff configurável, agenda `nextAttemptAt`; ao atingir `Outbox__MaxAttempts`, marca falha/DLQ.
- Publicação é at-least-once; o consumidor precisa ser idempotente.
- Conexão/consumo usam resiliência configurável (retry/backoff/circuit breaker/timeout).

### 5.3 Aplicação da transferência

`worker-movimentacoes` consome com ack manual, `prefetch` e concorrência configuráveis. Em uma única transação PostgreSQL:

1. registra/verifica a operação em `operations` (chave única `idempotency_key`; se já concluída/falha registrada, não reaplica);
2. bloqueia as duas contas em ordem determinística de UUID para evitar deadlock;
3. verifica existência das contas e saldo suficiente na origem;
4. debita origem e credita destino;
5. grava lançamentos imutáveis em `ledger_entries`;
6. grava entrada em `pending_extrato_projection` para entrega futura do extrato;
7. atualiza status da operação para `Completed`;
8. confirma a transação.

Erros de negócio ou falhas de banco antes do commit fazem rollback completo: saldos não são alterados. Não há compensação parcial dentro de uma transferência; se uma etapa pós-commit falhar, os saldos já estão corretos e a projeção de extrato é retentada.

### 5.4 Extrato operacional

- Após o commit, o worker grava documento no MongoDB de extrato (`MONGO_EXTRATO_DB`, `MONGO_EXTRATO_COLLECTION`) com `_id` determinístico por lançamento (idempotente via upsert).
- Campos mínimos: `_id`, `contaId`, `operationId`, `correlationId`, `tipo` (`CREDITO`/`DEBITO`), `valorCentavos`, `saldoAposCentavos`, `parceiroContaId`, `dataHora` UTC, `mesReferencia` (`YYYY-MM`).
- Índices: `{contaId, dataHora}`, `{mesReferencia}`.
- Em falha de escrita no MongoDB: `pending_extrato_projection` permanece pendente e é reprocessada com backoff/retry; nunca altera saldo.

## 6. Persistência

### PostgreSQL

- `accounts(id uuid pk, nome text not null, saldo_centavos bigint not null default 0 check (saldo_centavos >= 0), created_at timestamptz not null)`
- `operations(id uuid pk, idempotency_key text not null unique, payload_hash text not null, status text not null, correlation_id text not null, error_code text, created_at timestamptz, processed_at timestamptz)`
- `ledger_entries(id uuid pk, operation_id uuid not null references operations(id), account_id uuid not null references accounts(id), tipo text not null check (tipo in ('CREDITO','DEBITO')), valor_centavos bigint not null check (valor_centavos > 0), correlation_id text not null, created_at timestamptz not null, unique (operation_id, account_id, tipo))`
- `pending_extrato_projection(entry_id uuid pk references ledger_entries(id), attempts int not null default 0, next_attempt_at timestamptz, sent_at timestamptz)`
- Migrações versionadas na aplicação; `infra/docker/postgres/init/01-init.sql` continua apenas para inicialização do banco.

### MongoDB

- Outbox: índices `{status, nextAttemptAt}`, `{idempotencyKey}` único, campo de lease.
- Extrato: coleção separada, índices por conta/data e mês.
- Sem transações multi-documento; usar `findOneAndUpdate` e upserts com chave determinística.

### RabbitMQ

- Exchange/queue duráveis; opção de DLX e DLQ.
- Mensagem persistente, `messageId = operationId`, headers de `correlationId`, `traceparent`, `idempotencyKey`, `payloadHash` e contador de tentativas.
- Retry com backoff configurável via filas de retry com TTL/DLX ou mecanismo equivalente, respeitando `Resilience__Retry__*`.
- Ack manual, `prefetch` e concorrência vindos de `WORKER_*`.

## 7. NuGet local e contratos compartilhados

1. `NuGet.Config` na raiz:
   - `<clear />` em `packageSources`;
   - única fonte `local` apontando para `./local-nuget`;
   - global packages folder local/isolado se necessário para reprodutibilidade.
2. Bootstrap do feed:
   - baixar/preencher `local-nuget/` com os `.nupkg` externos e todos os transitivos necessários, em versões fixadas em `Directory.Packages.props`;
   - após o bootstrap, `dotnet restore` deve funcionar sem `nuget.org`.
3. `Ledger.Contracts`:
   - `dotnet pack src/Ledger.Contracts/Ledger.Contracts.csproj -c Release -o local-nuget`;
   - API, workers, exportador e testes consomem `PackageReference Include="Ledger.Contracts" Version="1.0.0"` (ou versão centralizada), nunca `ProjectReference`;
   - mudanças no contrato exigem novo pack/versão antes do build dos consumidores.
4. Docker:
   - incluir `NuGet.Config`, `Directory.Build.props`, `Directory.Packages.props`, `local-nuget/` e fontes necessárias no contexto de build;
   - `infra/docker/dotnet/Dockerfile` deve restaurar apenas da fonte local após o bootstrap e atualizar `arg DOTNET_VERSION=10.0`;
   - o pipeline local (Makefile/scripts) deve empacotar Contracts antes de buildar as imagens.
5. Não commitar `local-nuget/` sem decisão explícita; para esta execução, gerar localmente antes do build. Se o build Docker precisar ser totalmente offline, o feed deve estar presente no contexto de build (e não ignorado pelo `.dockerignore`).

## 8. Resiliência, correlação e limites

- Associar todas as variáveis já declaradas no Compose/`.env.example` a classes de Options validadas no startup:
  - `Idempotency__HashTtlHours`
  - `Resilience__TimeoutSeconds`
  - `Resilience__Retry__MaxAttempts`, `BaseDelayMs`, `BackoffMultiplier`
  - `Resilience__CircuitBreaker__FailureRatio`, `MinimumThroughput`, `BreakDurationSeconds`
  - `RateLimiting__PermitLimitPerSecond`
  - `Outbox__BatchSize`, `PollIntervalMs`, `MaxAttempts`
  - `WORKER_ROLE`, `WORKER_CONCURRENCY`, `WORKER_PREFETCH`
- Rate limiter global na API; requisições acima do limite recebem `429` com `Retry-After` e `ProblemDetails`.
- Timeouts por operação e deadline gRPC; retries somente em operações idempotentes ou protegidas por chave.
- Circuit breaker por dependência (PostgreSQL, MongoDB, RabbitMQ, Redis e canais gRPC).
- Logs estruturados em console contendo `correlationId`, `traceId`, `spanId`, `operationId`, papel do worker e tentativa; sem stack externa de observabilidade.
- `correlationId` propagado em HTTP, documento de outbox, headers RabbitMQ, metadados gRPC, tabelas Postgres e documentos de extrato.
- Shutdown gracioso: parar de consumir, concluir processamento em andamento e dar ack antes de encerrar.

## 9. Exportação do mês anterior e dbt

- `Ledger.ExtratoExport` é um job one-shot separado, sem CDC/streaming/fanout.
- Lê do MongoDB apenas documentos do mês anterior (`mesReferencia`), em lotes, sem tocar PostgreSQL.
- Escreve tabela Delta no bucket `DELTA_BUCKET`/MinIO em `DELTA_EXTRATO_URI` (default `s3://ledger-delta/extrato/mes_anterior`).
- Antes de implementar a escrita, validar rapidamente a alternativa de escrita Delta em S3/MinIO (DuckDB/Delta extension ou geração de Parquet + log Delta), fixando a dependência no NuGet local.
- Executar `make dbt` para o modelo `stg_extrato_mes_anterior` ler a tabela via `delta_scan` e materializar em `/data/analytics.duckdb`.
- Alinhar `infra/dbt/models/staging/schema.yml` e o SQL do modelo aos campos reais do documento de extrato.
- O exportador não altera saldos, PostgreSQL nem MongoDB.

## 10. Testes e aceite

### Unitários (sem Docker)

- hash canônico: campos, ordem, formatação, centavos, exclusão de correlação;
- idempotência: repetição igual, payload divergente, expiração de TTL, concorrência simulada;
- outbox: cálculo de backoff, limite de tentativas, lease, transição de estados;
- consumidor: duplicidade, payload inválido, erro de negócio, falha transiente;
- options: validação de valores inválidos;
- fatias da API com dependências falsas (incluindo cliente gRPC fake).

### Integração/E2E

- transferência aplicada uma vez mesmo com entrega duplicada na fila;
- transferência com saldo insuficiente/conta inválida sem alteração de saldo;
- soma dos saldos das 10 contas conservada antes/depois;
- saldo relacional igual à soma dos lançamentos;
- extrato MongoDB com um documento por lançamento e sem duplicatas;
- logs correlacionados por `correlationId` atravessando API, outbox, RabbitMQ e worker;
- exportação do mês anterior + `dbt build` sem alterar bancos operacionais.

### Carga

- seed de 10 contas com saldo inicial suficiente;
- atualizar CSV/JMeter para contratos origem/destino, headers de idempotência e status `202` no POST;
- cenários de 10, 100 e pico de 200 req/s;
- verificar ausência de 5xx, latência, drenagem da fila, rejeição correta acima do rate limit e não duplicação sob concorrência.

## 11. Etapas de implementação

1. **Bootstrap**: criar solução, `Directory.*`, `NuGet.Config`, feed local e ajustar `Dockerfile` para .NET 10/local feed.
2. **Contratos**: implementar DTOs, eventos, protos e hash canônico em `Ledger.Contracts`; testes e `dotnet pack`.
3. **Persistência e topologia**: migrações PostgreSQL, índices MongoDB, exchange/queues RabbitMQ e classes de Options.
4. **API**: Vertical Slices de contas, movimentações, saldo e extrato; idempotência, rate limit, correlação e cliente gRPC.
5. **Worker outbox**: polling/claim, publicação RabbitMQ, retry/backoff/DLQ, logs e health.
6. **Worker movimentações**: consumidor, transação ACID, livro-razão, projeção de extrato, retry e servidor gRPC.
7. **Testes**: unitários, integração/E2E e correções.
8. **Extrato mês anterior**: exportador C# → Delta/MinIO e validação com dbt.
9. **Carga e fechamento**: seed/JMeter de 10 contas, cenários de throughput, documentação e validação final.

## 12. Ajustes de infraestrutura previstos

- `infra/docker/dotnet/Dockerfile`: `DOTNET_VERSION=10.0`, cópia/restore do feed local.
- `infra/compose.yaml` e `infra/.env.example`: adicionar endereço gRPC interno (`Grpc__MovimentacoesAddress` ou equivalente) e variáveis necessárias para o job de exportação, se aplicável.
- `infra/scripts/seed-load-test-data.sh` e `infra/jmeter/data/contas.csv.example`: 10 contas com pares origem/destino e saldo inicial.
- `infra/jmeter/stress-test.jmx`: body de transferência atualizado e assert de `202`.
- `infra/Makefile`: targets de pack de contratos, restore/build local e testes; atualizar ajuda.
- `infra/README.md`: documentar fluxo local, NuGet local, contratos, endpoints e validação.

## 13. Riscos e decisões em aberto

- Confirmar disponibilidade/versão do SDK .NET 10 e do daemon Docker no ambiente de implementação.
- Confirmar a estratégia de escrita Delta em S3/MinIO com um spike antes de codar o exportador.
- Definir se `local-nuget/` será gerado localmente e ignorado pelo Git (proposto) ou versionado para builds offline completos.
- Definir se a API deve expor endpoint de criação de contas com saldo inicial ou se o seed usará carga direta; o plano propõe criação via API/gRPC idempotente.
- Validar se o rate limit global de 200 req/s deve ser ajustado no teste de pico para evitar rejeições no limite exato.

---

## Apêndice A — ADRs (também em `docs/adr/`)

### ADR-001 — C# 14 sobre .NET 10, tipos selados por padrão

- **Status:** Proposto
- **Contexto:** Necessidade de evolução tecnológica e padronização de código.
- **Decisão:** Usar `net10.0`, `LangVersion=14.0`, `Nullable=enable`, `TreatWarningsAsErrors=true`; DTOs/eventos como `sealed record` e implementações como `sealed class`, com exceções apenas para tipos gerados/framework.
- **Consequências:** Menos hierarquias e efeitos colaterais; SDK 10 obrigatório no ambiente e nas imagens Docker.

### ADR-002 — Monorepo com Vertical Slice e workers separados por papel

- **Status:** Proposto
- **Contexto:** Necessidade de 1 API + worker de movimentações + worker de outbox escaláveis independentemente.
- **Decisão:** Separar `Ledger.Api`, `Ledger.Worker.Movimentacoes`, `Ledger.Worker.Outbox` e `Ledger.ExtratoExport`; a API organiza cada caso de uso em fatia vertical.
- **Consequências:** Build único no monorepo; deploy/imagens parametrizados por projeto; sem camadas genéricas artificiais.

### ADR-003 — Contratos compartilhados em pacote NuGet `Ledger.Contracts`

- **Status:** Proposto
- **Contexto:** API e workers precisam compartilhar DTOs, eventos e contratos gRPC sem acoplamento a infraestrutura.
- **Decisão:** O projeto `Ledger.Contracts` contém somente contratos versionados (DTOs `sealed record`, eventos, protos compilados e utilitário de hash BCL) e é empacotado como NuGet; consumidores usam `PackageReference`, nunca `ProjectReference`.
- **Consequências:** Contratos evoluem por versão SemVer; pacote não pode vazar tipos de Npgsql/Mongo/ASP.NET; exige etapa de pack antes do build dos consumidores.

### ADR-004 — NuGet local para esta execução

- **Status:** Proposto
- **Contexto:** O projeto deve ser construído de forma reprodutível e utilizando pacotes locais nesta execução.
- **Decisão:** `NuGet.Config` limpa fontes remotas e usa `./local-nuget`; os pacotes externos e transitivos são pré-carregados nesse diretório via bootstrap e `Ledger.Contracts` é empacotado nele; o Dockerfile restaura a partir do feed local.
- **Consequências:** Build offline possível após o bootstrap; é necessário gerenciar/renovar o feed ao mudar versões; o feed deve estar no contexto de build quando usado offline.

### ADR-005 — gRPC para comunicação interna e RabbitMQ para fluxo assíncrono

- **Status:** Proposto
- **Contexto:** Requisito de restringir chamadas internas a gRPC e manter mensageria assíncrona entre outbox e movimentações.
- **Decisão:** Toda chamada síncrona entre API e worker-movimentacoes será gRPC com contratos do `Ledger.Contracts`; o caminho de transferência será assíncrono via RabbitMQ. Nenhum REST interno será criado.
- **Consequências:** Contratos gRPC versionados centralmente; balanceamento client-side/DNS para réplicas e necessidade de deadline/metadados de correlação.

### ADR-006 — Outbox no MongoDB com claim atômico, lease, retry e DLQ

- **Status:** Proposto
- **Contexto:** API não deve depender da disponibilidade do RabbitMQ para aceitar comandos e workers devem escalar sem publicar duplicado.
- **Decisão:** API grava comandos na coleção de outbox; `worker-outbox` faz claim atômico com `findOneAndUpdate` + lease, publica com publisher confirms e atualiza status; falhas usam backoff configurável, limite de tentativas e DLQ. Entrega é at-least-once.
- **Consequências:** Consumidores precisam ser idempotentes; MongoDB standalone não permite transação multi-documento, então a atomicidade é por documento/claim.

### ADR-007 — PostgreSQL como fonte da verdade e transferência ACID

- **Status:** Proposto
- **Contexto:** Saldos devem ser relacionais, ACID, sem saldo parcial em caso de erro.
- **Decisão:** Saldos, operações e lançamentos ficam no PostgreSQL; cada transferência debita origem, credita destino, registra operação/livro-razão e projeção pendente em uma única transação; bloqueio de contas em ordem determinística e commit/rollback atômicos.
- **Consequências:** Erros antes do commit não alteram saldos; a projeção de extrato é pós-commit e retentável; não é necessária compensação dentro da transferência.

### ADR-008 — Idempotência em duas camadas: Redis TTL 1h + unicidade durável

- **Status:** Proposto
- **Contexto:** Requisito de assinatura/hash por mensagem armazenada por 1 hora e proibição de duplicação mesmo com concorrência/falhas.
- **Decisão:** Redis com script Lua atômico armazena hash/status/operationId e TTL configurável (default 1h); MongoDB aplica índice único por `idempotencyKey` como barreira durável na aceitação; PostgreSQL aplica unicidade de operação no consumo. Mesma chave + payload igual retorna a mesma operação; payload divergente retorna conflito.
- **Consequências:** Duplicatas são descartadas de forma segura; Redis não é fonte única de verdade; a compensação da marca Redis deve ser feita se a gravação no MongoDB falhar.

### ADR-009 — Rastreabilidade ponta a ponta por correlationId/traceId

- **Status:** Proposto
- **Contexto:** Logs de momentos distintos precisam ser vinculados entre API, outbox, RabbitMQ, worker e extrato.
- **Decisão:** Middleware resolve `X-Correlation-Id` ou gera um; usa `Activity`/`traceparent`; propaga em headers HTTP/RabbitMQ, metadados gRPC, documentos MongoDB e colunas PostgreSQL; logs estruturados incluem `correlationId`, `traceId`, `spanId` e `operationId`.
- **Consequências:** Rastreabilidade sem stack externa de observabilidade; retries preservam a correlação; hash de idempotência não inclui `correlationId`.

### ADR-010 — Extrato no MongoDB como projeção idempotente pós-commit

- **Status:** Proposto
- **Contexto:** Extratos devem vir de banco não relacional sem comprometer a consistência dos saldos.
- **Decisão:** Após o commit no PostgreSQL, o worker grava/atualiza documento de extrato no MongoDB com `_id` determinístico por lançamento; a intenção de projeção é registrada na mesma transação (`pending_extrato_projection`) e reprocessada em caso de falha.
- **Consequências:** Consistência eventual do extrato; falha no MongoDB não afeta saldo; upsert garante ausência de duplicatas.

### ADR-011 — Extrato do mês anterior via Delta Lake/dbt em lote

- **Status:** Proposto
- **Contexto:** Extrato histórico deve ser isolado dos bancos operacionais e não usar CDC/streaming/fanout.
- **Decisão:** Job one-shot C# lê o extrato do mês anterior no MongoDB e escreve tabela Delta no MinIO; o dbt existente lê via `delta_scan` (`DELTA_EXTRATO_URI`) e materializa no DuckDB. A estratégia de escrita Delta em S3 será validada por spike antes da implementação.
- **Consequências:** Processo mensal desacoplado; nenhum impacto em PostgreSQL/MongoDB operacionais; dependência de compatibilidade da extensão Delta com S3/MinIO deve ser verificada.

### ADR-012 — Resiliência, rate limiting e timeouts configuráveis por ambiente

- **Status:** Proposto
- **Contexto:** Requisito de retry, backoff, circuit breaker, limites e timeouts ajustáveis.
- **Decisão:** Options validadas no startup consomem as variáveis já definidas no Compose/`.env.example`; rate limiter global na API; políticas de retry/backoff/timeout/circuit breaker por dependência; erros de limite retornam `429`.
- **Consequências:** Comportamento operacional ajustável sem recompilar; valores inválidos impedem o startup; retries só em operações idempotentes/protegidas.

### ADR-013 — Estratégia de testes e aceite de carga com 10 contas

- **Status:** Proposto
- **Contexto:** Objetivo final inclui testes unitários, 10 contas, transferências sem duplicação, conservação de saldo e JMeter de 10–100 req/s com pico de 200.
- **Decisão:** Testes unitários sem Docker para domínio/idempotência/outbox/resiliência; testes de integração/E2E para unicidade e atomicidade; seed com 10 contas e saldo inicial; JMeter atualizado para pares origem/destino, idempotência e status `202`; verificação de conservação de saldo e extratos.
- **Consequências:** Aceite mensurável e reproduzível; ajustes em scripts/JMeter fazem parte da entrega; testes de integração dependem de Docker disponível.

---

## Próximo passo

Quando o modo de implementação for ativado:

1. criar `docs/plano-implementacao-ledger.md` (ou mover este plano) e `docs/adr/ADR-001` a `ADR-013` a partir do apêndice;
2. executar as etapas 1 a 9 na ordem definida;
3. validar com build/testes locais e, quando houver Docker/SDK, subir a stack e executar carga.

---

## Adendo — estado implementado (2026-12-28)

O texto acima é mantido como registro do plano original. O estado atual do
repositório incorpora as seguintes evoluções e desvios em relação a ele:

- **Projetos implementados:** `Ledger.Api`, `Ledger.Api.Bff` (fachada mobile via
  gRPC), `Ledger.Worker.Outbox`, `Ledger.Worker.Movimentacoes`,
  `Ledger.ExtratoExport` e `Ledger.Infrastructure`, além de `Ledger.Contracts` no
  feed local e `tests/Ledger.UnitTests`.
- **§5.3 — saga de reserva:** transferência e débito passam pela saga de reserva
  (ADR-015, status `Aceito`): `Reservar` (hold em `saldo_reservado`) e depois
  `Confirmar` (débito/crédito + lançamento) em transações locais separadas; o
  crédito é direto e a liberação/expiração do hold é compensação via
  `ReservaExpirationWorker`. Não há mais uma transação única para transferência.
- **§5.2 / §6 — outbox e RabbitMQ:** o `worker-outbox` marca `Failed` no MongoDB
  após `Outbox__MaxAttempts` (DLQ lógica, sem publicação em fila DLQ do RabbitMQ).
  No fluxo de movimentações, a topologia inclui `ledger.movimentacoes.retry` (TTL)
  e DLX `ledger.movimentacoes.dlx` (routing `dead`) → DLQ terminal
  `ledger.movimentacoes.dlq`. O worker publica explicitamente no retry ou na DLQ
  com publisher confirm antes do `ACK`; `NACK(requeue: true)` só ocorre se o
  publish falhar.
- **DLQ e retry (ADR-016):** mensagens na DLQ carregam `x-dlq-reason`,
  `x-error-code`, `x-attempt`, `x-failed-at` e `x-error-message` opcional; motivos
  `invalid_json`, `invalid_payload`, `conflict`, `invalid_message` e
  `retries_exhausted`. Defaults de retry passaram a `5` tentativas / `1000 ms` de
  base (multiplicador `2`). A operação é suportada por `infra/scripts/dlq.sh` e
  pelos alvos `make dlq-list`, `dlq-inspect`, `dlq-replay` (dry-run por padrão;
  `EXECUTE=1` aplica) e `dlq-purge` (exige `YES=1`).
- **§10 — testes e carga:** além do stress direto na API (10 contas, JMeter
  10–100 req/s com pico 200), existe o E2E via BFF (`stress-test-e2e.jmx`,
  50 contas / 2000 operações) com verificação de operações `Completed`, extratos,
  conservação de saldo e guarda de crescimento da DLQ contra baseline capturado
  antes do JMeter (`dlq-baseline.txt` / `E2E_DLQ_BASELINE_COUNT`).
- **Documentação:** runbook operacional em `infra/README.md`; diagrama atualizado
  em `docs/contexto/arquitetura.drawio`; ADRs em `docs/adr/ADR-001` a `ADR-016`.
