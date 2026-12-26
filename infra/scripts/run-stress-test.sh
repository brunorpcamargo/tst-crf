#!/usr/bin/env bash
# Executa o teste de stress JMeter contra a API no ambiente local.
# Toda a configuracao pode ser sobrescrita por variaveis de ambiente (ou via make).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/lib.sh"

require_cmd docker
ensure_env_file

# Parametros do teste
THREADS="${THREADS:-50}"
RAMPUP="${RAMPUP:-15}"
DURATION="${DURATION:-120}"
THINK_TIME="${THINK_TIME:-200}"
THINK_TIME_JITTER="${THINK_TIME_JITTER:-50}"
TARGET_RPS="${TARGET_RPS:-100}"
MOVEMENT_PERCENT="${MOVEMENT_PERCENT:-70}"
MAX_LATENCY_MS="${MAX_LATENCY_MS:-2000}"
CONNECT_TIMEOUT_MS="${CONNECT_TIMEOUT_MS:-2000}"
RESPONSE_TIMEOUT_MS="${RESPONSE_TIMEOUT_MS:-5000}"
FAIL_ON_ERROR="${FAIL_ON_ERROR:-0}"

# Alvo visto de dentro da rede Docker do compose (nao usar localhost).
JMETER_HOST="${JMETER_HOST:-api}"
JMETER_PORT="${JMETER_PORT:-8080}"
JMETER_SCHEME="${JMETER_SCHEME:-http}"

# Contrato da API (ajuste conforme o contrato real; pode vir do ambiente).
MOVEMENT_PATH="${MOVEMENT_PATH:-/api/v1/movimentacoes}"
BALANCE_PATH_PREFIX="${BALANCE_PATH_PREFIX:-/api/v1/clientes}"
BALANCE_PATH_SUFFIX="${BALANCE_PATH_SUFFIX:-/saldo}"

validate_uint THREADS "$THREADS" 1
validate_uint RAMPUP "$RAMPUP" 0
validate_uint DURATION "$DURATION" 1
validate_uint THINK_TIME "$THINK_TIME" 0
validate_uint THINK_TIME_JITTER "$THINK_TIME_JITTER" 0
validate_uint TARGET_RPS "$TARGET_RPS" 1
validate_uint MOVEMENT_PERCENT "$MOVEMENT_PERCENT" 1
validate_uint MAX_LATENCY_MS "$MAX_LATENCY_MS" 1
validate_uint CONNECT_TIMEOUT_MS "$CONNECT_TIMEOUT_MS" 1
validate_uint RESPONSE_TIMEOUT_MS "$RESPONSE_TIMEOUT_MS" 1
if (( MOVEMENT_PERCENT >= 100 )); then
  echo "ERRO: MOVEMENT_PERCENT deve estar entre 1 e 99 (consultas de saldo precisam de ao menos 1%)." >&2
  exit 1
fi
BALANCE_PERCENT=$((100 - MOVEMENT_PERCENT))
THROUGHPUT_RPM=$((TARGET_RPS * 60))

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

DATA_FILE="$INFRA_DIR/jmeter/data/contas.csv"
if [[ ! -f "$DATA_FILE" ]]; then
  cp "$INFRA_DIR/jmeter/data/contas.csv.example" "$DATA_FILE"
  echo "AVISO: $DATA_FILE criado a partir do exemplo. Ajuste as contas ou rode 'make seed' antes do teste." >&2
fi

ensure_api_healthy() {
  local cid status attempt
  echo "==> Subindo stack (perfil app) e aguardando API saudavel..."
  compose --profile app up -d --build

  for attempt in $(seq 1 90); do
    cid="$(compose --profile app ps -q api 2>/dev/null | head -n 1 || true)"
    if [[ -n "$cid" ]]; then
      status="$(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$cid" 2>/dev/null || echo unknown)"
      case "$status" in
        healthy)
          echo "==> API saudavel (container $cid)."
          return 0
          ;;
        unhealthy|exited|dead)
          echo "ERRO: API em estado '$status'. Ultimos logs:" >&2
          compose --profile app logs --tail=80 api >&2 || true
          exit 1
          ;;
      esac
    fi
    sleep 2
  done

  echo "ERRO: timeout (180s) aguardando a API ficar healthy. Ultimos logs:" >&2
  compose --profile app logs --tail=80 api >&2 || true
  exit 1
}

ensure_api_healthy

export RUN_ID
echo "==> Executando JMeter: threads=$THREADS rampup=${RAMPUP}s duracao=${DURATION}s alvo=${TARGET_RPS} req/s"
set +e
compose --profile app --profile loadtest run --rm --no-deps jmeter \
  -n \
  -t /tests/stress-test.jmx \
  -q /tests/user.properties \
  -l /results/result.jtl \
  -j /results/jmeter.log \
  -e -o /results/report \
  -Jscheme="$JMETER_SCHEME" \
  -Jhost="$JMETER_HOST" \
  -Jport="$JMETER_PORT" \
  -Jthreads="$THREADS" \
  -Jrampup="$RAMPUP" \
  -Jduration="$DURATION" \
  -JthinkTime="$THINK_TIME" \
  -JthinkTimeJitter="$THINK_TIME_JITTER" \
  -Jthroughput="$THROUGHPUT_RPM" \
  -JmovementPercent="$MOVEMENT_PERCENT" \
  -JbalancePercent="$BALANCE_PERCENT" \
  -JmovementPath="$MOVEMENT_PATH" \
  -JbalancePathPrefix="$BALANCE_PATH_PREFIX" \
  -JbalancePathSuffix="$BALANCE_PATH_SUFFIX" \
  -JmaxLatencyMs="$MAX_LATENCY_MS" \
  -JconnectTimeout="$CONNECT_TIMEOUT_MS" \
  -JresponseTimeout="$RESPONSE_TIMEOUT_MS"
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

echo "==> Execucao concluida: run=$RUN_ID amostras=$total falhas=$failed"
echo "    Resultado (JTL):     $RESULTS_DIR/result.jtl"
echo "    Log do JMeter:       $RESULTS_DIR/jmeter.log"
if [[ -f "$RESULTS_DIR/report/index.html" ]]; then
  echo "    Relatorio HTML:      $RESULTS_DIR/report/index.html"
else
  echo "AVISO: relatorio HTML nao encontrado em $RESULTS_DIR/report/index.html" >&2
fi

if (( failed > 0 )); then
  echo "AVISO: $failed amostra(s) falharam (veja o relatorio / jmeter.log)." >&2
  if [[ "$FAIL_ON_ERROR" == "1" ]]; then
    exit 1
  fi
fi
