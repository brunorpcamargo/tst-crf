#!/usr/bin/env bash
# Executa o teste E2E/stress via BFF: gera 50 contas com UUID v4 e 2000
# operacoes (transferencia/credito/debito randomicas) em runtime no JMeter.
# Ao final, valida os resultados atraves do proprio BFF (extrato, saldo e status).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/lib.sh"

require_cmd docker
require_cmd curl
require_cmd jq
ensure_env_file

# Parametros do teste (sobrescreva por variavel de ambiente ou make).
ACCOUNTS="${E2E_ACCOUNTS:-50}"
OPERATIONS="${E2E_OPERATIONS:-2000}"
THREADS="${E2E_THREADS:-10}"
RAMPUP="${E2E_RAMPUP:-1}"
THINK_TIME="${E2E_THINK_TIME:-50}"
THINK_TIME_JITTER="${E2E_THINK_TIME_JITTER:-20}"
INITIAL_BALANCE_CENTS="${E2E_INITIAL_BALANCE_CENTS:-100000000}"
MIN_AMOUNT_CENTS="${E2E_MIN_AMOUNT_CENTS:-100}"
MAX_AMOUNT_CENTS="${E2E_MAX_AMOUNT_CENTS:-5000}"
WEIGHT_TRANSFER="${E2E_WEIGHT_TRANSFER:-50}"
WEIGHT_CREDIT="${E2E_WEIGHT_CREDIT:-25}"
WEIGHT_DEBIT="${E2E_WEIGHT_DEBIT:-25}"
CONNECT_TIMEOUT_MS="${E2E_CONNECT_TIMEOUT_MS:-5000}"
RESPONSE_TIMEOUT_MS="${E2E_RESPONSE_TIMEOUT_MS:-15000}"
MAX_LATENCY_MS="${E2E_MAX_LATENCY_MS:-10000}"
VERIFY_TIMEOUT_SECONDS="${E2E_VERIFY_TIMEOUT_SECONDS:-300}"
SKIP_VERIFY="${E2E_SKIP_VERIFY:-0}"

# Alvo dentro da rede Docker do compose (nao usar localhost).
JMETER_HOST="${JMETER_HOST:-bff}"
JMETER_PORT="${JMETER_PORT:-8080}"
JMETER_SCHEME="${JMETER_SCHEME:-http}"

validate_uint ACCOUNTS "$ACCOUNTS" 2
validate_uint OPERATIONS "$OPERATIONS" 1
validate_uint THREADS "$THREADS" 1
validate_uint RAMPUP "$RAMPUP" 0
validate_uint THINK_TIME "$THINK_TIME" 0
validate_uint THINK_TIME_JITTER "$THINK_TIME_JITTER" 0
validate_uint INITIAL_BALANCE_CENTS "$INITIAL_BALANCE_CENTS" 1
validate_uint MIN_AMOUNT_CENTS "$MIN_AMOUNT_CENTS" 1
validate_uint MAX_AMOUNT_CENTS "$MAX_AMOUNT_CENTS" "$MIN_AMOUNT_CENTS"
validate_uint WEIGHT_TRANSFER "$WEIGHT_TRANSFER" 0
validate_uint WEIGHT_CREDIT "$WEIGHT_CREDIT" 0
validate_uint WEIGHT_DEBIT "$WEIGHT_DEBIT" 0
validate_uint CONNECT_TIMEOUT_MS "$CONNECT_TIMEOUT_MS" 1
validate_uint RESPONSE_TIMEOUT_MS "$RESPONSE_TIMEOUT_MS" 1
validate_uint MAX_LATENCY_MS "$MAX_LATENCY_MS" 1
validate_uint VERIFY_TIMEOUT_SECONDS "$VERIFY_TIMEOUT_SECONDS" 1

if (( WEIGHT_TRANSFER + WEIGHT_CREDIT + WEIGHT_DEBIT <= 0 )); then
  echo "ERRO: a soma dos pesos (WEIGHT_TRANSFER + WEIGHT_CREDIT + WEIGHT_DEBIT) deve ser > 0." >&2
  exit 1
fi

if (( OPERATIONS % THREADS != 0 )); then
  echo "ERRO: E2E_OPERATIONS ($OPERATIONS) deve ser divisivel por E2E_THREADS ($THREADS) para totalizar exatamente $OPERATIONS operacoes." >&2
  exit 1
fi
LOOPS=$((OPERATIONS / THREADS))

RUN_ID="${RUN_ID:-$(date +%Y%m%d-%H%M%S)}"
if ! [[ "$RUN_ID" =~ ^[A-Za-z0-9._-]+$ ]]; then
  echo "ERRO: RUN_ID deve conter apenas letras, numeros, ponto, hifen ou underscore." >&2
  exit 1
fi

RESULTS_DIR="$INFRA_DIR/jmeter/results/$RUN_ID"
if [[ -e "$RESULTS_DIR/report" || -e "$RESULTS_DIR/result.jtl" ]]; then
  echo "ERRO: ja existem resultados em $RESULTS_DIR. Use outro RUN_ID." >&2
  exit 1
fi
mkdir -p "$RESULTS_DIR"

bff_port="$(read_env_var BFF_PORT 8083)"
BFF_BASE_URL="${BFF_BASE_URL:-http://127.0.0.1:${bff_port}}"

