# ADR-007 — PostgreSQL como fonte da verdade e transferência ACID

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Saldos devem ser relacionais, ACID, sem saldo parcial em caso de erro.
- **Decisão:** Saldos, operações e lançamentos ficam no PostgreSQL; cada transferência debita origem, credita destino, registra operação/livro-razão e projeção pendente em uma única transação; bloqueio de contas em ordem determinística e commit/rollback atômicos.
- **Consequências:** Erros antes do commit não alteram saldos; a projeção de extrato é pós-commit e retentável; não é necessária compensação dentro da transferência.
