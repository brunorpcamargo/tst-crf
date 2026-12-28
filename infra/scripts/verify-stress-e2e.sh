#!/usr/bin/env bash
# Valida uma execucao do stress-test-e2e.jmx atraves do BFF:
#  - operacoes aceitas (202) e concluidas (status Completed);
#  - extrato das 50 contas: total de lancamentos e mix de descritivos/tipos;
#  - conservacao de saldo (saldo final = inicial + creditos - debitos).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/lib.sh"

require_cmd curl
require_cmd jq
ensure_env_file

RUN_ID="${RUN_ID:-${1:-}}"
if [[ -z "$RUN_ID" ]]; then
  echo "ERRO: informe RUN_ID (variavel de ambiente ou argumento)." >&2
  exit 1
fi
if ! [[ "$RUN_ID" =~ ^[A-Za-z0-9._-]+$ ]]; then
  echo "ERRO: RUN_ID invalido: '$RUN_ID'." >&2
  exit 1
fi

if [[ -z "${BFF_BASE_URL:-}" ]]; then
  bff_port="$(read_env_var BFF_PORT 8083)"
  BFF_BASE_URL="http://127.0.0.1:${bff_port}"
fi
BFF_BASE_URL="${BFF_BASE_URL%/}"

RESULTS_DIR="${RESULTS_DIR:-$INFRA_DIR/jmeter/results/$RUN_ID}"
EXPECTED_ACCOUNTS="${E2E_EXPECTED_ACCOUNTS:-}"
EXPECTED_OPERATIONS="${E2E_EXPECTED_OPERATIONS:-}"
VERIFY_TIMEOUT_SECONDS="${E2E_VERIFY_TIMEOUT_SECONDS:-300}"
POLL_INTERVAL_SECONDS="${E2E_POLL_INTERVAL_SECONDS:-2}"
STATUS_PARALLEL="${E2E_STATUS_PARALLEL:-10}"
HTTP_RETRY_ATTEMPTS="${E2E_HTTP_RETRY_ATTEMPTS:-12}"
WEIGHT_TRANSFER="${E2E_WEIGHT_TRANSFER:-50}"
WEIGHT_CREDIT="${E2E_WEIGHT_CREDIT:-25}"
WEIGHT_DEBIT="${E2E_WEIGHT_DEBIT:-25}"

validate_uint VERIFY_TIMEOUT_SECONDS "$VERIFY_TIMEOUT_SECONDS" 1
validate_uint POLL_INTERVAL_SECONDS "$POLL_INTERVAL_SECONDS" 1
validate_uint STATUS_PARALLEL "$STATUS_PARALLEL" 1
validate_uint HTTP_RETRY_ATTEMPTS "$HTTP_RETRY_ATTEMPTS" 1

contas_file="$RESULTS_DIR/contas-$RUN_ID.csv"
ops_file="$RESULTS_DIR/operacoes-$RUN_ID.csv"
if [[ ! -f "$contas_file" ]]; then
  echo "ERRO: arquivo de contas nao encontrado: $contas_file" >&2
  exit 1
fi
if [[ ! -f "$ops_file" ]]; then
  echo "ERRO: arquivo de operacoes nao encontrado: $ops_file" >&2
  exit 1
fi

tmpdir="$(mktemp -d)"
trap 'rm -rf "$tmpdir"' EXIT

failures=0
ok() { echo "[OK] $*"; }
fail() { echo "[FALHA] $*" >&2; failures=$((failures + 1)); }

echo "==> Verificando execucao E2E via BFF: run=$RUN_ID alvo=$BFF_BASE_URL"

# ---------------------------------------------------------------------------
# 1) Validacao dos CSVs gerados pelo JMeter (contas/UUIDs e operacoes)
# ---------------------------------------------------------------------------
mapfile -t accounts < <(awk -F, 'NR > 1 && $1 != "" { print $1 }' "$contas_file")
accounts_count="${#accounts[@]}"
if (( accounts_count < 2 )); then
  echo "ERRO: menos de 2 contas encontradas em $contas_file." >&2
  exit 1
