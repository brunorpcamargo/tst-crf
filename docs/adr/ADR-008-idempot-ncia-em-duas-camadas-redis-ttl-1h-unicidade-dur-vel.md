# ADR-008 — Idempotência em duas camadas: Redis TTL 1h + unicidade durável

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Requisito de assinatura/hash por mensagem armazenada por 1 hora e proibição de duplicação mesmo com concorrência/falhas.
- **Decisão:** Redis com script Lua atômico armazena hash/status/operationId e TTL configurável (default 1h); MongoDB aplica índice único por `idempotencyKey` como barreira durável na aceitação; PostgreSQL aplica unicidade de operação no consumo. Mesma chave + payload igual retorna a mesma operação; payload divergente retorna conflito.
- **Consequências:** Duplicatas são descartadas de forma segura; Redis não é fonte única de verdade; a compensação da marca Redis deve ser feita se a gravação no MongoDB falhar.
