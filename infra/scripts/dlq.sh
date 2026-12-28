#!/usr/bin/env bash
# Inspeciona, reprocessa (replay) e limpa a DLQ de movimentacoes no RabbitMQ.
#
# Operacoes de leitura (list/inspect) e o modo dry-run (padrao de replay/purge)
# nao alteram a fila. Mutacoes exigem --execute (replay) ou --yes (purge).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/lib.sh"

require_cmd python3
require_cmd jq
require_cmd curl
ensure_env_file

export DLQ_MGMT_URL
DLQ_MGMT_URL="$(rabbitmq_mgmt_base_url)"
export RABBITMQ_VHOST
RABBITMQ_VHOST="$(read_env_var RABBITMQ_VHOST /)"
export RABBITMQ_USER
RABBITMQ_USER="$(read_env_var RABBITMQ_USER ledger)"
export RABBITMQ_PASSWORD
RABBITMQ_PASSWORD="$(read_env_var RABBITMQ_PASSWORD "")"
export POSTGRES_USER
POSTGRES_USER="$(read_env_var POSTGRES_USER ledger)"
export POSTGRES_DB
POSTGRES_DB="$(read_env_var POSTGRES_DB ledger)"
export DLQ_COMPOSE_DIR="$INFRA_DIR"
export DLQ_COMPOSE_FILE="$COMPOSE_FILE"
export DLQ_ENV_FILE="$ENV_FILE"
export DLQ_RESCUE_DIR="${DLQ_RESCUE_DIR:-$INFRA_DIR/jmeter/results}"
export DLQ_LIMIT="${DLQ_LIMIT:-1000}"
if [[ -z "${RABBITMQ_MANAGEMENT_URL:-}" ]]; then
  export DLQ_USE_BROKER_CTL=1
else
  export DLQ_USE_BROKER_CTL=0
fi

exec python3 - "$@" <<'PY'
import argparse
import base64
import hashlib
import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone

QUEUE = "ledger.movimentacoes.dlq"
EXCHANGE = "ledger.movimentacoes"
ROUTING_KEY = "transferencia.solicitada"
DLX = "ledger.movimentacoes.dlx"
DLQ_ROUTING_KEY = "dead"

UUID_RE = re.compile(
    r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"
)
HEX64_RE = re.compile(r"^[0-9a-fA-F]{64}$")

MGMT_URL = os.environ["DLQ_MGMT_URL"].rstrip("/")
VHOST = urllib.parse.quote(os.environ.get("RABBITMQ_VHOST", "/"), safe="")
AUTH = base64.b64encode(
    f"{os.environ.get('RABBITMQ_USER', '')}:{os.environ.get('RABBITMQ_PASSWORD', '')}".encode("utf-8")
).decode("ascii")
DEFAULT_LIMIT = 1000
try:
    DEFAULT_LIMIT = max(1, int(os.environ.get("DLQ_LIMIT", "1000")))
except ValueError:
    pass


def now_iso():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def positive_int(value):
    try:
        number = int(value)
    except ValueError as exc:
        raise argparse.ArgumentTypeError("deve ser um inteiro >= 1") from exc
    if number < 1:
        raise argparse.ArgumentTypeError("deve ser um inteiro >= 1")
    return number


def api_call(method, path, payload=None, timeout=30, allow_404=False):
    data = None if payload is None else json.dumps(payload).encode("utf-8")
    request = urllib.request.Request(MGMT_URL + path, data=data, method=method)
    request.add_header("Authorization", "Basic " + AUTH)
    if data is not None:
        request.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read().decode("utf-8")
    except urllib.error.HTTPError as exc:
        body = exc.read().decode("utf-8", errors="replace")
        if allow_404 and exc.code == 404:
            return None
        raise RuntimeError(
            f"RabbitMQ management API {method} {path} retornou HTTP {exc.code}: {body[:500]}"
        ) from exc
    except urllib.error.URLError as exc:
        raise RuntimeError(f"Falha ao acessar RabbitMQ management API em {MGMT_URL}: {exc.reason}") from exc
    if not raw.strip():
        return None
    try:
        return json.loads(raw)
    except json.JSONDecodeError as exc:
        raise RuntimeError(f"Resposta invalida do RabbitMQ management API: {raw[:200]}") from exc


