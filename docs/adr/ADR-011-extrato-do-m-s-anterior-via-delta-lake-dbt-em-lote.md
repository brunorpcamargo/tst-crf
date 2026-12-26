# ADR-011 — Extrato do mês anterior via Delta Lake/dbt em lote

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Extrato histórico deve ser isolado dos bancos operacionais e não usar CDC/streaming/fanout.
- **Decisão:** Job one-shot C# lê o extrato do mês anterior no MongoDB e escreve tabela Delta no MinIO; o dbt existente lê via `delta_scan` (`DELTA_EXTRATO_URI`) e materializa no DuckDB. A estratégia de escrita Delta em S3 será validada por spike antes da implementação.
- **Consequências:** Processo mensal desacoplado; nenhum impacto em PostgreSQL/MongoDB operacionais; dependência de compatibilidade da extensão Delta com S3/MinIO deve ser verificada.
