#!/usr/bin/env bash
# Gera a massa de contas (CSV) consumida pelo plano JMeter e, opcionalmente,
# cria as contas via API quando SEED_ACCOUNTS_PATH estiver definido.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/lib.sh"

ensure_env_file

seed_count="${SEED_COUNT:-10}"
validate_uint SEED_COUNT "$seed_count" 1

api_port="$(read_env_var API_PORT 8080)"
api_base="${SEED_API_BASE_URL:-http://127.0.0.1:${api_port}}"
accounts_path="${SEED_ACCOUNTS_PATH:-}"
body_template="${SEED_ACCOUNTS_BODY_TEMPLATE:-}"
if [[ -z "$body_template" ]]; then
  body_template='{"id":"{{id}}","nome":"{{name}}"}'
fi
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

printf 'contaId,tipo,valor\n' > "$tmp_file"

seed_failures=0
for i in $(seq 1 "$seed_count"); do
  conta_id="$(new_uuid)"
  if (( i % 2 == 0 )); then tipo="DEBITO"; else tipo="CREDITO"; fi
  valor="$(printf '%d.%02d' $(( (i % 90) + 1 )) $(( (i * 7) % 100 )))"
  printf '%s,%s,%s\n' "$conta_id" "$tipo" "$valor" >> "$tmp_file"

  if [[ -n "$accounts_path" ]]; then
    body="${body_template//\{\{id\}\}/$conta_id}"
    body="${body//\{\{name\}\}/load-test-$i}"
    if ! curl -fsS --max-time 10 -o /dev/null -X POST "${api_base%/}${accounts_path}" \
      -H 'Content-Type: application/json' -d "$body"; then
      echo "AVISO: falha ao criar conta $conta_id via POST ${api_base%/}${accounts_path}" >&2
      seed_failures=$((seed_failures + 1))
    fi
  fi
done

mv "$tmp_file" "$data_file"
trap - EXIT

echo "==> CSV gerado: $data_file ($seed_count contas)"
if [[ -z "$accounts_path" ]]; then
  echo "AVISO: SEED_ACCOUNTS_PATH nao definido. Apenas o CSV foi gerado; garanta que as contas existam na API ou ajuste o arquivo antes do teste." >&2
elif (( seed_failures > 0 )); then
  echo "==> Seed concluido com $seed_failures falha(s) ao chamar a API." >&2
  exit 1
else
  echo "==> Contas criadas via API: POST ${api_base%/}${accounts_path}"
fi