def broker_queue_depth():
    if os.environ.get("DLQ_USE_BROKER_CTL") != "1":
        return None
    command = [
        "docker",
        "compose",
        "--project-directory",
        os.environ["DLQ_COMPOSE_DIR"],
        "--file",
        os.environ["DLQ_COMPOSE_FILE"],
        "--env-file",
        os.environ["DLQ_ENV_FILE"],
        "exec",
        "-T",
        "rabbitmq",
        "rabbitmqctl",
        "-p",
        os.environ.get("RABBITMQ_VHOST", "/"),
        "list_queues",
        "-q",
        "--no-table-headers",
        "name",
        "messages",
    ]
    try:
        proc = subprocess.run(command, capture_output=True, text=True, timeout=15, check=False)
    except Exception:
        return None
    if proc.returncode != 0:
        return None
    for line in proc.stdout.splitlines():
        parts = line.split()
        if len(parts) >= 2 and parts[0] == QUEUE:
            try:
                return int(parts[1])
            except ValueError:
                return None
    return 0


def queue_depth():
    live = broker_queue_depth()
    if live is not None:
        return live
    info = api_call("GET", f"/api/queues/{VHOST}/{QUEUE}", allow_404=True) or {}
    try:
        return int(info.get("messages") or 0)
    except (TypeError, ValueError):
        return 0


def get_messages(ackmode, count):
    if count <= 0:
        return []
    result = api_call(
        "POST",
        f"/api/queues/{VHOST}/{QUEUE}/get",
        {"count": count, "ackmode": ackmode, "encoding": "auto"},
    )
    return result or []


def publish(exchange, routing_key, payload_text, payload_encoding, properties):
    body = {
        "properties": properties or {},
        "routing_key": routing_key,
        "payload": payload_text,
        "payload_encoding": payload_encoding or "string",
    }
    response = api_call(
        "POST",
        f"/api/exchanges/{VHOST}/{urllib.parse.quote(exchange, safe='')}/publish",
        body,
    )
    if not isinstance(response, dict) or not response.get("routed"):
        raise RuntimeError(f"Publicacao na exchange {exchange} nao foi roteada (resposta={response!r})")


def header_str(headers, key):
    value = headers.get(key)
    if value is None:
        return None
    if isinstance(value, list):
        return ",".join(str(item) for item in value)
    if isinstance(value, dict):
        return json.dumps(value, ensure_ascii=False, separators=(",", ":"))
    return str(value)


def extract_death(headers):
    deaths = headers.get("x-death")
    if isinstance(deaths, list) and deaths and isinstance(deaths[0], dict):
        first = deaths[0]
        return {
            "reason": first.get("reason"),
            "queue": first.get("queue"),
            "exchange": first.get("exchange"),
            "count": first.get("count"),
            "time": first.get("time"),
        }
    return None


def payload_text(raw):
    payload = raw.get("payload")
    encoding = raw.get("payload_encoding") or "string"
    if payload is None:
        return "", encoding
    if encoding == "base64":
        try:
            return base64.b64decode(payload).decode("utf-8", errors="replace"), encoding
        except Exception:
            return "", encoding
    return str(payload), encoding


def parse_payload(raw):
    text, _ = payload_text(raw)
    try:
        obj = json.loads(text)
    except Exception as exc:
        return None, f"JSON invalido: {exc}"
    if not isinstance(obj, dict):
        return None, "payload JSON nao e um objeto"
    return obj, None


def is_uuid(value):
    return isinstance(value, str) and bool(UUID_RE.match(value.strip()))


def normalize_id(value):
    return value.strip().lower() if isinstance(value, str) else ""


