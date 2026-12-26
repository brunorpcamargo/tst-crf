#!/usr/bin/env bash
# Funcoes compartilhadas pelos scripts de infra. Uso: source scripts/lib.sh

INFRA_DIR="${INFRA_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
ENV_FILE="${ENV_FILE:-$INFRA_DIR/.env}"
COMPOSE_FILE="$INFRA_DIR/compose.yaml"

require_cmd() {
  local cmd="$1"
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "ERRO: comando '$cmd' nao encontrado no PATH." >&2
    exit 1
  fi
}

ensure_env_file() {
  if [[ ! -f "$ENV_FILE" ]]; then
    echo "ERRO: $ENV_FILE nao encontrado. Rode 'make env' (ou copie infra/.env.example para infra/.env) e revise os segredos." >&2
    exit 1
  fi
}

# Le uma chave KEY=VALOR do .env sem executar o arquivo (evita code injection).
read_env_var() {
  local key="$1" default="${2:-}" line value
  line="$(grep -E "^${key}=" "$ENV_FILE" 2>/dev/null | tail -n 1 || true)"
  if [[ -z "$line" ]]; then
    printf '%s' "$default"
    return 0
  fi
  value="${line#*=}"
  if (( ${#value} >= 2 )) && [[ "${value:0:1}" == '"' && "${value: -1}" == '"' ]]; then
    value="${value:1:${#value}-2}"
  elif (( ${#value} >= 2 )) && [[ "${value:0:1}" == "'" && "${value: -1}" == "'" ]]; then
    value="${value:1:${#value}-2}"
  fi
  printf '%s' "$value"
}

compose() {
  docker compose \
    --project-directory "$INFRA_DIR" \
    --file "$COMPOSE_FILE" \
    --env-file "$ENV_FILE" \
    "$@"
}

# Valida inteiro nao negativo (ou >= min, quando informado).
validate_uint() {
  local name="$1" value="$2" min="${3:-0}"
  if ! [[ "$value" =~ ^[0-9]+$ ]] || (( value < min )); then
    echo "ERRO: $name deve ser um inteiro >= $min (recebido: '$value')." >&2
    exit 1
  fi
}
