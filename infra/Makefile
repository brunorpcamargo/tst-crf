SHELL := /bin/bash

INFRA_DIR := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))
ROOT_DIR := $(abspath $(INFRA_DIR)/..)
ENV_FILE := $(INFRA_DIR)/.env
COMPOSE := docker compose --project-directory $(INFRA_DIR) --file $(INFRA_DIR)/compose.yaml --env-file $(ENV_FILE)

# Parametros do teste de stress (sobrescreva via `make stress VAR=valor`).
THREADS ?= 50
RAMPUP ?= 15
DURATION ?= 120
THINK_TIME ?= 200
THINK_TIME_JITTER ?= 50
TARGET_RPS ?= 100
MOVEMENT_PERCENT ?= 70
MAX_LATENCY_MS ?= 2000
FAIL_ON_ERROR ?= 0

# Alvo do JMeter dentro da rede Docker e contrato de endpoints da API.
JMETER_SCHEME ?= http
JMETER_HOST ?= api
JMETER_PORT ?= 8080
MOVEMENT_PATH ?= /api/v1/movimentacoes
BALANCE_PATH_PREFIX ?= /api/v1/clientes
BALANCE_PATH_SUFFIX ?= /saldo

SEED_COUNT ?= 10

# Parametros do teste E2E/stress via BFF (sobrescreva via `make stress-e2e VAR=valor`).
E2E_ACCOUNTS ?= 50
E2E_OPERATIONS ?= 2000
E2E_THREADS ?= 10
E2E_RAMPUP ?= 1
E2E_THINK_TIME ?= 50
E2E_THINK_TIME_JITTER ?= 20
E2E_INITIAL_BALANCE_CENTS ?= 100000000
E2E_MIN_AMOUNT_CENTS ?= 100
E2E_MAX_AMOUNT_CENTS ?= 5000
E2E_WEIGHT_TRANSFER ?= 50
E2E_WEIGHT_CREDIT ?= 25
E2E_WEIGHT_DEBIT ?= 25
E2E_MAX_LATENCY_MS ?= 10000
E2E_VERIFY_TIMEOUT_SECONDS ?= 300
E2E_SKIP_VERIFY ?= 0

# Filtros/opcoes dos alvos de DLQ (sobrescreva via `make dlq-... OP=...`).
DLQ_SELECTOR = $(if $(OP),--operation-id "$(OP)") $(if $(CORRELATION),--correlation-id "$(CORRELATION)") $(if $(ALL),--all)
DLQ_COMMON_ARGS = $(DLQ_SELECTOR) $(if $(LIMIT),--limit $(LIMIT)) $(DLQ_ARGS)

export THREADS RAMPUP DURATION THINK_TIME THINK_TIME_JITTER TARGET_RPS
export MOVEMENT_PERCENT MAX_LATENCY_MS FAIL_ON_ERROR
export JMETER_SCHEME JMETER_HOST JMETER_PORT
export MOVEMENT_PATH BALANCE_PATH_PREFIX BALANCE_PATH_SUFFIX
export SEED_COUNT
export E2E_ACCOUNTS E2E_OPERATIONS E2E_THREADS E2E_RAMPUP E2E_THINK_TIME E2E_THINK_TIME_JITTER
export E2E_INITIAL_BALANCE_CENTS E2E_MIN_AMOUNT_CENTS E2E_MAX_AMOUNT_CENTS
export E2E_WEIGHT_TRANSFER E2E_WEIGHT_CREDIT E2E_WEIGHT_DEBIT E2E_MAX_LATENCY_MS E2E_VERIFY_TIMEOUT_SECONDS E2E_SKIP_VERIFY

.DEFAULT_GOAL := help
.PHONY: help env deps up down restart build ps logs smoke scale reset config seed stress stress-e2e stress-clean dlq-list dlq-inspect dlq-replay dlq-purge dbt pack restore-dotnet build-dotnet test

$(ENV_FILE):
	@cp "$(INFRA_DIR)/.env.example" "$(ENV_FILE)"
	@echo "==> $(ENV_FILE) criado a partir de .env.example. Revise as senhas antes de subir."

help:
	@echo "Stack local (Docker Compose): 1 API + 2 workers + Postgres + RabbitMQ + Redis + MongoDB + MinIO/Delta + dbt + JMeter"
	@echo ""
	@echo "Uso: make <alvo> [VAR=valor]"
	@echo ""
	@echo "  env           Cria infra/.env a partir de .env.example (se nao existir)"
	@echo "  deps          Sobe apenas as dependencias (postgres, rabbitmq, redis, mongodb, minio + bucket Delta)"
	@echo "  up            Sobe a stack da aplicacao (perfil app): API, worker-movimentacoes e worker-outbox"
	@echo "  down          Derruba containers da aplicacao e do loadtest (mantem volumes)"
	@echo "  restart       Reinicia SERVICE (ex.: make restart SERVICE=api)"
	@echo "  build         Faz build das imagens da API e dos workers"
	@echo "  ps            Lista containers dos perfis app, analytics e loadtest"
	@echo "  logs          Acompanha logs (opcional: SERVICE=api)"
	@echo "  smoke         Valida containers saudaveis, replicas e /health da API"
	@echo "  scale         Escala um worker: make scale SERVICE=worker-outbox REPLICAS=3"
	@echo "  seed          Gera jmeter/data/contas.csv (SEED_COUNT=10 por padrao)"
	@echo "  stress        Executa o teste de stress JMeter (ver parametros no README)"
	@echo "  stress-e2e    Executa teste E2E via BFF (50 contas + 2000 operacoes randomicas + validacao)"
	@echo "  stress-clean  Remove resultados antigos de jmeter/results"
	@echo "  dlq-list      Lista mensagens da DLQ de movimentacoes (LIMIT=1000)"
	@echo "  dlq-inspect   Detalha mensagens da DLQ (OP=<id> ou CORRELATION=<id>)"
	@echo "  dlq-replay    Reprocessa mensagens da DLQ (dry-run; use EXECUTE=1)"
	@echo "  dlq-purge     Remove mensagens da DLQ (preview; use YES=1; ALL=1 para tudo)"
	@echo "  dbt           Executa o dbt no extrato Delta do mes anterior (perfil analytics)"
	@echo "  reset         Derruba tudo e apaga os volumes (destrutivo)"
	@echo "  config        Renderiza a configuracao final do Compose"
	@echo ""
	@echo "Compilacao/testes .NET (nao requer Docker; usa o feed local-nuget):"
	@echo "  pack          Empacota Ledger.Contracts e publica em local-nuget/"
	@echo "  restore-dotnet  Restaura a solucao a partir do feed local-nuget"
	@echo "  build-dotnet  Compila a solucao em Release"
	@echo "  test          Executa os testes unitarios (artefatos em tmpfs)"
	@echo ""
	@echo "JMeter: THREADS=$(THREADS) RAMPUP=$(RAMPUP)s DURATION=$(DURATION)s THINK_TIME=$(THINK_TIME)ms TARGET_RPS=$(TARGET_RPS)"