fi
if [[ -n "$EXPECTED_ACCOUNTS" && "$accounts_count" -ne "$EXPECTED_ACCOUNTS" ]]; then
  fail "quantidade de contas criadas ($accounts_count) difere do esperado ($EXPECTED_ACCOUNTS)"
fi

uuid_re='^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
for conta in "${accounts[@]}"; do
  if [[ ! "$conta" =~ $uuid_re ]]; then
    fail "contaId nao e um UUID valido: $conta"
  fi
done
account_dups="$(printf '%s\n' "${accounts[@]}" | sort | uniq -d | wc -l | tr -d ' ')"
if (( account_dups > 0 )); then
  fail "existem $account_dups contaId(s) duplicado(s) em $contas_file"
fi

ops_count="$(awk -F, 'NR > 1 && $1 != "" { c++ } END { print c + 0 }' "$ops_file")"
if (( ops_count == 0 )); then
  echo "ERRO: nenhuma operacao encontrada em $ops_file." >&2
  exit 1
fi
if [[ -n "$EXPECTED_OPERATIONS" && "$ops_count" -ne "$EXPECTED_OPERATIONS" ]]; then
  fail "quantidade de operacoes aceitas ($ops_count) difere do esperado ($EXPECTED_OPERATIONS)"
fi

read -r op_transfer op_credit op_debit expected_entries expected_credit_sum expected_debit_sum ops_bad <<<"$(awk -F, '
  NR == 1 { next }
  {
    t = tolower($2)
    if ($1 == "") { bad++; next }
    if (t == "transferencia") {
      if ($3 == "" || $4 == "" || $3 == $4 || $5 !~ /^[0-9]+$/ || ($5 + 0) <= 0) { bad++; next }
      tcount++; entries += 2
    } else if (t == "credito") {
      if ($4 == "" || $5 !~ /^[0-9]+$/ || ($5 + 0) <= 0) { bad++; next }
      ccount++; entries += 1; creditSum += ($5 + 0)
    } else if (t == "debito") {
      if ($3 == "" || $5 !~ /^[0-9]+$/ || ($5 + 0) <= 0) { bad++; next }
      dcount++; entries += 1; debitSum += ($5 + 0)
    } else { bad++ }
  }
  END { printf "%d %d %d %d %d %d %d\n", tcount + 0, ccount + 0, dcount + 0, entries + 0, creditSum + 0, debitSum + 0, bad + 0 }
' "$ops_file")"

if (( ops_bad > 0 )); then
  fail "existem $ops_bad operacao(oes) invalida(s) em $ops_file"
fi
op_dups="$(awk -F, 'NR > 1 && $1 != "" { print $1 }' "$ops_file" | sort | uniq -d | wc -l | tr -d ' ')"
if (( op_dups > 0 )); then
  fail "existem $op_dups operationId(s) duplicado(s) em $ops_file"
fi
unknown_refs="$(awk -F, '
  NR == FNR { if (FNR > 1 && $1 != "") known[$1] = 1; next }
  FNR > 1 {
    if ($3 != "" && !($3 in known)) bad++
    if ($4 != "" && !($4 in known)) bad++
  }
  END { print bad + 0 }
' "$contas_file" "$ops_file")"
if (( unknown_refs > 0 )); then
  fail "existem $unknown_refs referencia(s) a conta(s) nao criada(s) nas operacoes"
fi

if (( WEIGHT_TRANSFER > 0 && op_transfer == 0 )); then fail "nenhuma operacao de transferencia gerada"; fi
if (( WEIGHT_CREDIT > 0 && op_credit == 0 )); then fail "nenhuma operacao de credito gerada"; fi
if (( WEIGHT_DEBIT > 0 && op_debit == 0 )); then fail "nenhuma operacao de debito gerada"; fi

if (( failures > 0 )); then
  echo "ERRO: validacao basica dos CSVs falhou; verifique a execucao do JMeter." >&2
  exit 1
