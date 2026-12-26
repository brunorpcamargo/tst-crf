# ADR-004 — NuGet local para esta execução

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** O projeto deve ser construído de forma reprodutível e utilizando pacotes locais nesta execução.
- **Decisão:** `NuGet.Config` limpa fontes remotas e usa `./local-nuget`; os pacotes externos e transitivos são pré-carregados nesse diretório via bootstrap e `Ledger.Contracts` é empacotado nele; o Dockerfile restaura a partir do feed local.
- **Consequências:** Build offline possível após o bootstrap; é necessário gerenciar/renovar o feed ao mudar versões; o feed deve estar no contexto de build quando usado offline.
