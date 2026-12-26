# ADR-005 — gRPC para comunicação interna e RabbitMQ para fluxo assíncrono

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Requisito de restringir chamadas internas a gRPC e manter mensageria assíncrona entre outbox e movimentações.
- **Decisão:** Toda chamada síncrona entre API e worker-movimentacoes será gRPC com contratos do `Ledger.Contracts`; o caminho de transferência será assíncrono via RabbitMQ. Nenhum REST interno será criado.
- **Consequências:** Contratos gRPC versionados centralmente; balanceamento client-side/DNS para réplicas e necessidade de deadline/metadados de correlação.