fi

ok "contas criadas com UUID valido: $accounts_count"
ok "operacoes aceitas: $ops_count (transferencia=$op_transfer credito=$op_credit debito=$op_debit)"
ok "lancamentos esperados no extrato: $expected_entries"

# ---------------------------------------------------------------------------
# 2) Aguarda o processamento assincrono convergir no extrato (via BFF)
# ---------------------------------------------------------------------------
accounts_list="$(printf '%s\n' "${accounts[@]}")"
deadline=$((SECONDS + VERIFY_TIMEOUT_SECONDS))
total_items=0
converged=0
while (( SECONDS < deadline )); do
  poll_ok=1
  total_items=0
  rm -f "$tmpdir"/extrato-*.json 2>/dev/null || true
  while IFS= read -r conta; do
    [[ -z "$conta" ]] && continue
    if ! resp="$(curl -sS --max-time 10 -w '\n%{http_code}' \
      -H "X-Correlation-Id: verify-${RUN_ID}" \
      "$BFF_BASE_URL/mobile/v1/extrato/${conta}")"; then
      poll_ok=0
      break
    fi
    code="${resp##*$'\n'}"
    body="${resp%$'\n'*}"
    if [[ "$code" != "200" ]]; then
      poll_ok=0
      break
    fi
    printf '%s' "$body" > "$tmpdir/extrato-${conta}.json"
    if ! count="$(printf '%s' "$body" | jq -r '(.itens // []) | length')"; then
      poll_ok=0
      break
    fi
    total_items=$((total_items + count))
  done <<<"$accounts_list"

  if (( poll_ok == 1 && total_items >= expected_entries )); then
    converged=1
    break
  fi
  sleep "$POLL_INTERVAL_SECONDS"
done

if (( converged == 0 )); then
  echo "ERRO: timeout (${VERIFY_TIMEOUT_SECONDS}s) aguardando extrato convergir: itens=$total_items esperado=$expected_entries." >&2
  exit 1
fi

jq -s '[.[] | (.itens // [])[]]' "$tmpdir"/extrato-*.json > "$tmpdir/all-items.json"

actual_entries="$(jq 'length' "$tmpdir/all-items.json")"
if [[ "$actual_entries" -ne "$expected_entries" ]]; then
  fail "total de lancamentos no extrato ($actual_entries) difere do esperado ($expected_entries)"
else
  ok "total de lancamentos no extrato: $actual_entries"
fi

count_desc() {
  jq --arg d "$1" '[.[] | select(.descritivo == $d)] | length' "$tmpdir/all-items.json"
}
actual_transfer="$(count_desc Transferencia)"
actual_recebimento="$(count_desc Recebimento)"
actual_pagamento="$(count_desc Pagamento)"
expected_transfer=$((op_transfer * 2))

if [[ "$actual_transfer" -ne "$expected_transfer" ]]; then
  fail "descritivo Transferencia: obtido=$actual_transfer esperado=$expected_transfer"
else
  ok "descritivo Transferencia: $actual_transfer"
fi
if [[ "$actual_recebimento" -ne "$op_credit" ]]; then
  fail "descritivo Recebimento: obtido=$actual_recebimento esperado=$op_credit"
else
  ok "descritivo Recebimento: $actual_recebimento"
fi
if [[ "$actual_pagamento" -ne "$op_debit" ]]; then
  fail "descritivo Pagamento: obtido=$actual_pagamento esperado=$op_debit"
else
  ok "descritivo Pagamento: $actual_pagamento"
fi

bad_mapping="$(jq '[.[] | select(
  ((.descritivo == "Pagamento") and (.tipo != "DEBITO")) or
  ((.descritivo == "Recebimento") and (.tipo != "CREDITO")) or
  ((.descritivo == "Transferencia") and (.tipo != "DEBITO") and (.tipo != "CREDITO")) or
  ((.descritivo != "Pagamento") and (.descritivo != "Recebimento") and (.descritivo != "Transferencia"))
)] | length' "$tmpdir/all-items.json")"
if (( bad_mapping > 0 )); then
  fail "existem $bad_mapping lancamento(s) com descritivo/tipo incoerente"
