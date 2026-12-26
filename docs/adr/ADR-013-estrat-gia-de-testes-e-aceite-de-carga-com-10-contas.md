# ADR-013 — Estratégia de testes e aceite de carga com 10 contas

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Objetivo final inclui testes unitários, 10 contas, transferências sem duplicação, conservação de saldo e JMeter de 10–100 req/s com pico de 200.
- **Decisão:** Testes unitários sem Docker para domínio/idempotência/outbox/resiliência; testes de integração/E2E para unicidade e atomicidade; seed com 10 contas e saldo inicial; JMeter atualizado para pares origem/destino, idempotência e status `202`; verificação de conservação de saldo e extratos.
- **Consequências:** Aceite mensurável e reproduzível; ajustes em scripts/JMeter fazem parte da entrega; testes de integração dependem de Docker disponível.
