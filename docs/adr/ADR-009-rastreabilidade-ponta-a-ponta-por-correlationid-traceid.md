# ADR-009 — Rastreabilidade ponta a ponta por correlationId/traceId

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Logs de momentos distintos precisam ser vinculados entre API, outbox, RabbitMQ, worker e extrato.
- **Decisão:** Middleware resolve `X-Correlation-Id` ou gera um; usa `Activity`/`traceparent`; propaga em headers HTTP/RabbitMQ, metadados gRPC, documentos MongoDB e colunas PostgreSQL; logs estruturados incluem `correlationId`, `traceId`, `spanId` e `operationId`.
- **Consequências:** Rastreabilidade sem stack externa de observabilidade; retries preservam a correlação; hash de idempotência não inclui `correlationId`.