env:
	@if [ -f "$(ENV_FILE)" ]; then \
		echo "==> $(ENV_FILE) ja existe."; \
	else \
		cp "$(INFRA_DIR)/.env.example" "$(ENV_FILE)"; \
		echo "==> $(ENV_FILE) criado a partir de .env.example. Revise as senhas antes de subir."; \
	fi

deps: $(ENV_FILE)
	$(COMPOSE) up -d
	$(COMPOSE) ps

up: $(ENV_FILE)
	$(COMPOSE) --profile app up -d --build

down: $(ENV_FILE)
	$(COMPOSE) --profile app --profile analytics --profile loadtest down --remove-orphans

restart: $(ENV_FILE)
	$(COMPOSE) --profile app --profile analytics restart $(SERVICE)

build: $(ENV_FILE)
	$(COMPOSE) --profile app build

ps: $(ENV_FILE)
	$(COMPOSE) --profile app --profile analytics --profile loadtest ps

logs: $(ENV_FILE)
	$(COMPOSE) --profile app --profile analytics logs -f --tail=200 $(SERVICE)

smoke: $(ENV_FILE)
	$(INFRA_DIR)/scripts/smoke-test.sh

scale: $(ENV_FILE)
	@if [ -z "$(SERVICE)" ] || [ -z "$(REPLICAS)" ]; then \
		echo "Uso: make scale SERVICE=worker-outbox REPLICAS=3"; exit 1; \
	fi
	@case "$(SERVICE)" in \
		worker-*) ;; \
		*) echo "ERRO: SERVICE deve ser um worker (worker-movimentacoes ou worker-outbox)."; exit 1 ;; \
	esac
	$(COMPOSE) --profile app up -d --scale $(SERVICE)=$(REPLICAS) $(SERVICE)

reset: $(ENV_FILE)
	$(COMPOSE) --profile app --profile analytics --profile loadtest down -v --remove-orphans
	@echo "==> Containers e volumes removidos."

config: $(ENV_FILE)
	@$(COMPOSE) --profile app --profile analytics --profile loadtest config

seed: $(ENV_FILE)
	$(INFRA_DIR)/scripts/seed-load-test-data.sh

stress: $(ENV_FILE)
	$(INFRA_DIR)/scripts/run-stress-test.sh

stress-e2e: $(ENV_FILE)
	$(INFRA_DIR)/scripts/run-stress-e2e.sh

stress-clean:
	@find "$(INFRA_DIR)/jmeter/results" -mindepth 1 -maxdepth 1 ! -name '.gitkeep' -exec rm -rf {} +
	@echo "==> Resultados do JMeter removidos."

dlq-list: $(ENV_FILE)
	$(INFRA_DIR)/scripts/dlq.sh list $(if $(LIMIT),--limit $(LIMIT)) $(DLQ_ARGS)

dlq-inspect: $(ENV_FILE)
	$(INFRA_DIR)/scripts/dlq.sh inspect $(DLQ_COMMON_ARGS)

dlq-replay: $(ENV_FILE)
	$(INFRA_DIR)/scripts/dlq.sh replay $(DLQ_COMMON_ARGS) $(if $(filter 1,$(EXECUTE)),--execute)

dlq-purge: $(ENV_FILE)
	$(INFRA_DIR)/scripts/dlq.sh purge $(DLQ_COMMON_ARGS) $(if $(filter 1,$(YES)),--yes)

dbt: $(ENV_FILE)
	$(COMPOSE) --profile analytics build dbt
	$(COMPOSE) --profile analytics run --rm dbt

# ---------------------------------------------------------------------------
# Compilacao e testes .NET locais (sem Docker). O feed local-nuget/ ja contem
# o Ledger.Contracts e os pacotes externos espelhados (veja infra/README.md).
# ---------------------------------------------------------------------------
DOTNET ?= dotnet

pack:
	@cd "$(ROOT_DIR)" && $(DOTNET) pack src/Ledger.Contracts/Ledger.Contracts.csproj -c Release -o local-nuget
	@echo "==> Ledger.Contracts empacotado em $(ROOT_DIR)/local-nuget/"

restore-dotnet:
	@cd "$(ROOT_DIR)" && $(DOTNET) restore Ledger.sln

build-dotnet:
	@cd "$(ROOT_DIR)" && $(DOTNET) build Ledger.sln -c Release --no-restore

test:
	@cd "$(ROOT_DIR)" && scripts/test.sh
