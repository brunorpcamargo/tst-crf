#!/usr/bin/env bash
# Verifica containers saudaveis, replicas dos workers e o endpoint de saude da API.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/lib.sh"

require_cmd docker
require_cmd curl
ensure_env_file

api_port="$(read_env_var API_PORT 8080)"
expected_movimentacoes="$(read_env_var WORKER_MOVIMENTACOES_REPLICAS 1)"
expected_outbox="$(read_env_var WORKER_OUTBOX_REPLICAS 1)"

failures=0

fail() {
  echo "[FALHA] $*" >&2
  failures=$((failures + 1))
}

check_service() {
  local service="$1" expected="$2"
  local ids count=0 cid state health name

  ids="$(compose --profile app ps -a -q "$service" 2>/dev/null || true)"
  if [[ -z "$ids" ]]; then
    fail "$service: nenhum container encontrado"
    return
  fi

  for cid in $ids; do
    count=$((count + 1))
    name="$(docker inspect -f '{{.Name}}' "$cid" 2>/dev/null | sed 's#^/##' || echo "$cid")"
    state="$(docker inspect -f '{{.State.Status}}' "$cid" 2>/dev/null || echo unknown)"
    health="$(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' "$cid" 2>/dev/null || echo unknown)"

    if [[ "$state" != "running" ]]; then
      fail "$service ($name): estado '$state' (esperado running)"
    elif [[ "$health" != "healthy" && "$health" != "none" ]]; then
      fail "$service ($name): health '$health' (esperado healthy)"
    fi
  done

  if (( count < expected )); then
    fail "$service: $count container(s) encontrado(s), esperado >= $expected"
  else
    echo "[OK] $service: $count container(s) rodando/saudavel(is)"
  fi
}

echo "==> Verificando stack (perfil app)"
check_service postgres 1
check_service rabbitmq 1
check_service redis 1
check_service mongodb 1
check_service minio 1
check_service api 1
check_service worker-movimentacoes "$expected_movimentacoes"
check_service worker-outbox "$expected_outbox"

minio_init_id="$(compose --profile app ps -a -q minio-init 2>/dev/null | head -n 1 || true)"
if [[ -n "$minio_init_id" ]]; then
  minio_init_exit="$(docker inspect -f '{{.State.ExitCode}}' "$minio_init_id" 2>/dev/null || echo unknown)"
  if [[ "$minio_init_exit" == "0" ]]; then
    echo "[OK] minio-init: bucket Delta criado/verificado"
  else
    fail "minio-init: exit code '$minio_init_exit' (esperado 0)"
  fi
else
  fail "minio-init: container de inicializacao do bucket nao encontrado"
fi

echo "==> Verificando GET http://127.0.0.1:${api_port}/health"
if curl -fsS --max-time 5 "http://127.0.0.1:${api_port}/health" >/dev/null; then
  echo "[OK] API /health respondeu 2xx"
else
  fail "API /health nao respondeu com sucesso em http://127.0.0.1:${api_port}/health"
fi

if (( failures > 0 )); then
  echo "==> Smoke test falhou com $failures problema(s)." >&2
  exit 1
fi

echo "==> Smoke test concluido com sucesso."