else
  ok "tipo/descritivo coerentes em todos os lancamentos"
fi

bad_values="$(jq '[.[] | select((.valorCentavos // 0) <= 0)] | length' "$tmpdir/all-items.json")"
if (( bad_values > 0 )); then
  fail "existem $bad_values lancamento(s) com valorCentavos <= 0"
fi

entries_accounts="$(jq '[.[].contaId] | unique | length' "$tmpdir/all-items.json")"
if [[ "$entries_accounts" -ne "$accounts_count" ]]; then
  fail "apenas $entries_accounts de $accounts_count contas possuem lancamentos no extrato"
else
  ok "todas as $accounts_count contas possuem lancamentos"
fi

# ---------------------------------------------------------------------------
# 3) Conservacao de saldo por conta e total (via BFF)
# ---------------------------------------------------------------------------
sum_initial="$(awk -F, 'NR > 1 { s += $3 } END { print s + 0 }' "$contas_file")"
expected_total_final=$((sum_initial + expected_credit_sum - expected_debit_sum))
actual_total_final=0

while IFS=, read -r conta nome saldo_inicial; do
  [[ -z "$conta" ]] && continue
  ext="$tmpdir/extrato-${conta}.json"
  credits="$(jq '[.itens[]? | select(.tipo == "CREDITO") | .valorCentavos] | add // 0' "$ext")"
  debits="$(jq '[.itens[]? | select(.tipo == "DEBITO") | .valorCentavos] | add // 0' "$ext")"
  expected_saldo=$((saldo_inicial + credits - debits))

  if ! resp="$(curl -sS --max-time 10 -w '\n%{http_code}' \
    -H "X-Correlation-Id: verify-${RUN_ID}" \
    "$BFF_BASE_URL/mobile/v1/saldo/${conta}")"; then
    fail "falha ao consultar saldo da conta $conta"
    continue
  fi
  code="${resp##*$'\n'}"
  body="${resp%$'\n'*}"
  if [[ "$code" != "200" ]]; then
    fail "consulta de saldo da conta $conta retornou HTTP $code"
    continue
  fi
  actual_saldo="$(printf '%s' "$body" | jq -r '.saldoCentavos')"
  actual_total_final=$((actual_total_final + actual_saldo))
  if [[ "$actual_saldo" -ne "$expected_saldo" ]]; then
    fail "saldo divergente na conta $conta: obtido=$actual_saldo esperado=$expected_saldo"
  fi
done < <(tail -n +2 "$contas_file")

if [[ "$actual_total_final" -ne "$expected_total_final" ]]; then
  fail "saldo total divergente: obtido=$actual_total_final esperado=$expected_total_final"
else
  ok "conservacao de saldo: total inicial=$sum_initial creditos=$expected_credit_sum debitos=$expected_debit_sum total final=$actual_total_final"
fi

# ---------------------------------------------------------------------------
# 4) Status das operacoes (GET /mobile/v1/transferencias/{operationId})
# ---------------------------------------------------------------------------
fetch_status() {
  local op="$1" attempt=0 resp code body status
  while :; do
    resp="$(curl -sS --max-time 10 -w '\n%{http_code}' \
      -H "X-Correlation-Id: verify-${RUN_ID}" \
      "${BFF_BASE_URL}/mobile/v1/transferencias/${op}" || true)"
    code="${resp##*$'\n'}"
    body="${resp%$'\n'*}"
    if [[ "$code" == "429" ]] && (( attempt < HTTP_RETRY_ATTEMPTS )); then
      attempt=$((attempt + 1))
      # O rate limit do BFF e uma janela fixa de 1s (Retry-After: 1).
      sleep 1
      continue
    fi
    break
  done
  if [[ "$code" == "200" ]]; then
    status="$(printf '%s' "$body" | jq -r '.status // "UNKNOWN"' 2>/dev/null || echo UNKNOWN)"
  elif [[ "$code" == "429" ]]; then
    status="HTTP_429_APOS_${HTTP_RETRY_ATTEMPTS}_TENTATIVAS"
  else
    status="HTTP_${code}"
  fi
  printf '%s,%s\n' "$op" "$status"
}
export -f fetch_status
export BFF_BASE_URL RUN_ID HTTP_RETRY_ATTEMPTS

