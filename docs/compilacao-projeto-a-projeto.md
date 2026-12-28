# Compilação e execução projeto a projeto — Ledger

Este documento descreve como compilar e rodar cada projeto de `src/` isoladamente,
com as variáveis de ambiente necessárias e como validar o comportamento de cada um.

## Pré-requisitos

- SDK .NET 10 (`global.json`)
- Feed NuGet local `local-nuget/` já populado (contém `Ledger.Contracts` + pacotes externos)
- Dependências de runtime (Postgres, RabbitMQ, Redis, MongoDB, MinIO) — suba com `cd infra && make deps`,
  ou aponte as variáveis para instâncias locais nas portas publicadas (`127.0.0.1`)

> Os serviços **não possuem `appsettings.json` nem `launchSettings.json`**: toda a
> configuração vem de variáveis de ambiente. Os defaults de `Options` usam hostnames
> internos do Docker (`rabbitmq`, `worker-movimentacoes:8082`); para rodar localmente,
> sobrescreva com `localhost` (blocos `export` abaixo já fazem isso).

## Ordem de compilação

```
Ledger.Contracts ──(pack)──> local-nuget/Ledger.Contracts.1.1.0.nupkg
        ▲ (PackageReference)
        │
Ledger.Api ──────────────────┐
Ledger.Api.Bff ──────────────┤
Ledger.Worker.Outbox ────────┼──ProjectReference──> Ledger.Infrastructure
Ledger.Worker.Movimentacoes ─┘
Ledger.ExtratoExport  (independente)
```

1. `Ledger.Contracts` é consumido via **`PackageReference`** — deve ser empacotado e restaurado do feed local primeiro.
2. `Ledger.Infrastructure` é `ProjectReference` — compila junto com quem o referencia.
3. `Ledger.ExtratoExport` não referencia Contracts nem Infrastructure.

## Comandos rápidos

```bash
cd infra
make pack           # dotnet pack Ledger.Contracts -> local-nuget/
make restore-dotnet # restore da solution a partir do feed local
make build-dotnet   # build da solution em Release
make test           # testes unitários
```

Para um único projeto (após o `pack`):

```bash
dotnet restore src/<Projeto>/<Projeto>.csproj --configfile NuGet.Config
dotnet build   src/<Projeto>/<Projeto>.csproj -c Release --no-restore
dotnet run     --project src/<Projeto>/<Projeto>.csproj
```

---

## 1. Ledger.Contracts

- **Papel:** DTOs `sealed record`, eventos de integração, hash canônico e `.proto` gRPC (ADR-003/004).
- **Dependências de build:** Google.Protobuf, Grpc.Core.Api, Grpc.Tools (gera código do `ledger.proto`).

```bash
dotnet pack src/Ledger.Contracts/Ledger.Contracts.csproj -c Release -o local-nuget
# gera local-nuget/Ledger.Contracts.1.1.0.nupkg (+ .snupkg)
```

**Validar:** sem runtime; confira que o `.nupkg` foi gerado e que `dotnet restore` dos consumidores resolve `Ledger.Contracts` 1.1.0.

---

## 2. Ledger.Infrastructure

- **Papel:** Options validadas, resiliência (Polly), outbox MongoDB e topologia RabbitMQ (ADR-006/009/012).
- **Dependências de build:** MongoDB.Driver, Polly, RabbitMQ.Client. É biblioteca — não executa sozinho.

```bash
dotnet build src/Ledger.Infrastructure/Ledger.Infrastructure.csproj -c Release
```

---

## 3. Ledger.Api

- **Papel:** API Vertical Slice (HTTP) + gateway gRPC para o worker; idempotência Redis+Lua; rate limit (ADR-002/005/007/008/012).
- **Dependências de runtime:** Redis, MongoDB (outbox), worker-movimentacoes (gRPC).
- **Portas:** HTTP `:8080` (`GET /health`).

```bash
dotnet build src/Ledger.Api/Ledger.Api.csproj -c Release
```

```bash
export ASPNETCORE_URLS=http://+:8080
export ConnectionStrings__Redis='localhost:6379,password=change-me-redis,abortConnect=false'
export ConnectionStrings__Mongo='mongodb://ledger:change-me-mongo@localhost:27017/?authSource=admin'
export Mongo__OutboxDatabase=ledger_outbox
export Mongo__OutboxCollection=outbox
export Grpc__MovimentacoesAddress=http://localhost:8082
dotnet run --project src/Ledger.Api/Ledger.Api.csproj
```

**Como validar o comportamento:**

