#!/usr/bin/env bash
# Gera a massa de contas (CSV) consumida pelo plano JMeter e, opcionalmente,
# cria as contas via API quando SEED_ACCOUNTS_PATH estiver definido.
#
# Contrato atual da API (Vertical Slice):
#   POST /api/v1/clientes       {"id","nome","saldoInicialCentavos"}
#   POST /api/v1/movimentacoes  {"contaOrigemId","contaDestinoId","valorCentavos"}
#                                (+ header X-Idempotency-Key) -> 202
#
# O CSV gerado (jmeter/data/contas.csv) tem colunas:
#   contaOrigemId,contaDestinoId,valorCentavos
# As transferencias formam um ciclo A->B->C->...->A, mantendo os saldos
# aproximadamente constantes ao longo do teste.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/lib.sh"

ensure_env_file

seed_count="${SEED_COUNT:-10}"
validate_uint SEED_COUNT "$seed_count" 2

saldo_inicial="${SEED_SALDO_INICIAL_CENTAVOS:-10000000}" # R$ 100.000,00 em centavos
validate_uint SEED_SALDO_INICIAL_CENTAVOS "$saldo_inicial" 1

api_port="$(read_env_var API_PORT 8080)"
api_base="${SEED_API_BASE_URL:-http://127.0.0.1:${api_port}}"
accounts_path="${SEED_ACCOUNTS_PATH:-/api/v1/clientes}"

data_file="$INFRA_DIR/jmeter/data/contas.csv"
tmp_file="$(mktemp)"
trap 'rm -f "$tmp_file"' EXIT

new_uuid() {
  if [[ -r /proc/sys/kernel/random/uuid ]]; then
    cat /proc/sys/kernel/random/uuid
  elif command -v uuidgen >/dev/null 2>&1; then
    uuidgen | tr '[:upper:]' '[:lower:]'
  else
    echo "ERRO: nao foi possivel gerar UUID (sem /proc/sys/kernel/random/uuid e sem uuidgen)." >&2
    exit 1
  fi
}

# Gera um valor em centavos deterministico e positivo (entre 100 e 100099).
valor_centavos() {
  local i="$1"
  printf '%d' $(( (i * 7331) % 100000 + 100 ))
}

printf 'contaOrigemId,contaDestinoId,valorCentavos\n' > "$tmp_file"

# 1) Gera os IDs das contas e (opcionalmente) cria cada uma via API.
declare -a conta_ids
seed_failures=0
for i in $(seq 1 "$seed_count"); do
  conta_id="$(new_uuid)"
  conta_ids+=("$conta_id")

  if [[ -n "${SEED_ACCOUNTS_BODY_TEMPLATE:-}" || -n "${SEED_CREATE_ACCOUNTS:-}" ]]; then
    body="${SEED_ACCOUNTS_BODY_TEMPLATE:-{\"id\":\"{{id}}\",\"nome\":\"{{name}}\",\"saldoInicialCentavos\":{{saldo}}}}"
    body="${body//\{\{id\}\}/$conta_id}"
    body="${body//\{\{name\}\}/load-test-$i}"
    body="${body//\{\{saldo\}\}/$saldo_inicial}"
    if ! curl -fsS --max-time 10 -o /dev/null -X POST "${api_base%/}${accounts_path}" \
      -H 'Content-Type: application/json' -d "$body"; then
      echo "AVISO: falha ao criar conta $conta_id via POST ${api_base%/}${accounts_path}" >&2
      seed_failures=$((seed_failures + 1))
    fi
  fi
done

# 2) Escreve as transferencias como um ciclo fechado A->B->...->A.
for i in $(seq 1 "$seed_count"); do
  origem="${conta_ids[$((i - 1))]}"
  destino="${conta_ids[$((i % seed_count))]}"
  valor="$(valor_centavos "$i")"
  printf '%s,%s,%s\n' "$origem" "$destino" "$valor" >> "$tmp_file"
done

mv "$tmp_file" "$data_file"
trap - EXIT

echo "==> CSV gerado: $data_file ($seed_count contas, $seed_count transferencias em ciclo)"
if [[ -z "${SEED_CREATE_ACCOUNTS:-}" && -z "${SEED_ACCOUNTS_BODY_TEMPLATE:-}" ]]; then
  echo "AVISO: SEED_CREATE_ACCOUNTS nao definido. Apenas o CSV foi gerado; garanta que as contas existam na API ou ajuste o arquivo antes do teste." >&2
elif (( seed_failures > 0 )); then
  echo "==> Seed concluido com $seed_failures falha(s) ao chamar a API." >&2
  exit 1
else
  echo "==> Contas criadas via API: POST ${api_base%/}${accounts_path}"
fi