def validate_payload(obj):
    if obj is None:
        return False, ["payload invalido"]
    errors = []
    op_id = obj.get("OperationId")
    if not is_uuid(op_id):
        errors.append("OperationId ausente/invalido")
    idem = obj.get("IdempotencyKey")
    if not isinstance(idem, str) or not idem.strip() or len(idem) > 200:
        errors.append("IdempotencyKey ausente/invalida")
    payload_hash = obj.get("PayloadHash")
    if not isinstance(payload_hash, str) or not HEX64_RE.match(payload_hash):
        errors.append("PayloadHash ausente/invalido")
    tipo = obj.get("Tipo")
    if tipo not in ("Transferencia", "Credito", "Debito"):
        errors.append("Tipo invalido (esperado Transferencia/Credito/Debito)")
    valor = obj.get("ValorCentavos")
    if not isinstance(valor, int) or isinstance(valor, bool) or valor <= 0:
        errors.append("ValorCentavos invalido")
    corr = obj.get("CorrelationId")
    if not isinstance(corr, str) or not corr.strip():
        errors.append("CorrelationId ausente")
    origem = obj.get("ContaOrigemId")
    destino = obj.get("ContaDestinoId")
    if tipo in ("Transferencia", "Debito") and not is_uuid(origem):
        errors.append("ContaOrigemId ausente/invalido")
    if tipo in ("Transferencia", "Credito") and not is_uuid(destino):
        errors.append("ContaDestinoId ausente/invalido")
    if tipo == "Transferencia" and is_uuid(origem) and is_uuid(destino) and normalize_id(origem) == normalize_id(destino):
        errors.append("ContaOrigemId igual a ContaDestinoId")
    if not errors:
        if tipo == "Credito":
            canonical = f"credito|{normalize_id(destino)}|{valor}"
        elif tipo == "Debito":
            canonical = f"debito|{normalize_id(origem)}|{valor}"
        else:
            canonical = f"transferencia|{normalize_id(origem)}|{normalize_id(destino)}|{valor}"
        computed = hashlib.sha256(canonical.encode("utf-8")).hexdigest()
        if computed != payload_hash.lower():
            errors.append(f"PayloadHash divergente (calculado {computed})")
    return len(errors) == 0, errors


def sql_literal(value):
    return "'" + str(value).replace("'", "''") + "'"


def query_operations(records):
    operation_ids = set()
    idempotency_keys = set()
    for record in records:
        obj, _ = parse_payload(record)
        if obj is None:
            continue
        op_id = obj.get("OperationId")
        if is_uuid(op_id):
            operation_ids.add(op_id.strip())
        idem = obj.get("IdempotencyKey")
        if isinstance(idem, str) and idem.strip():
            idempotency_keys.add(idem)
    empty = {"by_id": {}, "by_idem": {}}
    if not operation_ids and not idempotency_keys:
        return empty, True

    clauses = []
    if operation_ids:
        clauses.append("id IN (" + ",".join(sql_literal(item) for item in sorted(operation_ids)) + ")")
    if idempotency_keys:
        clauses.append("idempotency_key IN (" + ",".join(sql_literal(item) for item in sorted(idempotency_keys)) + ")")
    sql = (
        "select id, coalesce(idempotency_key,''), coalesce(payload_hash,''), coalesce(status,''), "
        "coalesce(tipo,''), coalesce(error_code,''), coalesce(conta_origem_id::text,''), "
        "coalesce(conta_destino_id::text,''), coalesce(valor_centavos,0) from operations where "
        + " or ".join(clauses)
        + ";"
    )
    command = [
        "docker",
        "compose",
        "--project-directory",
        os.environ["DLQ_COMPOSE_DIR"],
        "--file",
        os.environ["DLQ_COMPOSE_FILE"],
        "--env-file",
        os.environ["DLQ_ENV_FILE"],
        "exec",
        "-T",
        "postgres",
        "psql",
        "-U",
        os.environ.get("POSTGRES_USER", "ledger"),
        "-d",
        os.environ.get("POSTGRES_DB", "ledger"),
        "-At",
        "-F",
        "\t",
        "-c",
        sql,
    ]
    try:
        proc = subprocess.run(command, capture_output=True, text=True, timeout=20, check=False)
    except Exception as exc:
        print(f"AVISO: nao foi possivel consultar o Postgres: {exc}", file=sys.stderr)
        return empty, False
    if proc.returncode != 0:
        detail = (proc.stderr or proc.stdout or "").strip().splitlines()
        message = detail[-1] if detail else f"codigo {proc.returncode}"
        print(f"AVISO: consulta ao Postgres falhou: {message}", file=sys.stderr)
        return empty, False

    by_id = {}
    by_idem = {}
    for line in proc.stdout.splitlines():
        parts = line.split("\t")
        if len(parts) < 9:
            continue
        op_id, idem, payload_hash, status, tipo, error_code, origem, destino, valor = parts[:9]
        row = {
            "id": op_id,
            "idempotency_key": idem,
            "payload_hash": payload_hash,
            "status": status,
            "tipo": tipo,
            "error_code": error_code,
            "conta_origem_id": origem,
            "conta_destino_id": destino,
            "valor_centavos": valor,
        }
        row_key = op_id.strip().lower()
        by_id[row_key] = row
        if idem:
            by_idem[idem] = row
    return {"by_id": by_id, "by_idem": by_idem}, True