```bash
# 1. criar conta
curl -s -X POST http://localhost:8080/api/v1/clientes \
  -H 'Content-Type: application/json' \
  -d '{"id":"11111111-1111-1111-1111-111111111111","nome":"Conta A","saldoInicialCentavos":100000}'

# 2. transferência (header de idempotência obrigatório) -> 202
curl -s -X POST http://localhost:8080/api/v1/movimentacoes \
  -H 'Content-Type: application/json' \
  -H 'X-Idempotency-Key: chave-unica-1' \
  -d '{"contaOrigemId":"11111111-1111-1111-1111-111111111111","contaDestinoId":"22222222-2222-2222-2222-222222222222","valorCentavos":5000}'

# 3. status (id = operationId retornado) -> 200
curl -s http://localhost:8080/api/v1/movimentacoes/<operationId>

# 4. saldo / extrato
curl -s http://localhost:8080/api/v1/clientes/11111111-1111-1111-1111-111111111111/saldo
curl -s 'http://localhost:8080/api/v1/clientes/11111111-1111-1111-1111-111111111111/extrato?mes=2026-12'
```

**Observar:** repetir o passo 2 com a **mesma** `X-Idempotency-Key` retorna `202` com o mesmo `operationId` (não duplica); trocar o payload mantendo a chave retorna `409`; passar do rate limit retorna `429`. A movimentação é gravada na outbox (Mongo) e processada depois pelo worker — a API responde `202` sem alterar saldo diretamente.

---

## 4. Ledger.Api.Bff

- **Papel:** BFF mobile (`/mobile/v1/*`) que consome o backend **apenas via gRPC** (ADR-005).
- **Dependências de runtime:** somente worker-movimentacoes (gRPC).
- **Portas:** HTTP `:8083` (`GET /health`).

```bash
dotnet build src/Ledger.Api.Bff/Ledger.Api.Bff.csproj -c Release
```

```bash
export ASPNETCORE_URLS=http://+:8083
export Grpc__MovimentacoesAddress=http://localhost:8082
dotnet run --project src/Ledger.Api.Bff/Ledger.Api.Bff.csproj
```

**Como validar:** mesmos fluxos da API, sob `/mobile/v1/*`:

```bash
curl -s -X POST http://localhost:8083/mobile/v1/clientes -H 'Content-Type: application/json' \
  -d '{"id":"...","nome":"Conta A","saldoInicialCentavos":100000}'
curl -s -X POST http://localhost:8083/mobile/v1/transferencias \
  -H 'Content-Type: application/json' -H 'X-Idempotency-Key: k1' \
  -d '{"contaOrigemId":"...","contaDestinoId":"...","valorCentavos":100}'
curl -s http://localhost:8083/mobile/v1/saldo/<contaId>
```

**Observar:** o BFF não abre conexão com Postgres/Mongo/RabbitMQ — valide que ele responde apenas quando o `worker-movimentacoes` (gRPC `:8082`) está no ar.

---

## 5. Ledger.Worker.Movimentacoes

- **Papel:** consome RabbitMQ, aplica transferência ACID no Postgres (Dapper) e projeta extrato no MongoDB; expõe o serviço gRPC (ADR-007/010/014).
- **Dependências de runtime:** PostgreSQL, MongoDB (extrato + outbox), RabbitMQ.
- **Portas:** gRPC `:8082` (HTTP/2) + health `:8081` (HTTP/1, `GET /health/ready`).

```bash
dotnet build src/Ledger.Worker.Movimentacoes/Ledger.Worker.Movimentacoes.csproj -c Release
```

```bash
export ConnectionStrings__Postgres='Host=localhost;Port=5432;Database=ledger;Username=ledger;Password=change-me-postgres;Pooling=true'
export ConnectionStrings__Mongo='mongodb://ledger:change-me-mongo@localhost:27017/?authSource=admin'
export Mongo__ExtratoDatabase=ledger_extrato
export Mongo__ExtratoCollection=movimentacoes
export Mongo__OutboxDatabase=ledger_outbox
export Mongo__OutboxCollection=outbox
export RabbitMQ__Host=localhost
export RabbitMQ__Port=5672
export RabbitMQ__Username=ledger
export RabbitMQ__Password=change-me-rabbitmq
export Grpc__Port=8082
export Health__Port=8081
export WORKER_CONCURRENCY=4
export WORKER_PREFETCH=8
dotnet run --project src/Ledger.Worker.Movimentacoes/Ledger.Worker.Movimentacoes.csproj
```

**Como validar:**

```bash
curl -s http://localhost:8081/health/ready
```

