# ADR-001 — C# 14 sobre .NET 10, tipos selados por padrão

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** Necessidade de evolução tecnológica e padronização de código.
- **Decisão:** Usar `net10.0`, `LangVersion=14.0`, `Nullable=enable`, `TreatWarningsAsErrors=true`; DTOs/eventos como `sealed record` e implementações como `sealed class`, com exceções apenas para tipos gerados/framework.
- **Consequências:** Menos hierarquias e efeitos colaterais; SDK 10 obrigatório no ambiente e nas imagens Docker.