def classify(obj, valid, errors, db_index, db_ok):
    if not valid:
        return "invalid_payload", "; ".join(errors)
    if not db_ok:
        return "unknown_db", "Postgres indisponivel; nao foi possivel consultar operations"
    op_id = obj["OperationId"].strip()
    op_key = op_id.lower()
    idem = obj["IdempotencyKey"]
    payload_hash = obj["PayloadHash"].lower()
    existing = db_index["by_id"].get(op_key)
    if existing is not None:
        # Transferencia/Debito confirmadas pela saga gravam a operacao com a
        # assinatura da reserva (idempotency_key "reserva-confirmar:<id>" e
        # payload_hash "reserva|<conta>|<valor>"), nao com o hash original da
        # mensagem. Validamos primeiro os campos funcionais e depois a assinatura.
        same_fields = (
            existing["tipo"] == obj["Tipo"]
            and str(existing["valor_centavos"]) == str(obj["ValorCentavos"])
            and normalize_id(existing["conta_origem_id"]) == normalize_id(obj.get("ContaOrigemId"))
            and normalize_id(existing["conta_destino_id"]) == normalize_id(obj.get("ContaDestinoId"))
        )
        original_signature = (
            existing["payload_hash"].lower() == payload_hash
            and existing["idempotency_key"] == idem
        )
        canonical_reserva = f"reserva|{normalize_id(obj.get('ContaOrigemId'))}|{obj['ValorCentavos']}"
        reserva_hash = hashlib.sha256(canonical_reserva.encode("utf-8")).hexdigest()
        reserva_signature = (
            obj["Tipo"] in ("Transferencia", "Debito")
            and existing["idempotency_key"].lower() == f"reserva-confirmar:{op_key}"
            and existing["payload_hash"].lower() == reserva_hash
        )
        if not same_fields or not (original_signature or reserva_signature):
            return "skip_conflict", "operationId existe com payload divergente"
        status = existing["status"]
        if status == "Completed":
            return "discard_duplicate", "operacao ja Completed no banco"
        if status == "Failed":
            error_code = existing.get("error_code") or "sem error_code"
            return "discard_terminal", f"operacao ja Failed no banco ({error_code})"
        return "skip_in_progress", f"operacao existe no banco com status {status}"
    existing_idem = db_index["by_idem"].get(idem)
    if existing_idem is not None:
        return "skip_conflict", f"idempotency_key ja usada pela operacao {existing_idem['id']}"
    return "replayable", "mensagem valida e sem operacao no banco"


def build_record(index, raw, db_index, db_ok):
    properties = raw.get("properties") or {}
    headers = properties.get("headers") or {}
    obj, parse_error = parse_payload(raw)
    if obj is None:
        valid, errors = False, [parse_error or "payload invalido"]
    else:
        valid, errors = validate_payload(obj)
    death = extract_death(headers)
    op_id = None
    tipo = None
    valor = None
    idem = None
    correlation = None
    if isinstance(obj, dict):
        op_id = obj.get("OperationId") if isinstance(obj.get("OperationId"), str) else None
        tipo = obj.get("Tipo") if isinstance(obj.get("Tipo"), str) else None
        valor = obj.get("ValorCentavos") if isinstance(obj.get("ValorCentavos"), int) else None
        idem = obj.get("IdempotencyKey") if isinstance(obj.get("IdempotencyKey"), str) else None
        correlation = obj.get("CorrelationId") if isinstance(obj.get("CorrelationId"), str) else None
    op_id = op_id or properties.get("message_id")
    idem = idem or header_str(headers, "x-idempotency-key")
    correlation = correlation or properties.get("correlation_id") or header_str(headers, "x-correlation-id")
    reason = header_str(headers, "x-dlq-reason")
    if not reason and death and death.get("reason"):
        reason = f"legacy:{death['reason']}"
    classification, recommendation = classify(obj, valid, errors, db_index, db_ok)
    existing = (
        db_index["by_id"].get(str(obj.get("OperationId", "")).strip().lower())
        if isinstance(obj, dict) and db_ok
        else None
    )
    text, _ = payload_text(raw)
    record = {
        "index": index,
        "operation_id": op_id,
        "tipo": tipo,
        "valor_centavos": valor,
        "idempotency_key": idem,
        "correlation_id": correlation,
        "message_id": properties.get("message_id"),
        "reason": reason or "-",
        "error_code": header_str(headers, "x-error-code") or "-",
        "error_message": header_str(headers, "x-error-message") or "-",
        "attempt": header_str(headers, "x-attempt") or "-",
        "failed_at": header_str(headers, "x-failed-at") or "-",
        "retry_count": header_str(headers, "x-retry-count") or "0",
        "death": death,
        "db_status": existing["status"] if existing else "-",
        "db_error_code": existing["error_code"] if existing and existing.get("error_code") else "-",
        "payload_valid": valid,
        "validation_errors": errors,
        "classification": classification,
        "recommendation": recommendation,
        "payload": obj,
        "payload_raw_preview": text[:1000],
        "_raw": raw,
    }
    return record


