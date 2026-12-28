# ADR-016 — DLQ terminal com headers de triagem, replay seguro e novos defaults de retry

- **Data:** 2026-12-28
- **Status:** Aceito
- **Decisões relacionadas:** [ADR-006](ADR-006-outbox-no-mongodb-com-claim-at-mico-lease-retry-e-dlq.md), [ADR-012](ADR-012-resili-ncia-rate-limiting-e-timeouts-configur-veis-por-ambiente.md), [ADR-013](ADR-013-estrat-gia-de-testes-e-aceite-de-carga-com-10-contas.md)

## Contexto

O consumidor de movimentações usava `NACK` genérico para falhas e retry, sem
distinguir mensagens venenosas de falhas transitórias, sem metadados de triagem e
sem ferramenta para reprocessar ou limpar a DLQ. Além disso, os defaults de retry
(3 tentativas / 200 ms) esgotavam rápido diante de indisponibilidades breves de
infraestrutura, e o E2E via BFF não falhava se mensagens novas fossem parar na DLQ.

O `worker-outbox` também usa o termo DLQ no sentido lógico: ao esgotar
`Outbox__MaxAttempts` ele marca o documento como `Failed` no MongoDB, sem publicar
em uma fila DLQ do RabbitMQ.

## Decisão

### DLQ terminal e publicação explícita

- A DLQ `ledger.movimentacoes.dlq` é terminal: o `worker-movimentacoes` publica
  explicitamente na DLX `ledger.movimentacoes.dlx` (routing key `dead`) usando
  publisher confirm **antes** de dar `ACK` na entrega original.
- Se a publicação na DLX (ou na fila de retry) falhar, o worker devolve a mensagem
  com `NACK(requeue: true)`; não há requeue automático de mensagens já tratadas.
- Motivos e códigos de erro:

  | Motivo (`x-dlq-reason`) | Código (`x-error-code`) | Quando ocorre |
  |---|---|---|
  | `invalid_json` | `JSON_INVALIDO` | Body não é JSON válido |
  | `invalid_payload` | `PAYLOAD_NULO` | JSON não desserializa para o contrato |
  | `conflict` | `outcome.ErrorCode ?? CONFLITO` | Conflito de idempotência/payload no processamento |
  | `invalid_message` | `outcome.ErrorCode ?? MENSAGEM_INVALIDA` | Mensagem inválida para o domínio |
  | `retries_exhausted` | `TENTATIVAS_ESGOTADAS` | Falha transitória após esgotar tentativas |

- Toda entrada publicada pelo worker carrega os headers `x-dlq-reason`,
  `x-error-code`, `x-attempt` (1 = primeira entrega), `x-failed-at` (UTC ISO-8601)
  e, opcionalmente, `x-error-message` (truncado em 500 caracteres).
- Headers de passagens anteriores pela DLQ/dead-letter (`x-death`,
  `x-first-death-*`, `x-last-death-*`, `x-dlq-*`, `x-error-*`, `x-failed-at`) são
  removidos antes de gravar os novos; `x-retry-count` é preservado na DLQ para
  diagnóstico.
- Mensagens legadas sem esses headers continuam triáveis pela ferramenta usando
  `x-death[0].reason` como fallback (`legacy:rejected`).

### Retry configurável com defaults 5 / 1000 ms

- `Resilience__Retry__MaxAttempts` passa a ter default `5` e
  `Resilience__Retry__BaseDelayMs` default `1000` (multiplicador `2`, backoff
  exponencial), aplicados em `ResilienceOptions`, no Compose/`.env.example` e nas
  políticas Polly de API/BFF/workers.
- Falhas transitórias são reagendadas na fila `ledger.movimentacoes.retry` (TTL)
  e só vão para a DLQ quando o limite de tentativas é atingido.
- Falhas de negócio continuam terminais no banco (`operations.status = 'Failed'`)
  sem alterar saldo; mensagens inválidas/conflitos vão direto para a DLQ.

### Ferramenta de triagem, replay e purge

- `infra/scripts/dlq.sh` (wrapper Bash + Python 3 embutido) expõe `list`,
  `inspect`, `replay` e `purge`, com alvos `make dlq-list`, `dlq-inspect`,
  `dlq-replay` e `dlq-purge`.
- A ferramenta valida o payload e o `PayloadHash` (mesmo algoritmo canônico de
  `Ledger.Contracts`) e consulta `operations` no PostgreSQL para classificar em
  `replayable`, `discard_duplicate` (`Completed`), `discard_terminal` (`Failed`),
  `skip_conflict`, `skip_in_progress`, `invalid_payload` ou `unknown_db`.
- O replay é **dry-run por padrão** e só aplica com `--execute`. Ele remove
  `x-death`, `x-dlq-*`, `x-error-*`, `x-failed-at`, `x-attempt` e `x-retry-count`,
  incrementa `x-replay-count`, grava `x-replay-at` e só remove da DLQ após o
  publish ser roteado; em falha, restaura as mensagens extraídas ou salva um dump
  de resgate em `infra/jmeter/results/dlq-rescue-*.json`.
- O purge exige confirmação explícita (`--yes`) e permite filtros por
  `--operation-id`/`--correlation-id` ou `--all`, com `--limit` e `--json`.
- A contagem da DLQ usa `rabbitmqctl list_queues` via Compose (valor ao vivo) com
  fallback para a management API, evitando o atraso de estatísticas do broker.

### Guarda de DLQ no E2E

- `run-stress-e2e.sh` captura o tamanho da DLQ em
  `jmeter/results/<RUN_ID>/dlq-baseline.txt` antes de executar o JMeter.
- `verify-stress-e2e.sh` falha se a DLQ crescer em relação ao baseline (arquivo ou
  `E2E_DLQ_BASELINE_COUNT`); sem baseline disponível, emite aviso.

## Consequências

- Mensagens venenosas não entram em loop de requeue e ficam isoladas com contexto
  suficiente para triagem sem depender de logs.
- Replay/purge são operações auditáveis e seguras contra duplicidade/estado
  terminal; exigem acesso ao RabbitMQ (management API/`rabbitmqctl`) e ao
  PostgreSQL via Compose.
- O comportamento de retry fica mais tolerante a falhas breves de infraestrutura,
  mas aumenta o tempo até a DLQ em cenários de indisponibilidade prolongada.
- A DLQ do `worker-outbox` permanece lógica (`Failed` no MongoDB) e distinta da DLQ
  de mensagens do RabbitMQ; o runbook operacional está em `infra/README.md`.
