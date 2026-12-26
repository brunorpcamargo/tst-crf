# ADR-012 — Resiliência, rate limiting e timeouts configuráveis por ambiente

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Requisito de retry, backoff, circuit breaker, limites e timeouts ajustáveis.
- **Decisão:** Options validadas no startup consomem as variáveis já definidas no Compose/`.env.example`; rate limiter global na API; políticas de retry/backoff/timeout/circuit breaker por dependência; erros de limite retornam `429`.
- **Consequências:** Comportamento operacional ajustável sem recompilar; valores inválidos impedem o startup; retries só em operações idempotentes/protegidas.