def public_record(record):
    return {key: value for key, value in record.items() if key != "_raw"}


def show(value, width=None):
    text = "-" if value is None else str(value)
    if width is not None and len(text) > width:
        return text[: width - 1] + "…"
    return text


def print_table(records):
    if not records:
        print("(nenhuma mensagem)")
        return
    print(
        f"{'#':>3}  {'OPERATION_ID':36}  {'TIPO':13}  {'VALOR':>10}  {'STATUS':10}  "
        f"{'REASON':20}  {'ERROR_CODE':24}  {'ATT':>3}  {'CLASSIFICACAO':18}"
    )
    for record in records:
        print(
            f"{record['index']:>3}  {show(record['operation_id'], 36):36}  {show(record['tipo'], 13):13}  "
            f"{show(record['valor_centavos'], None):>10}  {show(record['db_status'], 10):10}  "
            f"{show(record['reason'], 20):20}  {show(record['error_code'], 24):24}  "
            f"{show(record['attempt'], None):>3}  {show(record['classification'], 18):18}"
        )


def print_details(records):
    if not records:
        print("(nenhuma mensagem)")
        return
    for record in records:
        print(f"--- #{record['index']} operationId={show(record['operation_id'])} ---")
        print(
            f"  tipo={show(record['tipo'])} valorCentavos={show(record['valor_centavos'])} "
            f"idempotencyKey={show(record['idempotency_key'])}"
        )
        print(f"  correlationId={show(record['correlation_id'])} messageId={show(record['message_id'])}")
        print(
            f"  DLQ: reason={record['reason']} errorCode={record['error_code']} "
            f"attempt={record['attempt']} failedAt={record['failed_at']} retryCount={record['retry_count']}"
        )
        if record["death"]:
            print(f"  x-death: {json.dumps(record['death'], ensure_ascii=False, separators=(',', ':'))}")
        if record["error_message"] != "-":
            print(f"  errorMessage={record['error_message']}")
        if record["payload_valid"]:
            print("  payloadValido=sim")
        else:
            print(f"  payloadValido=nao: {'; '.join(record['validation_errors'])}")
            print(f"  payloadBruto={record['payload_raw_preview']}")
        print(
            f"  banco: status={record['db_status']} errorCode={record['db_error_code']} | "
            f"classificacao={record['classification']} ({record['recommendation']})"
        )
        if isinstance(record["payload"], dict):
            print("  payload=" + json.dumps(record["payload"], ensure_ascii=False, separators=(",", ":")))
        print()


def matches(record, args):
    if getattr(args, "all", False):
        return True
    operation_id = getattr(args, "operation_id", None)
    if operation_id:
        target = operation_id.strip().lower()
        return (record.get("operation_id") or "").strip().lower() == target
    correlation_id = getattr(args, "correlation_id", None)
    if correlation_id:
        target = correlation_id.strip()
        return (record.get("correlation_id") or "").strip() == target
    return True


def resolve_limit(args):
    value = getattr(args, "limit", None)
    return value if value is not None else DEFAULT_LIMIT


def warn_truncated(depth, limit):
    if depth > limit:
        print(
            f"AVISO: a DLQ tem {depth} mensagens; analisando apenas as primeiras {limit} "
            "(use --limit para ampliar).",
            file=sys.stderr,
        )


def public_json(records):
    print(json.dumps([public_record(record) for record in records], ensure_ascii=False, indent=2))


