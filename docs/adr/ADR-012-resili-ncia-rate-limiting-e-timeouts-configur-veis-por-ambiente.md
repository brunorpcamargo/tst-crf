# ADR-012 — Resiliência, rate limiting e timeouts configuráveis por ambiente

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Requisito de retry, backoff, circuit breaker, limites e timeouts ajustáveis.
- **Decisão:** Options validadas no startup consomem as variáveis já definidas no Compose/`.env.example`; rate limiter global na API; políticas de retry/backoff/timeout/circuit breaker por dependência; erros de limite retornam `429`.
- **Consequências:** Comportamento operacional ajustável sem recompilar; valores inválidos impedem o startup; retries só em operações idempotentes/protegidas.
- **Evolução (ADR-016):** os defaults de retry passaram a ser `5` tentativas e `1000 ms` de delay base (multiplicador `2`), tanto no consumidor quanto nas políticas Polly; os detalhes estão na [ADR-016](ADR-016-dlq-terminal-com-headers-replay-e-parametros-de-retry.md).
