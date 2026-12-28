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

# URL base da API de gerenciamento do RabbitMQ (sobrescreva com RABBITMQ_MANAGEMENT_URL).
rabbitmq_mgmt_base_url() {
  if [[ -n "${RABBITMQ_MANAGEMENT_URL:-}" ]]; then
    printf '%s' "${RABBITMQ_MANAGEMENT_URL%/}"
    return 0
  fi
  local port
  port="$(read_env_var RABBITMQ_MANAGEMENT_PORT 15672)"
  printf 'http://127.0.0.1:%s' "$port"
}

rabbitmq_vhost_encoded() {
  local vhost
  vhost="$(read_env_var RABBITMQ_VHOST /)"
  jq -rn --arg v "$vhost" '$v | @uri'
}

# Quantidade atual de mensagens na DLQ de movimentacoes (0 se a fila ainda nao existir).
# Prefere o rabbitmqctl (contagem ao vivo) quando o RabbitMQ e o do compose local;
# a API de gerenciamento pode atrasar alguns segundos para refletir publishes.
dlq_message_count() {
  local user pass vhost url resp code body ctl
  vhost="$(read_env_var RABBITMQ_VHOST /)"
  if [[ -z "${RABBITMQ_MANAGEMENT_URL:-}" ]] && command -v docker >/dev/null 2>&1; then
    if ctl="$(compose exec -T rabbitmq rabbitmqctl -p "$vhost" list_queues -q --no-table-headers name messages 2>/dev/null)"; then
      printf '%s\n' "$ctl" | awk '$1 == "ledger.movimentacoes.dlq" { print $2; found = 1 } END { if (!found) print 0 }'
      return 0
    fi
  fi
  user="$(read_env_var RABBITMQ_USER ledger)"
  pass="$(read_env_var RABBITMQ_PASSWORD "")"
  vhost="$(rabbitmq_vhost_encoded)"
  url="$(rabbitmq_mgmt_base_url)/api/queues/${vhost}/ledger.movimentacoes.dlq"
  resp="$(curl -sS --max-time 10 -u "${user}:${pass}" -w '\n%{http_code}' "$url")" || return 1
  code="${resp##*$'\n'}"
  body="${resp%$'\n'*}"
  case "$code" in
    200)
      printf '%s' "$body" | jq -r '.messages // 0'
      ;;
    404)
      printf '0'
      ;;
    *)
      echo "ERRO: RabbitMQ management API retornou HTTP $code ao consultar a DLQ." >&2
      return 1
      ;;
  esac
}

# Valida inteiro nao negativo (ou >= min, quando informado).
validate_uint() {
  local name="$1" value="$2" min="${3:-0}"
  if ! [[ "$value" =~ ^[0-9]+$ ]] || (( value < min )); then
    echo "ERRO: $name deve ser um inteiro >= $min (recebido: '$value')." >&2
    exit 1
  fi
}