def build_replay_properties(raw, record):
    properties = dict(raw.get("properties") or {})
    headers = dict(properties.get("headers") or {})
    for key in list(headers.keys()):
        if (
            key in (
                "x-death",
                "x-dlq-reason",
                "x-error-code",
                "x-error-message",
                "x-failed-at",
                "x-attempt",
                "x-retry-count",
            )
            or key.startswith("x-first-death-")
            or key.startswith("x-last-death-")
        ):
            headers.pop(key, None)
    correlation_id = record.get("correlation_id")
    if correlation_id:
        headers["x-correlation-id"] = correlation_id
        if not properties.get("correlation_id"):
            properties["correlation_id"] = correlation_id
    try:
        previous_replays = int(str(headers.get("x-replay-count", "0")))
    except ValueError:
        previous_replays = 0
    headers["x-replay-count"] = str(previous_replays + 1)
    headers["x-replay-at"] = now_iso()
    properties["headers"] = headers
    if not properties.get("message_id"):
        properties["message_id"] = record.get("operation_id")
    properties["content_type"] = "application/json"
    properties["content_encoding"] = "utf-8"
    properties["delivery_mode"] = 2
    return properties


def restore_raw_to_dlq(raw):
    properties = raw.get("properties") or {}
    payload = raw.get("payload", "")
    encoding = raw.get("payload_encoding") or "string"
    publish(DLX, DLQ_ROUTING_KEY, payload, encoding, properties)


def write_rescue(messages):
    rescue_dir = os.environ.get("DLQ_RESCUE_DIR", "/tmp")
    os.makedirs(rescue_dir, exist_ok=True)
    stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
    path = os.path.join(rescue_dir, f"dlq-rescue-{stamp}.json")
    with open(path, "w", encoding="utf-8") as handle:
        json.dump(messages, handle, ensure_ascii=False, indent=2)
    return path


def restore_remaining(remaining, rescue):
    for pending in remaining:
        try:
            restore_raw_to_dlq(pending["_raw"])
        except Exception as exc:
            print(f"ERRO: falha ao restaurar mensagem na DLQ: {exc}", file=sys.stderr)
            rescue.append(pending["_raw"])


def cmd_list(args):
    depth = queue_depth()
    limit = resolve_limit(args)
    warn_truncated(depth, limit)
    raw_messages = get_messages("ack_requeue_true", min(depth, limit)) if depth else []
    db_index, db_ok = query_operations(raw_messages)
    records = [build_record(index, raw, db_index, db_ok) for index, raw in enumerate(raw_messages)]
    if args.json:
        public_json(records)
        return 0
    print(f"DLQ {QUEUE}: {depth} mensagem(ns) na fila; exibindo {len(records)} (limite {limit}).")
    print_table(records)
    return 0


def cmd_inspect(args):
    depth = queue_depth()
    limit = resolve_limit(args)
    warn_truncated(depth, limit)
    raw_messages = get_messages("ack_requeue_true", min(depth, limit)) if depth else []
    db_index, db_ok = query_operations(raw_messages)
    records = [build_record(index, raw, db_index, db_ok) for index, raw in enumerate(raw_messages)]
    if args.operation_id or args.correlation_id:
        records = [record for record in records if matches(record, args)]
    if args.json:
        public_json(records)
        return 0
    print(
        f"DLQ {QUEUE}: {depth} mensagem(ns) na fila; inspecionando {len(records)} "
        f"(limite {limit})."
    )
    print_details(records)
    return 0


