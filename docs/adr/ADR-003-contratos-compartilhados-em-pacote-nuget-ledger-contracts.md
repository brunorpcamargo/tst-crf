# ADR-003 — Contratos compartilhados em pacote NuGet `Ledger.Contracts`

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** API e workers precisam compartilhar DTOs, eventos e contratos gRPC sem acoplamento a infraestrutura.
- **Decisão:** O projeto `Ledger.Contracts` contém somente contratos versionados (DTOs `sealed record`, eventos, protos compilados e utilitário de hash BCL) e é empacotado como NuGet; consumidores usam `PackageReference`, nunca `ProjectReference`.
- **Consequências:** Contratos evoluem por versão SemVer; pacote não pode vazar tipos de Npgsql/Mongo/ASP.NET; exige etapa de pack antes do build dos consumidores.
