# ADR-010 — Extrato no MongoDB como projeção idempotente pós-commit

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Extratos devem vir de banco não relacional sem comprometer a consistência dos saldos.
- **Decisão:** Após o commit no PostgreSQL, o worker grava/atualiza documento de extrato no MongoDB com `_id` determinístico por lançamento; a intenção de projeção é registrada na mesma transação (`pending_extrato_projection`) e reprocessada em caso de falha.
- **Consequências:** Consistência eventual do extrato; falha no MongoDB não afeta saldo; upsert garante ausência de duplicatas.