def cmd_replay(args):
    depth = queue_depth()
    if depth == 0:
        print("DLQ vazia; nada para reprocessar.")
        return 0
    limit = resolve_limit(args)
    if args.all and depth > limit:
        print(
            f"ERRO: a DLQ tem {depth} mensagens e o limite atual e {limit}. "
            "Informe --limit >= quantidade para replay --all.",
            file=sys.stderr,
        )
        return 1
    warn_truncated(depth, limit)
    peek_count = min(depth, limit)
    peeked = get_messages("ack_requeue_true", peek_count)
    db_index, db_ok = query_operations(peeked)
    if not db_ok and args.execute:
        print(
            "ERRO: nao foi possivel consultar operations no Postgres; replay abortado sem alterar a DLQ.",
            file=sys.stderr,
        )
        return 1
    records = [build_record(index, raw, db_index, db_ok) for index, raw in enumerate(peeked)]
    selected = [record for record in records if matches(record, args)]
    if not selected:
        print("Nenhuma mensagem corresponde ao filtro informado.")
        return 0

    print(
        f"Replay {'EXECUTE' if args.execute else 'DRY-RUN'} da DLQ {QUEUE}: "
        f"{len(selected)} de {len(records)} mensagem(ns) selecionada(s)."
    )
    print_table(selected)
    counts = {}
    for record in selected:
        counts[record["classification"]] = counts.get(record["classification"], 0) + 1
    print(
        "Resumo do plano: "
        + ", ".join(f"{key}={value}" for key, value in sorted(counts.items()))
    )
    for record in selected:
        print(
            f"  #{record['index']} {show(record['operation_id'])} -> "
            f"{record['classification']}: {record['recommendation']}"
        )
    if not args.execute:
        print("Nenhuma mensagem foi alterada (dry-run). Use --execute para aplicar.")
        return 0

    fetch_count = len(records) if args.all else max(record["index"] for record in selected) + 1
    pulled = get_messages("ack_requeue_false", fetch_count)
    fresh_db_index, fresh_db_ok = query_operations(pulled)
    if not fresh_db_ok:
        restored = 0
        for raw in pulled:
            try:
                restore_raw_to_dlq(raw)
                restored += 1
            except Exception as exc:
                rescue_path = write_rescue([raw])
                print(f"ERRO: falha ao restaurar mensagem na DLQ: {exc}. Salva em {rescue_path}", file=sys.stderr)
        print(
            "ERRO: Postgres indisponivel durante o replay; mensagens extraidas foram restauradas na DLQ.",
            file=sys.stderr,
        )
        return 1

    records = [build_record(index, raw, fresh_db_index, fresh_db_ok) for index, raw in enumerate(pulled)]
    remaining = list(records)
    rescue = []
    stats = {"replayed": 0, "discarded": 0, "skipped": 0, "kept": 0}
    try:
        while remaining:
            record = remaining[0]
            raw = record["_raw"]
            if not matches(record, args):
                restore_raw_to_dlq(raw)
                stats["kept"] += 1
                remaining.pop(0)
                continue
            action = record["classification"]
            if action == "replayable":
                text, _ = payload_text(raw)
                properties = build_replay_properties(raw, record)
                publish(EXCHANGE, ROUTING_KEY, text, "string", properties)
                print(f"[REPLAYED] #{record['index']} operationId={show(record['operation_id'])}")
                stats["replayed"] += 1
            elif action in ("discard_duplicate", "discard_terminal"):
                print(
                    f"[DISCARDED] #{record['index']} operationId={show(record['operation_id'])} "
                    f"({record['classification']}: {record['recommendation']})"
                )
                stats["discarded"] += 1
            else:
                restore_raw_to_dlq(raw)
                print(
                    f"[SKIPPED] #{record['index']} operationId={show(record['operation_id'])} "
                    f"({action}: {record['recommendation']}) - mantida na DLQ"
                )
                stats["skipped"] += 1
            remaining.pop(0)
    except Exception as exc:
        print(f"ERRO durante o replay: {exc}", file=sys.stderr)
        restore_remaining(remaining, rescue)
        if rescue:
            rescue_path = write_rescue(rescue)
            print(
                f"ERRO: {len(rescue)} mensagem(ns) nao puderam ser restauradas na DLQ; "
                f"conteudo salvo em {rescue_path}",
                file=sys.stderr,
            )
        return 1

    print(
        "Replay concluido: "
        f"reenviadas={stats['replayed']} descartadas={stats['discarded']} "
        f"mantidas_na_dlq={stats['skipped'] + stats['kept']}"
    )
    return 0


