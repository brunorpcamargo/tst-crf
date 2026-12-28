# Infra local — Ledger

Estrutura de subida local via Docker Compose: **1 API**, **1 BFF mobile**, **2 workers de papéis distintos** (`worker-movimentacoes` e `worker-outbox`, ambos escaláveis), **PostgreSQL**, **RabbitMQ**, **Redis**, **MongoDB**, **MinIO** (Delta Lake), **dbt** e **JMeter** para testes de stress.

> Nada aqui depende de nuvem, Terraform ou Kubernetes: tudo roda em containers locais, com portas publicadas apenas em `127.0.0.1`. Itens fora de escopo em `docs/contexto/contexto.md` (TLS/TDE, observabilidade, gateway/DDoS/LB, CI/CD, CDC/streaming/fanout, Blue/Green-Canary) não fazem parte desta infra.

## Estrutura

```
infra/
├── compose.yaml                     # stack completa (profiles: app, analytics, loadtest)
├── .env.example                     # variaveis de ambiente (copiar para .env)
├── Makefile                         # atalhos de operacao
├── docker/
│   ├── dotnet/Dockerfile            # imagem unica para API e workers (ARG PROJECT/ASSEMBLY_NAME)
│   ├── dbt/Dockerfile               # runner dbt + DuckDB (extensoes delta/httpfs)
│   ├── postgres/init/01-init.sql    # init do banco (roda so na primeira subida do volume)
│   ├── rabbitmq/rabbitmq.conf       # configuracao do broker
│   └── redis/redis.conf             # appendonly, sem eviccao silenciosa
├── dbt/
│   ├── dbt_project.yml              # projeto dbt do extrato historico (mes anterior)
│   ├── profiles.yml                 # DuckDB + Delta/S3 apontando para o MinIO
│   ├── requirements.txt             # dbt-duckdb/duckdb fixados
│   └── models/staging/              # modelos que leem a tabela Delta (DELTA_EXTRATO_URI)
├── jmeter/
│   ├── stress-test.jmx              # plano de teste de stress na API (non-GUI)
│   ├── stress-test-e2e.jmx          # fluxo E2E completo via BFF (contas, operacoes e asserts)
│   ├── user.properties              # formato do .jtl e relatorio HTML
│   ├── data/contas.csv.example      # 10 contas de exemplo (copia gerada em data/contas.csv)
│   └── results/                     # resultados por execucao (gitignored)
└── scripts/
    ├── lib.sh                       # funcoes compartilhadas (inclui contagem ao vivo da DLQ)
    ├── smoke-test.sh                # valida containers, replicas, bucket Delta e health da API
    ├── seed-load-test-data.sh       # gera CSV de contas e opcionalmente cria via API
    ├── run-stress-test.sh           # wrapper de execucao do JMeter de stress
    ├── run-stress-e2e.sh            # wrapper do E2E via BFF (grava baseline da DLQ antes do JMeter)
    ├── verify-stress-e2e.sh         # valida operacoes, extratos, saldos e guarda de crescimento da DLQ
    └── dlq.sh                       # triagem, replay seguro (dry-run) e purge da DLQ
```

O `.dockerignore` na raiz do repositorio impede que `.env`, resultados do JMeter, artefatos do dbt e artefatos de build entrem no contexto de build.

## Pre-requisitos

