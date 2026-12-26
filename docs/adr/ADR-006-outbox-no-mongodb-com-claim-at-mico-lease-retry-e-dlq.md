# ADR-006 — Outbox no MongoDB com claim atômico, lease, retry e DLQ

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** API não deve depender da disponibilidade do RabbitMQ para aceitar comandos e workers devem escalar sem publicar duplicado.
- **Decisão:** API grava comandos na coleção de outbox; `worker-outbox` faz claim atômico com `findOneAndUpdate` + lease, publica com publisher confirms e atualiza status; falhas usam backoff configurável, limite de tentativas e DLQ. Entrega é at-least-once.
- **Consequências:** Consumidores precisam ser idempotentes; MongoDB standalone não permite transação multi-documento, então a atomicidade é por documento/claim.