def cmd_purge(args):
    depth = queue_depth()
    limit = resolve_limit(args)

    # Purge total sem --limit: remove o conteudo inteiro pela API (atomico). O
    # DELETE e feito mesmo se as estatisticas reportarem 0, pois a contagem de
    # mensagens do management API pode atrasar alguns segundos apos um publish.
    if args.all and args.limit is None:
        if not args.yes:
            if depth == 0:
                print("DLQ vazia; nada para remover (verificacao reportada pelo management).")
            else:
                print(
                    f"Purge DRY-RUN: {depth} mensagem(ns) seriam removidas de {QUEUE} (--all). "
                    "Use --yes para confirmar."
                )
            return 0
        api_call("DELETE", f"/api/queues/{VHOST}/{QUEUE}/contents", allow_404=True)
        print(f"Purge concluido: conteudo de {QUEUE} removido (--all).")
        return 0

    if depth == 0:
        print("DLQ vazia; nada para remover.")
        return 0
    warn_truncated(depth, limit)
    peek_count = min(depth, limit)
    peeked = get_messages("ack_requeue_true", peek_count)
    db_index, db_ok = query_operations(peeked)
    records = [build_record(index, raw, db_index, db_ok) for index, raw in enumerate(peeked)]
    selected = [record for record in records if matches(record, args)]
    if not selected:
        print("Nenhuma mensagem corresponde ao filtro informado.")
        return 0

    print(
        f"Purge {'EXECUTE' if args.yes else 'DRY-RUN'} da DLQ {QUEUE}: "
        f"{len(selected)} de {len(records)} mensagem(ns) selecionada(s)."
    )
    print_table(selected)
    if not args.yes:
        print("Nenhuma mensagem foi removida (dry-run). Use --yes para confirmar.")
        return 0

    fetch_count = len(records) if args.all else max(record["index"] for record in selected) + 1
    pulled = get_messages("ack_requeue_false", fetch_count)
    records = [build_record(index, raw, db_index, db_ok) for index, raw in enumerate(pulled)]
    remaining = list(records)
    rescue = []
    removed = 0
    kept = 0
    try:
        while remaining:
            record = remaining[0]
            if matches(record, args):
                print(f"[PURGED] #{record['index']} operationId={show(record['operation_id'])}")
                removed += 1
            else:
                restore_raw_to_dlq(record["_raw"])
                kept += 1
            remaining.pop(0)
    except Exception as exc:
        print(f"ERRO durante o purge: {exc}", file=sys.stderr)
        restore_remaining(remaining, rescue)
        if rescue:
            rescue_path = write_rescue(rescue)
            print(
                f"ERRO: {len(rescue)} mensagem(ns) nao puderam ser restauradas na DLQ; "
                f"conteudo salvo em {rescue_path}",
                file=sys.stderr,
            )
        return 1

    print(f"Purge concluido: removidas={removed} preservadas={kept}")
    return 0


def build_parser():
    parser = argparse.ArgumentParser(
        prog="dlq.sh",
        description="Inspeciona, reprocessa e limpa a DLQ de movimentacoes (ledger.movimentacoes.dlq).",
    )
    subparsers = parser.add_subparsers(dest="command", required=True, metavar="COMANDO")

    def add_limit(command_parser):
        command_parser.add_argument(
            "--limit",
            type=positive_int,
            default=None,
            help=f"maximo de mensagens a examinar (default: DLQ_LIMIT ou {DEFAULT_LIMIT})",
        )

    def add_selector(command_parser, required):
        group = command_parser.add_mutually_exclusive_group(required=required)
        group.add_argument("--operation-id", metavar="ID", help="filtra pelo OperationId do payload")
        group.add_argument("--correlation-id", metavar="ID", help="filtra pelo CorrelationId")
        group.add_argument("--all", action="store_true", help="seleciona todas as mensagens examinadas")

    list_parser = subparsers.add_parser("list", help="lista mensagens da DLQ sem alterar a fila")
    add_limit(list_parser)
    list_parser.add_argument("--json", action="store_true", help="saida em JSON")

    inspect_parser = subparsers.add_parser("inspect", help="detalha mensagens e valida payload/hash/status")
    add_selector(inspect_parser, required=False)
    add_limit(inspect_parser)
    inspect_parser.add_argument("--json", action="store_true", help="saida em JSON")

    replay_parser = subparsers.add_parser(
        "replay", help="reenvia mensagens validas para a exchange principal (dry-run por padrao)"
    )
    add_selector(replay_parser, required=True)
    add_limit(replay_parser)
    replay_parser.add_argument("--execute", action="store_true", help="aplica o replay (sem isso e dry-run)")

    purge_parser = subparsers.add_parser(
        "purge", help="remove mensagens da DLQ por filtro ou --all (exige --yes para executar)"
    )
    add_selector(purge_parser, required=True)
    add_limit(purge_parser)
    purge_parser.add_argument("--yes", action="store_true", help="confirma a remocao (sem isso e dry-run)")

    return parser


def main():
    parser = build_parser()
    args = parser.parse_args()
    handlers = {
        "list": cmd_list,
        "inspect": cmd_inspect,
        "replay": cmd_replay,
        "purge": cmd_purge,
    }
    try:
        return handlers[args.command](args)
    except RuntimeError as exc:
        print(f"ERRO: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
PY
