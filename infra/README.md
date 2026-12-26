# Infra local — Ledger

Estrutura de subida local via Docker Compose: **1 API**, **2 workers de papéis distintos** (`worker-ledger` e `worker-projection`, ambos escaláveis), **PostgreSQL**, **RabbitMQ**, **Redis** e **JMeter** para testes de stress.

> Nada aqui depende de nuvem, Terraform ou Kubernetes: tudo roda em containers locais, com portas publicadas apenas em `127.0.0.1`.

## Estrutura

```
infra/
├── compose.yaml                     # stack completa (profiles: app, loadtest)
├── .env.example                     # variaveis de ambiente (copiar para .env)
├── Makefile                         # atalhos de operacao
├── docker/
│   ├── dotnet/Dockerfile            # imagem unica para API e workers (ARG PROJECT/ASSEMBLY_NAME)
│   ├── postgres/init/01-init.sql    # init do banco (roda so na primeira subida do volume)
│   ├── rabbitmq/rabbitmq.conf       # configuracao do broker
│   └── redis/redis.conf             # appendonly, sem eviccao silenciosa
├── jmeter/
│   ├── stress-test.jmx              # plano de teste de stress (non-GUI)
│   ├── user.properties              # formato do .jtl e relatorio HTML
│   ├── data/contas.csv.example      # massa de contas (copia gerada em data/contas.csv)
│   └── results/                     # resultados por execucao (gitignored)
└── scripts/
    ├── lib.sh                       # funcoes compartilhadas
    ├── smoke-test.sh                # valida containers, replicas e health da API
    ├── seed-load-test-data.sh       # gera CSV de contas e opcionalmente cria via API
    └── run-stress-test.sh           # wrapper de execucao do JMeter
```

O `.dockerignore` na raiz do repositorio impede que `.env`, resultados do JMeter e artefatos locais entrem no contexto de build.

## Pre-requisitos