status_file="$tmpdir/status.csv"
: > "$status_file"
awk -F, 'NR > 1 && $1 != "" { print $1 }' "$ops_file" \
  | xargs -r -P "$STATUS_PARALLEL" -I{} bash -c 'fetch_status "$@"' _ {} >> "$status_file"

status_lines="$(wc -l < "$status_file" | tr -d ' ')"
status_completed="$(awk -F, '$2 == "Completed" { c++ } END { print c + 0 }' "$status_file")"
if [[ "$status_lines" -ne "$ops_count" ]]; then
  fail "nao foi possivel consultar o status de todas as operacoes: consultadas=$status_lines esperadas=$ops_count"
fi
if [[ "$status_completed" -ne "$ops_count" ]]; then
  fail "operacoes nao concluidas: Completed=$status_completed de $ops_count"
  awk -F, '$2 != "Completed" { print "    " $0 }' "$status_file" | head -n 5 >&2 || true
else
  ok "operacoes Completed no BFF: $status_completed/$ops_count"
fi

# ---------------------------------------------------------------------------
# 5) Guarda de DLQ: nao deve crescer durante a execucao
# ---------------------------------------------------------------------------
if [[ -z "${E2E_DLQ_BASELINE_COUNT:-}" && -f "$RESULTS_DIR/dlq-baseline.txt" ]]; then
  E2E_DLQ_BASELINE_COUNT="$(tr -d '[:space:]' < "$RESULTS_DIR/dlq-baseline.txt")"
fi
if [[ -n "${E2E_DLQ_BASELINE_COUNT:-}" ]]; then
  validate_uint E2E_DLQ_BASELINE_COUNT "$E2E_DLQ_BASELINE_COUNT" 0
fi
if ! current_dlq="$(dlq_message_count)"; then
  fail "nao foi possivel consultar a quantidade de mensagens na DLQ"
else
  if [[ -z "${E2E_DLQ_BASELINE_COUNT:-}" ]]; then
    echo "[AVISO] baseline da DLQ ausente em $RESULTS_DIR/dlq-baseline.txt; checagem de crescimento ignorada." >&2
  elif (( current_dlq > E2E_DLQ_BASELINE_COUNT )); then
    fail "DLQ cresceu durante a execucao: baseline=$E2E_DLQ_BASELINE_COUNT atual=$current_dlq (use 'make dlq-list' / 'make dlq-inspect' para triagem)"
  else
    ok "DLQ nao cresceu durante a execucao: baseline=$E2E_DLQ_BASELINE_COUNT atual=$current_dlq"
  fi
fi

# ---------------------------------------------------------------------------
# Resumo
# ---------------------------------------------------------------------------
echo "==> Resumo da verificacao E2E (run=$RUN_ID):"
echo "    contas=$accounts_count operacoes=$ops_count"
echo "    operacoes por tipo: transferencia=$op_transfer credito=$op_credit debito=$op_debit"
echo "    extrato: total=$actual_entries Transferencia=$actual_transfer Recebimento=$actual_recebimento Pagamento=$actual_pagamento"
echo "    saldo total: inicial=$sum_initial final=$actual_total_final esperado=$expected_total_final"
echo "    status: Completed=$status_completed/$ops_count"
echo "    DLQ: baseline=${E2E_DLQ_BASELINE_COUNT:--} atual=${current_dlq:--}"

if (( failures > 0 )); then
  echo "==> Verificacao E2E falhou com $failures problema(s)." >&2
  exit 1
fi

echo "==> Verificacao E2E concluida com sucesso."
