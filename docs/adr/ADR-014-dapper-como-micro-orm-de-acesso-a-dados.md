# ADR-014 — Dapper como micro-ORM de acesso a dados

- **Data:** 2026-12-26
- **Status:** Aceito
- **Decisão relacionada:** [ADR-007](../adr/ADR-007-postgresql-como-fonte-da-verdade-e-transfer-ncia-acid.md) e [Plano de implementação](../plano/plano-implementacao-ledger.md)

- **Contexto:** O `worker-movimentacoes` persiste e consulta contas, operações e lançamentos no PostgreSQL, exigindo transações ACID e controle explícito de SQL (bloqueio determinístico `FOR UPDATE`, upserts idempotentes por `idempotency_key`, lançamentos atômicos de débito/crédito). Um ORM completo (EF Core) traria change tracking, convenções de mapeamento e geração de SQL que não são necessários para esse fluxo e que reduziriam a previsibilidade do bloqueio e do plano de execução.

- **Decisão:** Usar **Dapper** como único micro-ORM de acesso a dados relacionais do PostgreSQL. O SQL permanece explícito e versionado (migrations em `DatabaseMigrator`, consultas/comandos em `TransferService` e na projeção de extrato), com mapeamento para DTOs/`sealed` records e `DefaultTypeMap.MatchNamesWithUnderscores = true` para alinhar colunas `snake_case` a propriedades PascalCase.

- **Consequências:**
  - SQL de alta performance com controle total sobre transações, locks e índices; sem overhead de change tracking.
  - Migrations por script versionado na aplicação (não há gerador automático de migração).
  - Ausência de LINQ-to-SQL e de convenções automáticas de mapeamento; o mapeamento coluna↔propriedade é explícito.
  - Manutenção concentrada em SQL bem delimitado nos serviços de dados, coerente com o estilo Vertical Slice.