wait_healthy() {
  local service="$1" attempt cid status
  for attempt in $(seq 1 120); do
    cid="$(compose --profile app ps -q "$service" 2>/dev/null | head -n 1 || true)"
    if [[ -n "$cid" ]]; then
      status="$(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$cid" 2>/dev/null || echo unknown)"
      case "$status" in
        healthy)
          return 0
          ;;
        unhealthy|exited|dead)
          echo "ERRO: $service em estado '$status'. Ultimos logs:" >&2
          compose --profile app logs --tail=80 "$service" >&2 || true
          exit 1
          ;;
      esac
    fi
    sleep 2
  done

  echo "ERRO: timeout (240s) aguardando $service ficar healthy. Ultimos logs:" >&2
  compose --profile app logs --tail=80 "$service" >&2 || true
  exit 1
}

echo "==> Subindo stack (perfil app) e aguardando BFF/workers saudaveis..."
compose --profile app up -d --build
wait_healthy bff
wait_healthy worker-movimentacoes
wait_healthy worker-outbox
echo "==> Stack saudavel."

if ! dlq_baseline="$(dlq_message_count)"; then
  echo "ERRO: nao foi possivel consultar a DLQ antes do teste (verifique o RabbitMQ management)." >&2
  exit 1
fi
printf '%s\n' "$dlq_baseline" > "$RESULTS_DIR/dlq-baseline.txt"
echo "==> Baseline da DLQ: $dlq_baseline mensagem(ns)."

export RUN_ID
echo "==> Executando JMeter E2E: contas=$ACCOUNTS operacoes=$OPERATIONS threads=$THREADS loops/thread=$LOOPS alvo=${JMETER_SCHEME}://${JMETER_HOST}:${JMETER_PORT}"
set +e
compose --profile app --profile loadtest run --rm --no-deps jmeter \
  -n \
  -t /tests/stress-test-e2e.jmx \
  -q /tests/user.properties \
  -Jjmeter.reportgenerator.temp_dir=/tmp/jmeter-report \
  -l /results/result.jtl \
  -j /results/jmeter.log \
  -e -o /results/report \
  -Jscheme="$JMETER_SCHEME" \
  -Jhost="$JMETER_HOST" \
  -Jport="$JMETER_PORT" \
  -JrunId="$RUN_ID" \
  -JresultsDir=/results \
  -Jaccounts="$ACCOUNTS" \
  -Joperations="$OPERATIONS" \
  -Jthreads="$THREADS" \
  -Jloops="$LOOPS" \
  -Jrampup="$RAMPUP" \
  -JthinkTime="$THINK_TIME" \
  -JthinkTimeJitter="$THINK_TIME_JITTER" \
  -JinitialBalanceCents="$INITIAL_BALANCE_CENTS" \
  -JminAmountCents="$MIN_AMOUNT_CENTS" \
  -JmaxAmountCents="$MAX_AMOUNT_CENTS" \
  -JweightTransfer="$WEIGHT_TRANSFER" \
  -JweightCredit="$WEIGHT_CREDIT" \
  -JweightDebit="$WEIGHT_DEBIT" \
  -JconnectTimeout="$CONNECT_TIMEOUT_MS" \
  -JresponseTimeout="$RESPONSE_TIMEOUT_MS" \
  -JmaxLatencyMs="$MAX_LATENCY_MS"
jmeter_exit=$?
set -e

if (( jmeter_exit != 0 )); then
  echo "ERRO: JMeter finalizou com codigo $jmeter_exit. Veja $RESULTS_DIR/jmeter.log" >&2
  exit "$jmeter_exit"
fi

total=0
failed=0
if [[ -f "$RESULTS_DIR/result.jtl" ]]; then
  read -r total failed <<<"$(awk -F, '
    NR == 1 {
      for (i = 1; i <= NF; i++) { if ($i == "success") s = i }
      next
    }
    s && NF >= s { total++; if ($s == "false") failed++ }
    END { printf "%d %d\n", total + 0, failed + 0 }
  ' "$RESULTS_DIR/result.jtl")"
fi

echo "==> JMeter concluido: run=$RUN_ID amostras=$total falhas=$failed"
echo "    Resultado (JTL): $RESULTS_DIR/result.jtl"
echo "    Log do JMeter:   $RESULTS_DIR/jmeter.log"
if [[ -f "$RESULTS_DIR/report/index.html" ]]; then
  echo "    Relatorio HTML:  $RESULTS_DIR/report/index.html"
fi

if (( failed > 0 )); then
  echo "ERRO: $failed amostra(s) falharam no JMeter (veja o relatorio / jmeter.log)." >&2
  exit 1
fi

if [[ "$SKIP_VERIFY" == "1" ]]; then
  echo "AVISO: verificacao via BFF ignorada (E2E_SKIP_VERIFY=1)." >&2
  exit 0
fi

RUN_ID="$RUN_ID" \
RESULTS_DIR="$RESULTS_DIR" \
BFF_BASE_URL="$BFF_BASE_URL" \
E2E_EXPECTED_ACCOUNTS="$ACCOUNTS" \
E2E_EXPECTED_OPERATIONS="$OPERATIONS" \
E2E_VERIFY_TIMEOUT_SECONDS="$VERIFY_TIMEOUT_SECONDS" \
E2E_WEIGHT_TRANSFER="$WEIGHT_TRANSFER" \
E2E_WEIGHT_CREDIT="$WEIGHT_CREDIT" \
E2E_WEIGHT_DEBIT="$WEIGHT_DEBIT" \
  "$SCRIPT_DIR/verify-stress-e2e.sh"
