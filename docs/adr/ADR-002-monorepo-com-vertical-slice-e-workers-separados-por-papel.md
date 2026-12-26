# ADR-002 — Monorepo com Vertical Slice e workers separados por papel

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Necessidade de 1 API + worker de movimentações + worker de outbox escaláveis independentemente.
- **Decisão:** Separar `Ledger.Api`, `Ledger.Worker.Movimentacoes`, `Ledger.Worker.Outbox` e `Ledger.ExtratoExport`; a API organiza cada caso de uso em fatia vertical.
- **Consequências:** Build único no monorepo; deploy/imagens parametrizados por projeto; sem camadas genéricas artificiais.