- Docker Engine com plugin `docker compose` (v2)
- `make`, `bash`, `curl`
- Projetos .NET em `src/` (a pasta esta vazia neste momento; veja [Projetos .NET](#projetos-net))

## Inicio rapido

```bash
cd infra
make env          # cria infra/.env a partir de .env.example
# edite infra/.env (senhas, caminhos dos .csproj, replicas, portas)
make config       # opcional: valida/renderiza o compose
make deps         # sobe apenas postgres, rabbitmq e redis (funciona sem o codigo .NET)
make up           # build + sobe API e workers (perfil app)
make smoke        # valida containers saudaveis e GET /health da API
```

Sem `src/` populado, apenas `make deps` e `make config` funcionam; `make up` falha no build com mensagem indicando o `.csproj` ausente.

## Servicos

| Servico | Profile | Portas no host (`127.0.0.1`) | Dependencias |
|---|---|---|---|
| `postgres` (`postgres:17-alpine`) | padrao | `${POSTGRES_PORT:-5432}` | — |
| `rabbitmq` (`rabbitmq:4-management-alpine`) | padrao | `${RABBITMQ_PORT:-5672}`, `${RABBITMQ_MANAGEMENT_PORT:-15672}` (UI) | — |
| `redis` (`redis:7-alpine`) | padrao | `${REDIS_PORT:-6379}` | — |
| `api` | `app` | `${API_PORT:-8080}` | postgres, rabbitmq, redis healthy |
| `worker-ledger` (réplicas: `WORKER_LEDGER_REPLICAS`) | `app` | — | postgres, rabbitmq, redis healthy |
| `worker-projection` (réplicas: `WORKER_PROJECTION_REPLICAS`) | `app` | — | postgres, rabbitmq, redis healthy |
| `jmeter` | `loadtest` | — | `api` healthy |

- `make up` usa `--profile app` (1 API + workers). `docker compose up -d` sem profile sobe só as dependências.
- Defaults já produzem **2 workers** (1 `worker-ledger` + 1 `worker-projection`); `WORKER_*_REPLICAS` aumenta cada papel independentemente.
- Credenciais e nomes de banco/vhost vêm de `infra/.env`; o `.env` é ignorado pelo Git.
- Volumes nomeados: `pgdata`, `rabbitmq_data`, `redis_data`. `make reset` remove tudo (`down -v`).
- Configs de Redis (`appendonly`, `noeviction`) e RabbitMQ (`rabbitmq.conf`) estão versionadas em `docker/`.
- Filas/exchanges são declaradas pela aplicação na inicialização (topologia por papel); a infra não pré-declara filas para evitar divergência de contrato.

### Projetos .NET

A imagem `docker/dotnet/Dockerfile` é multi-stage e parametrizada por serviço:

| Servico | Build arg `PROJECT` (default) | Build arg `ASSEMBLY_NAME` (default) | URL interna |
|---|---|---|---|
| `api` | `src/Ledger.Api/Ledger.Api.csproj` | `Ledger.Api.dll` | `:8080` |
| `worker-ledger` | `src/Ledger.Worker.Ledger/Ledger.Worker.Ledger.csproj` | `Ledger.Worker.Ledger.dll` | `:8081` (health) |
| `worker-projection` | `src/Ledger.Worker.Projection/Ledger.Worker.Projection.csproj` | `Ledger.Worker.Projection.dll` | `:8081` (health) |

Ajuste `API_PROJECT`, `WORKER_*_PROJECT`, `API_ASSEMBLY_NAME`, `WORKER_*_ASSEMBLY_NAME` no `.env` se os nomes/caminhos forem outros. Para adicionar um novo worker de outro papel: crie o `.csproj`, adicione um bloco de serviço no `compose.yaml` com o mesmo Dockerfile/Dockerfile args (e `profiles: ["app"]`), sem duplicar imagem.

Contrato de infraestrutura esperado pela aplicação:

- **Variáveis de ambiente** (já injetadas pelo compose):
  - `ConnectionStrings__Postgres` (Npgsql) e `ConnectionStrings__Redis` (StackExchange.Redis)
  - `RabbitMQ__Host`, `RabbitMQ__Port`, `RabbitMQ__VirtualHost`, `RabbitMQ__Username`, `RabbitMQ__Password`
  - `WORKER_ROLE` (`ledger` ou `projection`), `WORKER_CONCURRENCY`, `WORKER_PREFETCH`
- **Health endpoints**:
  - API: `GET /health` em `http://+:8080` (usado pelo healthcheck do container e pelo `smoke`).
  - Workers: `GET /health/ready` em `http://+:8081` (usado pelo healthcheck do container); recomenda-se também `/health/live`. O healthcheck usa `curl`, já instalado na imagem runtime.
- **Shutdown gracioso**: workers têm `stop_grace_period: 45s` para terminar o processamento e dar ack. O entrypoint executa `dotnet` como PID 1 (`exec`), repassando `SIGTERM`.
- **Seguranca local**: containers da aplicação rodam como usuário não-root (`1654`), filesystem root read-only (com `/tmp` em `tmpfs`, `HOME=/tmp`), `no-new-privileges: true`; sem portas publicadas para workers.

## Escala dos workers

- Pelo `.env` (persistente): ajuste `WORKER_LEDGER_REPLICAS` / `WORKER_PROJECTION_REPLICAS` e rode `make up`.
- Pontual: `make scale SERVICE=worker-projection REPLICAS=3`.
- Réplicas do mesmo papel compartilham a(s) fila(s) do RabbitMQ (competing consumers). A aplicação deve usar ack manual, idempotência e `prefetch` limitado (`WORKER_*_PREFETCH`) para distribuir bem a carga.
- Não há `container_name` em API/workers para permitir escala; a API fica com 1 réplica fixa (porta publicada).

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
- **CSV Data Set Config** lendo `/tests/data/contas.csv` (`contaId,tipo,valor`, reciclagem de linhas);
- **Throughput Controllers** com a mistura `MOVEMENT_PERCENT`% de `POST` de movimentação e o restante de `GET` de saldo;
- **HTTP Request Defaults** para `JMETER_SCHEME`/`JMETER_HOST`/`JMETER_PORT` e timeouts configuráveis;
- **Headers por requisição**: `X-Correlation-Id` (UUID) em todas e `X-Idempotency-Key` (UUID) nos POSTs;
- **Asserts**: status `200/201` no POST, `200` no GET e `Duration Assertion` com `MAX_LATENCY_MS`;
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

> Os paths default são placeholders até o contrato da API ser fechado. Ajuste-os via `MOVEMENT_PATH`, `BALANCE_PATH_PREFIX` e `BALANCE_PATH_SUFFIX` (por exemplo, em `make stress ...`) sem precisar editar o `.jmx`. O throughput real também depende de `THREADS`/`THINK_TIME`: dimensione threads suficientes para o `TARGET_RPS` desejado.

### Massa de contas

```bash
make seed                                              # gera 20 contas aleatorias em jmeter/data/contas.csv
SEED_COUNT=100 make seed                               # quantidade customizada
SEED_ACCOUNTS_PATH=/api/v1/clientes make seed          # alem do CSV, cria as contas via POST na API
```

Com `SEED_ACCOUNTS_PATH` definido, o script envia `POST ${SEED_API_BASE_URL:-http://127.0.0.1:${API_PORT}}${SEED_ACCOUNTS_PATH}` com o body de `SEED_ACCOUNTS_BODY_TEMPLATE` (default `{"id":"{{id}}","nome":"{{name}}"}`). Ajuste o template/URL ao contrato real. Sem `SEED_ACCOUNTS_PATH`, apenas o CSV é gerado e as contas devem existir na API antes do teste.

## Comandos uteis

```bash
make help
make logs SERVICE=api
make ps
make restart SERVICE=worker-projection
make stress-clean
make reset
```