- Docker Engine com plugin `docker compose` (v2)
- `make`, `bash`, `curl`
- SDK .NET 10 (para compilar/testar localmente sem Docker; veja [Compilacao e testes .NET](#compilacao-e-testes-net))
- Acesso de rede no build apenas para baixar imagens/pacotes (inclusive as extensoes `delta`/`httpfs` do DuckDB no build da imagem `dbt`)

## Inicio rapido

```bash
cd infra
make env          # cria infra/.env a partir de .env.example
# edite infra/.env (senhas, caminhos dos .csproj, replicas, portas, MinIO, dbt)
make config       # opcional: valida/renderiza o compose
make deps         # sobe as dependencias (postgres, rabbitmq, redis, mongodb, minio + bucket Delta)
make up           # build + sobe API e workers (perfil app)
make smoke        # valida containers saudaveis, replicas e GET /health da API
```

Sem `src/` populado, apenas `make deps` e `make config` funcionam; `make up` falha no build com mensagem indicando o `.csproj` ausente.

## Servicos

| Servico | Profile | Imagem / build | Portas no host (`127.0.0.1`) | Dependencias |
|---|---|---|---|---|
| `postgres` | padrao | `postgres:17-alpine` | `${POSTGRES_PORT:-5432}` | — |
| `rabbitmq` | padrao | `rabbitmq:4-management-alpine` | `${RABBITMQ_PORT:-5672}`, `${RABBITMQ_MANAGEMENT_PORT:-15672}` (UI) | — |
| `redis` | padrao | `redis:7-alpine` | `${REDIS_PORT:-6379}` | — |
| `mongodb` | padrao | `mongo:8` | `${MONGO_PORT:-27017}` | — |
| `minio` | padrao | `cgr.dev/chainguard/minio:latest` | `${MINIO_PORT:-9000}` (S3), `${MINIO_CONSOLE_PORT:-9001}` (console) | — |
| `minio-wait` | padrao | `cgr.dev/chainguard/minio-client:latest` | — | `minio` started; aguarda prontidao via `mc ready` e encerra |
| `minio-init` | padrao | `cgr.dev/chainguard/minio-client:latest` | — | `minio-wait` concluido; cria o bucket `${DELTA_BUCKET:-ledger-delta}` e encerra |
| `api` | `app` | `docker/dotnet/Dockerfile` | `${API_PORT:-8080}` | postgres, rabbitmq, redis, mongodb healthy |
| `bff` | `app` | `docker/dotnet/Dockerfile` | `${BFF_PORT:-8083}` | worker-movimentacoes healthy (via gRPC `:8082`) |
| `worker-movimentacoes` (réplicas: `WORKER_MOVIMENTACOES_REPLICAS`) | `app` | `docker/dotnet/Dockerfile` | — (gRPC interno `:8082`) | postgres, rabbitmq, redis, mongodb healthy |
| `worker-outbox` (réplicas: `WORKER_OUTBOX_REPLICAS`) | `app` | `docker/dotnet/Dockerfile` | — (gRPC interno `:8082`) | mongodb, rabbitmq healthy |
| `dbt` | `analytics` | `docker/dbt/Dockerfile` | — | minio-init concluido com sucesso |
| `jmeter` | `loadtest` | `${JMETER_IMAGE:-alpine/jmeter:5.6.3}` | — | `api` healthy |

- `make up` usa `--profile app` (1 API + 2 workers). `docker compose up -d` sem profile sobe as dependências (`postgres`, `rabbitmq`, `redis`, `mongodb`, `minio`, `minio-wait`, `minio-init`).
- Defaults já produzem **2 workers** (1 `worker-movimentacoes` + 1 `worker-outbox`); `WORKER_*_REPLICAS` aumenta cada papel independentemente.
- Credenciais e nomes de banco/vhost/bucket vêm de `infra/.env`; o `.env` é ignorado pelo Git.
- Volumes nomeados: `pgdata`, `rabbitmq_data`, `redis_data`, `mongo_data`, `minio_data`, `dbt_data`. `make reset` remove tudo (`down -v`).
- Configs de Redis (`appendonly`, `noeviction`) e RabbitMQ (`rabbitmq.conf`) estão versionadas em `docker/`.
- Filas/exchanges são declaradas pela aplicação na inicialização (topologia por papel); a infra não pré-declara filas para evitar divergência de contrato.
- O bucket Delta é criado de forma idempotente pelo `minio-init` (`mc mb --ignore-existing`).

### Dados e mensageria

| Componente | Papel na arquitetura |
|---|---|
| PostgreSQL (`postgres`) | Fonte da verdade do saldo; transações ACID de débito/crédito/lançamento e holds da saga de reserva executadas pelo `worker-movimentacoes` |
| Redis (`redis`) | Cache de idempotência (assinatura/hash da mensagem, TTL default 1h via `IDEMPOTENCY_HASH_TTL_HOURS`) |
| MongoDB (`mongodb`) | Outbox (`MONGO_OUTBOX_DB`, coleção `MONGO_OUTBOX_COLLECTION`) e extrato NoSQL (`MONGO_EXTRATO_DB`, coleção `MONGO_EXTRATO_COLLECTION`) |
| RabbitMQ (`rabbitmq`) | Mensageria assíncrona entre `worker-outbox` e `worker-movimentacoes` com propagação de `correlationId`/`traceId` |
| MinIO (`minio`) + Delta + dbt (`dbt`) | Extrato do mês anterior em tabelas Delta no bucket `DELTA_BUCKET`, modelado pelo dbt em `dbt_data` (DuckDB), isolado dos bancos operacionais e sem CDC/streaming/fanout |

## Projetos .NET

A imagem `docker/dotnet/Dockerfile` é multi-stage e parametrizada por serviço:

| Servico | Build arg `PROJECT` (default) | Build arg `ASSEMBLY_NAME` (default) | URL interna |
|---|---|---|---|
| `api` | `src/Ledger.Api/Ledger.Api.csproj` | `Ledger.Api.dll` | `:8080` (HTTP) e `:8082` (gRPC) |
| `bff` | `src/Ledger.Api.Bff/Ledger.Api.Bff.csproj` | `Ledger.Api.Bff.dll` | `:8080` (HTTP) — consome gRPC `:8082` do `worker-movimentacoes` |
| `worker-movimentacoes` | `src/Ledger.Worker.Movimentacoes/Ledger.Worker.Movimentacoes.csproj` | `Ledger.Worker.Movimentacoes.dll` | `:8081` (health) e `:8082` (gRPC) |
| `worker-outbox` | `src/Ledger.Worker.Outbox/Ledger.Worker.Outbox.csproj` | `Ledger.Worker.Outbox.dll` | `:8081` (health) e `:8082` (gRPC) |

Ajuste `API_PROJECT`, `WORKER_MOVIMENTACOES_PROJECT`, `WORKER_OUTBOX_PROJECT`, `API_ASSEMBLY_NAME`, `WORKER_MOVIMENTACOES_ASSEMBLY_NAME` e `WORKER_OUTBOX_ASSEMBLY_NAME` no `.env` se os nomes/caminhos forem outros. O pacote `Contracts` (NuGet) concentra DTOs, eventos e contratos gRPC compartilhados pelo monorepo. Para adicionar um novo worker de outro papel: crie o `.csproj`, adicione um bloco de serviço no `compose.yaml` com o mesmo Dockerfile/build args (e `profiles: ["app"]`), sem duplicar imagem.

### BFF mobile

`src/Ledger.Api.Bff` é uma fachada HTTP otimizada para apps mobile que **só fala com o backend via gRPC** (`LedgerMovimentacoes` em `worker-movimentacoes:8082`), sem acessar Postgres/Mongo/RabbitMQ diretamente:

| Rota BFF | Operação gRPC |
|---|---|
| `POST /mobile/v1/clientes` | `CriarConta` |
| `POST /mobile/v1/transferencias` (+ `X-Idempotency-Key`) | `SolicitarMovimentacao` → 202 |
| `GET /mobile/v1/transferencias/{id}` | `ConsultarMovimentacao` |
| `GET /mobile/v1/saldo/{contaId}` | `ConsultarSaldo` |
| `GET /mobile/v1/extrato/{contaId}?mes=yyyy-MM` | `ConsultarExtrato` |

Para permitir a submissão de transferências por gRPC, o contrato `LedgerMovimentacoes` ganhou o RPC `SolicitarMovimentacao`, implementado no `worker-movimentacoes` (escreve na outbox do MongoDB, respeitando a idempotência pela unicidade de `idempotency_key`). O BFF propaga `correlationId`/`traceparent` no metadata gRPC e usa a mesma resiliência (Polly) e rate limit configuráveis da API.

Contrato de infraestrutura esperado pela aplicação (`x-app-env` no `compose.yaml`):

- **Variáveis de ambiente** (já injetadas pelo compose; todas sobrescrevíveis em `infra/.env`):
  - `ConnectionStrings__Postgres` (Npgsql), `ConnectionStrings__Redis` (StackExchange.Redis) e `ConnectionStrings__Mongo` (MongoDB)
  - `Mongo__OutboxDatabase`, `Mongo__OutboxCollection`, `Mongo__ExtratoDatabase`, `Mongo__ExtratoCollection`
  - `RabbitMQ__Host`, `RabbitMQ__Port`, `RabbitMQ__VirtualHost`, `RabbitMQ__Username`, `RabbitMQ__Password`
  - `Grpc__Port` (default `8082`) e `Grpc__MovimentacoesAddress` (default `http://worker-movimentacoes:8082`; chamadas internas entre serviços restritas a gRPC, usando contratos em `Contracts`)
  - `Idempotency__HashTtlHours` (default `1`)
  - `Resilience__TimeoutSeconds`, `Resilience__Retry__MaxAttempts`, `Resilience__Retry__BaseDelayMs`, `Resilience__Retry__BackoffMultiplier`
  - `Resilience__CircuitBreaker__FailureRatio`, `Resilience__CircuitBreaker__MinimumThroughput`, `Resilience__CircuitBreaker__BreakDurationSeconds`
  - `RateLimiting__PermitLimitPerSecond` (default `200`, teto do pico)
  - `Outbox__BatchSize`, `Outbox__PollIntervalMs`, `Outbox__MaxAttempts`
  - `WORKER_ROLE` (`movimentacoes` ou `outbox`), `WORKER_CONCURRENCY`, `WORKER_PREFETCH`
- **Health endpoints**:
  - API: `GET /health` em `http://+:8080` (usado pelo healthcheck do container e pelo `smoke`).
  - Workers: `GET /health/ready` em `http://+:8081` (usado pelo healthcheck do container); recomenda-se também `/health/live`. O healthcheck usa `curl`, já instalado na imagem runtime.
- **Comunicação interna**: apenas gRPC na porta interna `8082` (`Grpc__Port`); nenhuma porta gRPC é publicada no host. A API publica somente HTTP `8080` em `127.0.0.1` para o JMeter/testes locais.
- **Shutdown gracioso**: workers têm `stop_grace_period: 45s` para terminar o processamento e dar ack. O entrypoint executa `dotnet` como PID 1 (`exec`), repassando `SIGTERM`.
- **Seguranca local**: containers da aplicação rodam como usuário não-root (`1654`), filesystem root read-only (com `/tmp` em `tmpfs`, `HOME=/tmp`), `no-new-privileges: true`; sem portas publicadas para workers.

## Compilacao e testes .NET

O monorepo em `src/` segue Vertical Slice e consome `Ledger.Contracts` como **pacote NuGet local** (nunca `ProjectReference`), publicado em `local-nuget/` na raiz:

| Projeto | Papel |
|---|---|
| `src/Ledger.Contracts` | DTOs `sealed record`, eventos, hash canônico e `.proto` gRPC (empacotado como `Ledger.Contracts`) |
| `src/Ledger.Infrastructure` | Options, resiliência (Polly), outbox MongoDB e topologia RabbitMQ (utilidades internas) |
| `src/Ledger.Api` | Vertical Slice HTTP (`/api/v1/...`), idempotência Redis+Lua, rate limit, gRPC gateway |
| `src/Ledger.Api.Bff` | BFF mobile (`/mobile/v1/...`) que consome o backend exclusivamente via gRPC |
| `src/Ledger.Worker.Outbox` | Publica eventos da outbox no RabbitMQ (claim atômico + lease + retry/backoff; após `Outbox__MaxAttempts` marca `Failed` no MongoDB — DLQ lógica, não a fila RabbitMQ) |
| `src/Ledger.Worker.Movimentacoes` | Consome RabbitMQ com idempotência, aplica transferência ACID/saga de reserva no Postgres, projeta extrato no MongoDB e trata retry/backoff e DLQ |
| `src/Ledger.ExtratoExport` | Exporta o extrato do mês anterior (MongoDB) para Delta Lake no MinIO |
| `tests/Ledger.UnitTests` | Testes unitários (xUnit) de hash, backoff, resiliência e defaults de options |

O `NuGet.Config` na raiz aponta **somente** para `local-nuget/` (`<clear/>`), e o feed já contém o `Ledger.Contracts` e os pacotes externos espelhados. Para empacotar/restaurar/compilar/testar sem Docker:

```bash
cd infra
make pack           # dotnet pack Ledger.Contracts -> local-nuget/
make restore-dotnet # dotnet restore Ledger.sln (feed local)
make build-dotnet   # dotnet build Ledger.sln -c Release
make test           # roda os testes unitarios (artefatos em tmpfs)
```

> `make test` chama `scripts/test.sh`, que usa `UseArtifactsOutput` apontando para um tmpfs. Isso é necessário quando o repositório está em um volume sem suporte a `mmap` (ex.: NTFS/FUSE), onde o `testhost` do .NET não consegue mapear assemblies e aborta com "Invalid runtimeconfig.json".

## Escala dos workers

- Pelo `.env` (persistente): ajuste `WORKER_MOVIMENTACOES_REPLICAS` / `WORKER_OUTBOX_REPLICAS` e rode `make up`.
- Pontual: `make scale SERVICE=worker-outbox REPLICAS=3`.
- Réplicas do mesmo papel compartilham a(s) fila(s) do RabbitMQ (competing consumers). A aplicação deve usar ack manual, idempotência e `prefetch` limitado (`WORKER_*_PREFETCH`) para distribuir bem a carga.
- Não há `container_name` em API/workers para permitir escala; a API fica com 1 réplica fixa (porta publicada).

## Delta Lake + dbt (extrato do mês anterior)

O perfil `analytics` executa o runner `dbt` (imagem `docker/dbt/Dockerfile`) contra as tabelas Delta no MinIO. Ele **não acessa PostgreSQL nem MongoDB operacionais**: o job em lote de exportação do extrato do mês anterior (`Ledger.ExtratoExport`, Extrato NoSQL → Delta) popula `DELTA_EXTRATO_URI` no bucket `DELTA_BUCKET` antes da execução, respeitando o recorte mensal e sem CDC/streaming/fanout.

```bash
make dbt                                           # dbt build no projeto infra/dbt
DELTA_EXTRATO_URI=s3://ledger-delta/extrato/2026-11 make dbt
docker compose --profile analytics run --rm dbt run --profiles-dir /dbt --project-dir /dbt
```

- `profiles.yml` usa DuckDB em `/data/analytics.duckdb` (volume `dbt_data`) e lê S3 via segredo apontando para `minio:9000` (`url_style: path`, sem TLS no ambiente local).
- O modelo `stg_extrato_mes_anterior` faz `delta_scan()` em `DELTA_EXTRATO_URI`; os logs/target ficam em `/tmp/dbt` (fora do bind read-only do projeto).
- A imagem pré-instala as extensões DuckDB `delta` e `httpfs` no build; o `minio-init` cria o bucket idempotentemente.

## JMeter — teste de stress

O `jmeter` só roda com o profile `loadtest`, em modo non-GUI, dentro da rede `backend`, apontando para `http://api:8080` (não use `localhost` dentro do container). Como ele depende da `api` (profile `app`), os comandos diretos precisam dos dois profiles: `docker compose --profile app --profile loadtest run --rm jmeter ...`; o wrapper abaixo já cuida disso.

A imagem `alpine/jmeter:5.6.3` é sobrescrita via `JMETER_IMAGE`; o compose define `entrypoint: ["jmeter"]` para chamar o binário direto (respeitando `JMETER_JVM_ARGS`) em vez do entrypoint da imagem, que recalcula o heap pela memória do host. A imagem alternativa precisa ter `jmeter` no `PATH`.

```bash
make stress                                   # 50 threads, ramp 15s, 120s, 100 req/s, 70% POST / 30% GET
make stress TARGET_RPS=10 THREADS=10 RAMPUP=5 DURATION=60
make stress TARGET_RPS=200 THREADS=100 RAMPUP=30 DURATION=120
FAIL_ON_ERROR=1 make stress TARGET_RPS=100    # retorna codigo != 0 se houver amostra com falha
```

O wrapper (`scripts/run-stress-test.sh`):

1. sobe a stack (`--profile app up -d --build`) e aguarda a API ficar `healthy` (até 180s);
2. garante `jmeter/data/contas.csv` (copia o exemplo se ausente);
3. executa o JMeter com `RUN_ID` (timestamp ou informado) e grava em `jmeter/results/<RUN_ID>/`:
   - `result.jtl`, `jmeter.log` e `report/index.html` (HTML Dashboard);
4. imprime total de amostras e falhas.

O plano `stress-test.jmx` contém:

- **Thread Group** com duração (`DURATION`), ramp-up (`RAMPUP`), `THREADS` usuários virtuais e parada graciosa;
- **Constant Throughput Timer** controlando o teto global de requisições (`TARGET_RPS * 60` req/min);
- **CSV Data Set Config** lendo `/tests/data/contas.csv` (`contaOrigemId,contaDestinoId,valorCentavos`, reciclagem de linhas);
- **Throughput Controllers** com a mistura `MOVEMENT_PERCENT`% de `POST` de movimentação e o restante de `GET` de saldo;
- **HTTP Request Defaults** para `JMETER_SCHEME`/`JMETER_HOST`/`JMETER_PORT` e timeouts configuráveis;
- **Headers por requisição**: `X-Correlation-Id` (UUID) em todas e `X-Idempotency-Key` (UUID) nos POSTs;
- **Asserts**: status `202` no POST (aceita e processada assincronamente), `200` no GET e `Duration Assertion` com `MAX_LATENCY_MS`;
- **Think Time** uniforme (`THINK_TIME` + jitter `THINK_TIME_JITTER`, em ms).

### Parametros (Makefile ou variáveis de ambiente)

| Variavel | Default | Descricao |
|---|---|---|
| `THREADS` | `50` | Usuarios virtuais |
| `RAMPUP` | `15` | Ramp-up em segundos |
| `DURATION` | `120` | Duracao do teste em segundos |
| `THINK_TIME` | `200` | Pausa base entre requisicoes (ms) |
| `THINK_TIME_JITTER` | `50` | Jitter aleatorio adicional (ms) |
| `TARGET_RPS` | `100` | Teto de requisicoes por segundo (agregado) |
| `MOVEMENT_PERCENT` | `70` | % de POSTs de movimentacao (1–99) |
| `MAX_LATENCY_MS` | `2000` | Latencia maxima aceita por amostra (assert) |
| `FAIL_ON_ERROR` | `0` | `1` para retornar erro se alguma amostra falhar |
| `JMETER_SCHEME` / `JMETER_HOST` / `JMETER_PORT` | `http` / `api` / `8080` | Alvo dentro da rede Docker |
| `MOVEMENT_PATH` | `/api/v1/movimentacoes` | Path do POST de movimentacao |
| `BALANCE_PATH_PREFIX` / `BALANCE_PATH_SUFFIX` | `/api/v1/clientes` / `/saldo` | Monta `PREFIX/<contaId>SUFFIX` |
| `CONNECT_TIMEOUT_MS` / `RESPONSE_TIMEOUT_MS` | `2000` / `5000` | Timeouts HTTP do sampler (via ambiente) |
| `RUN_ID` | timestamp | Nome da pasta de resultados (via ambiente) |
| `JMETER_IMAGE` / `JMETER_JVM_ARGS` | `alpine/jmeter:5.6.3` / `-Xms512m -Xmx1g` | Definidos no `.env` |

> Os paths default já correspondem ao contrato atual da API (`/api/v1/movimentacoes` e `/api/v1/clientes/<contaId>/saldo`) e podem ser ajustados via `MOVEMENT_PATH`, `BALANCE_PATH_PREFIX` e `BALANCE_PATH_SUFFIX` (por exemplo, em `make stress ...`) sem precisar editar o `.jmx`. O throughput real também depende de `THREADS`/`THINK_TIME`: dimensione threads suficientes para o `TARGET_RPS` desejado.

### Massa de contas

```bash
make seed                                              # gera 10 contas em ciclo em jmeter/data/contas.csv
SEED_COUNT=100 make seed                               # quantidade customizada
SEED_CREATE_ACCOUNTS=1 make seed                       # alem do CSV, cria as contas via POST na API
SEED_SALDO_INICIAL_CENTAVOS=10000000 make seed         # saldo inicial de cada conta (default R$ 100.000,00)
```

O CSV gerado tem colunas `contaOrigemId,contaDestinoId,valorCentavos` e organiza as transferências como um ciclo `A->B->C->...->A`, mantendo os saldos aproximadamente constantes. Com `SEED_CREATE_ACCOUNTS=1`, o script envia `POST ${SEED_API_BASE_URL:-http://127.0.0.1:${API_PORT}}${SEED_ACCOUNTS_PATH}` (default `/api/v1/clientes`) com o body de `SEED_ACCOUNTS_BODY_TEMPLATE` (default `{"id":"{{id}}","nome":"{{name}}","saldoInicialCentavos":{{saldo}}}`). Sem `SEED_CREATE_ACCOUNTS`, apenas o CSV é gerado e as contas devem existir na API antes do teste.

### Teste E2E via BFF (`stress-test-e2e.jmx`)

Diferente do teste de stress acima (que atinge a API em `/api/v1/...`), o
`stress-test-e2e.jmx` executa todo o fluxo pelo **BFF** (`http://bff:8080` na
rede Docker; `http://127.0.0.1:${BFF_PORT:-8083}` no host para a verificação):

- **setUp Thread Group:** gera em runtime 50 contas com UUID v4 (`UUID.randomUUID()`)
  e cria cada uma via `POST /mobile/v1/clientes` (assert `200`). Os IDs são
  compartilhados com o grupo principal via propriedades do JMeter e gravados em
  `results/<RUN_ID>/contas-<RUN_ID>.csv`.
- **Thread Group principal:** executa exatamente `E2E_OPERATIONS` operações
  (default 2000) distribuídas em `E2E_THREADS` threads (`loops = operações / threads`,
  por isso `E2E_OPERATIONS` deve ser divisível por `E2E_THREADS`). Cada iteração
  sorteia via JSR223/Groovy:
  - tipo ponderado: transferência 50%, crédito 25%, débito 25%
    (`E2E_WEIGHT_TRANSFER`/`E2E_WEIGHT_CREDIT`/`E2E_WEIGHT_DEBIT`);
  - contas aleatórias entre as 50 (destino diferente da origem em transferência);
  - valor entre `E2E_MIN_AMOUNT_CENTS` e `E2E_MAX_AMOUNT_CENTS`;
  - `X-Correlation-Id` e `X-Idempotency-Key` únicos por operação.
  Envia `POST /mobile/v1/transferencias` (assert `202`) e registra cada operação
  aceita em `results/<RUN_ID>/operacoes-<RUN_ID>.csv`.
- **Verificação automática via BFF (`verify-stress-e2e.sh`):**
  aguarda o processamento assíncrono convergir e valida:
  - todas as 50 contas com lançamentos no extrato;
  - total de lançamentos = `2 × transferências + créditos + débitos` e mix de
    descritivos `Transferencia`/`Recebimento`/`Pagamento`;
  - status `Completed` para as 2000 operações
    (`GET /mobile/v1/transferencias/{operationId}`);
  - conservação de saldo por conta e total (`GET /mobile/v1/saldo/{contaId}`);
  - DLQ sem crescimento em relação ao baseline capturado antes do JMeter
    (`results/<RUN_ID>/dlq-baseline.txt`).
- **Massa:** saldo inicial default `100000000` centavos (R$ 1.000.000,00) e valor
  máximo `5000` centavos; mesmo no pior caso (2000 débitos) não há
  `SALDO_INSUFICIENTE`.

```bash
make stress-e2e                                      # 50 contas, 2000 operacoes, 10 threads, validacao completa
make stress-e2e E2E_OPERATIONS=2000 E2E_THREADS=5    # menos concorrencia (evita rate limit do BFF)
make stress-e2e E2E_WEIGHT_TRANSFER=40 E2E_WEIGHT_CREDIT=30 E2E_WEIGHT_DEBIT=30
make stress-e2e E2E_SKIP_VERIFY=1                    # apenas executa o JMeter
```

Parâmetros principais (Makefile ou variáveis de ambiente):

| Variavel | Default | Descricao |
|---|---|---|
| `E2E_ACCOUNTS` | `50` | Contas distintas criadas via BFF (UUID v4 em runtime) |
| `E2E_OPERATIONS` | `2000` | Total de operações (deve ser divisível por `E2E_THREADS`) |
| `E2E_THREADS` | `10` | Threads do JMeter (cada uma executa `E2E_OPERATIONS / E2E_THREADS`) |
| `E2E_RAMPUP` | `1` | Ramp-up em segundos |
| `E2E_THINK_TIME` / `E2E_THINK_TIME_JITTER` | `50` / `20` | Pausa entre operações (ms) |
| `E2E_INITIAL_BALANCE_CENTS` | `100000000` | Saldo inicial de cada conta criada |
| `E2E_MIN_AMOUNT_CENTS` / `E2E_MAX_AMOUNT_CENTS` | `100` / `5000` | Faixa aleatória do valor |
| `E2E_WEIGHT_TRANSFER` / `E2E_WEIGHT_CREDIT` / `E2E_WEIGHT_DEBIT` | `50` / `25` / `25` | Pesos da randomização dos tipos |
| `E2E_MAX_LATENCY_MS` | `10000` | Latência máxima aceita por amostra (assert) |
| `E2E_VERIFY_TIMEOUT_SECONDS` | `300` | Timeout aguardando o processamento assíncrono convergir |
| `E2E_SKIP_VERIFY` | `0` | `1` para não rodar a verificação pós-teste |
| `RUN_ID` | timestamp | Nome da pasta de resultados (via ambiente) |

> O teste usa valores de `tipo` em minúsculo (`transferencia`/`credito`/`debito`)
> conforme o OpenAPI do BFF; o BFF normaliza o `tipo` de forma case-insensitive.
> O BFF limita requisições por segundo (`RATE_LIMIT_PER_SECOND`, default 200):
> com 10 threads e think time de 50 ms a vazão fica abaixo do limite; para
> aumentar a concorrência, ajuste `RATE_LIMIT_PER_SECOND` no `.env`.

### DLQ — diagnóstico, replay e purge

A fila `ledger.movimentacoes.dlq` é terminal: o worker publica nela **antes** de
dar ack na entrega original (com publisher confirm) e nunca faz requeue
automático de mensagens venenosas. Cada mensagem enviada pelo worker carrega
headers para triagem sem depender dos logs:

| Header | Conteúdo |
|---|---|
| `x-dlq-reason` | `invalid_json`, `invalid_payload`, `invalid_message`, `conflict` ou `retries_exhausted` |
| `x-error-code` | Código canônico (`JSON_INVALIDO`, `MENSAGEM_INVALIDA`, `HASH_INVALIDO`, `IDEMPOTENCY_CONFLICT`, `TENTATIVAS_ESGOTADAS`, etc.) |
| `x-attempt` | Número da tentativa que gerou a entrada na DLQ (1 = primeira entrega) |
| `x-failed-at` | Timestamp UTC ISO-8601 da falha |
| `x-error-message` | Detalhe opcional truncado (exceção ou erro de validação) |

Mensagens legadas (enviadas antes desses headers existirem) continuam legíveis:
o script usa `x-death[0].reason` como fallback (`legacy:rejected`).

As retentativas transientes usam `RESILIENCE_RETRY_MAX_ATTEMPTS` (default `5`) e
`RESILIENCE_RETRY_BASE_DELAY_MS` (default `1000`, backoff exponencial `×2`),
aumentando a janela antes de uma falha de infraestrutura cair na DLQ.

#### Classificação e política

O script `infra/scripts/dlq.sh` valida o payload e o `PayloadHash` (mesmo
algoritmo do `Ledger.Contracts`) e consulta `operations` no Postgres:

| Classificação | Quando ocorre | Ação no `replay` |
|---|---|---|
| `replayable` | Payload/hash válidos e nenhuma operação no banco | Republica na exchange `ledger.movimentacoes` (`transferencia.solicitada`), limpa `x-retry-count`/`x-attempt`/`x-death`/`x-dlq-*`, incrementa `x-replay-count` e grava `x-replay-at`; só remove da DLQ após o publish ser roteado |
| `discard_duplicate` | Operação já existe com mesmo hash e status `Completed` | Remove da DLQ sem republicar (idempotência) |
| `discard_terminal` | Operação já existe com mesmo hash e status `Failed` | Remove da DLQ sem republicar (falha de negócio já terminal) |
| `skip_conflict` | `operationId`/`idempotency_key` existem com payload divergente | Mantém na DLQ para investigação manual |
| `skip_in_progress` | Operação existe com status `Processing` | Mantém na DLQ para investigação manual |
| `invalid_payload` | JSON inválido, campos obrigatórios ausentes, tipo inválido ou hash divergente | Mantém na DLQ; corrija o produtor/reemita uma mensagem válida e faça `purge` da original |
| `unknown_db` | Postgres indisponível na consulta | `list`/`inspect` avisam; `replay --execute` aborta sem alterar a DLQ |

O replay é **dry-run por padrão**. Se o publish de uma mensagem falhar durante
uma execução, as mensagens já extraídas da DLQ são restauradas; se a restauração
também falhar, o conteúdo é salvo em `infra/jmeter/results/dlq-rescue-*.json`.
A ordenação da DLQ pode mudar após operações que preservam mensagens não
selecionadas (elas são republicadas na DLX).

```bash
make dlq-list                                # tabela com payload válido, status no banco e classificação
make dlq-inspect OP=<operationId>            # detalhe de uma operação
make dlq-inspect CORRELATION=<correlationId>
make dlq-replay OP=<operationId>             # dry-run: mostra o que seria feito
make dlq-replay OP=<operationId> EXECUTE=1   # aplica o replay
make dlq-replay ALL=1                        # dry-run de tudo
make dlq-replay ALL=1 EXECUTE=1
make dlq-purge OP=<operationId>              # preview do que seria removido
make dlq-purge OP=<operationId> YES=1        # remove a mensagem
make dlq-purge ALL=1 YES=1                   # limpa toda a DLQ
```

Uso direto do script (com `--json` para automação e `--limit` para filas
maiores que `DLQ_LIMIT`, default `1000`):

```bash
infra/scripts/dlq.sh list --json
infra/scripts/dlq.sh inspect --correlation-id <id>
infra/scripts/dlq.sh replay --operation-id <id> --execute
infra/scripts/dlq.sh purge --all --yes
```

> `make stress-e2e` grava o tamanho da DLQ em
> `jmeter/results/<RUN_ID>/dlq-baseline.txt` antes do JMeter e a verificação
> falha se a quantidade de mensagens crescer durante o teste. Para revalidar uma
> execução antiga sem o arquivo de baseline, informe
> `E2E_DLQ_BASELINE_COUNT=<n>` ao rodar `verify-stress-e2e.sh`.

## Comandos uteis

```bash
make help
make logs SERVICE=api
make logs SERVICE=worker-outbox
make ps
make restart SERVICE=worker-movimentacoes
make dbt
make stress-clean
make dlq-list
make dlq-inspect OP=<operationId>
make reset
```