**Observar (no boot):** executa `DatabaseMigrator` (cria `accounts`, `operations`, `ledger_entries`, `pending_extrato_projection`, `reservas`) e cria índices do Mongo. Depois consome a fila `ledger.movimentacoes.processar`: transferência/débito passam pela saga de reserva (Reservar hold → Confirmar débito/crédito + lançamento em transações locais separadas) e o crédito é direto; a projeção de extrato é agendada após o commit. Erros de negócio (saldo insuficiente, conta inexistente) não afetam saldo e são registrados em `operations.status='Failed'`. Falhas transitórias usam retry/backoff (`RESILIENCE_RETRY_*`, default 5 tentativas/base 1000 ms); mensagens inválidas, conflitos ou tentativas esgotadas vão para a DLQ com headers `x-dlq-*`/`x-error-*` (runbook e comandos `make dlq-*` em `infra/README.md`).

---

## 6. Ledger.Worker.Outbox

- **Papel:** lê a outbox do MongoDB (claim atômico + lease) e publica no RabbitMQ com publisher confirms (ADR-006).
- **Dependências de runtime:** MongoDB (outbox), RabbitMQ.
- **Portas:** health `:8081` (`GET /health/ready`).

```bash
dotnet build src/Ledger.Worker.Outbox/Ledger.Worker.Outbox.csproj -c Release
```

```bash
export ASPNETCORE_URLS=http://+:8081
export ConnectionStrings__Mongo='mongodb://ledger:change-me-mongo@localhost:27017/?authSource=admin'
export Mongo__OutboxDatabase=ledger_outbox
export Mongo__OutboxCollection=outbox
export RabbitMQ__Host=localhost
export RabbitMQ__Port=5672
export RabbitMQ__Username=ledger
export RabbitMQ__Password=change-me-rabbitmq
dotnet run --project src/Ledger.Worker.Outbox/Ledger.Worker.Outbox.csproj
```

**Como validar:** insira um documento na coleção `outbox` (ou poste uma movimentação na API) e observe o worker mover o status `Pending → Publishing → Published`; falhas transitórias viram `Retry` com backoff, e após `Outbox__MaxAttempts` o documento é marcado como `Failed` no MongoDB (DLQ lógica; não há publicação na DLQ do RabbitMQ — ver ADR-016).

---

## 7. Ledger.ExtratoExport

- **Papel:** job one-shot que exporta o extrato do mês anterior (MongoDB) para Delta Lake (Parquet + `_delta_log`), localmente ou no MinIO/S3 (ADR-011).
- **Dependências de runtime:** MongoDB (lê extrato) e, sem `--local-output`, MinIO.

```bash
dotnet build src/Ledger.ExtratoExport/Ledger.ExtratoExport.csproj -c Release
```

Local (sem MinIO):

```bash
export ConnectionStrings__Mongo='mongodb://ledger:change-me-mongo@localhost:27017/?authSource=admin'
export Mongo__ExtratoDatabase=ledger_extrato
export Mongo__ExtratoCollection=movimentacoes
export EXTRATO_MES_REFERENCIA=2026-11
dotnet run --project src/Ledger.ExtratoExport/Ledger.ExtratoExport.csproj -- --local-output /tmp/delta-extrato
```

MinIO:

```bash
export ConnectionStrings__Mongo='mongodb://ledger:change-me-mongo@localhost:27017/?authSource=admin'
export Mongo__ExtratoDatabase=ledger_extrato
export Mongo__ExtratoCollection=movimentacoes
export EXTRATO_MES_REFERENCIA=2026-11
export DELTA_EXTRATO_URI=s3://ledger-delta/extrato/mes_anterior
export MINIO_ENDPOINT=localhost:9000
export MINIO_ROOT_USER=ledger
export MINIO_ROOT_PASSWORD=change-me-minio
dotnet run --project src/Ledger.ExtratoExport/Ledger.ExtratoExport.csproj
```

**Observar:** imprime `Extrato <mes>: N documento(s) exportado(s) para Delta.` e grava `part-00000-<mes>.parquet` + `_delta_log/00000000000000000000.json`. O dbt (`make dbt`) consome essa tabela via `delta_scan`.

---

## Dicas de análise de comportamento

- Todos os logs são JSON estruturado com `correlationId`, `traceId`, `spanId` e `operationId` (ADR-009).
- A idempotência é em duas camadas: Redis (TTL 1h) + índice único `idempotency_key` no MongoDB (ADR-008).
- A entrega de mensagens é **at-least-once**: consumidores devem ser idempotentes (o `operations.idempotency_key UNIQUE` garante isso no Postgres).
- Saldos só mudam após o commit ACID no Postgres; extrato é projeção pós-commit (consistência eventual).
