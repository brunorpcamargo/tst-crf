# Ledger — monorepo .NET (C# 14 / .NET 10)

Implementação do desafio de arquitetura de software: um sistema de contas e
transferências com saldos em PostgreSQL (ACID), extratos em MongoDB, extrato do
mês anterior em Delta Lake + dbt, fluxo assíncrono via RabbitMQ e comunicação
interna restrita a gRPC — tudo local, sem nuvem/Terraform/Kubernetes.

## Documentação

| Caminho | Conteúdo |
|---|---|
| [`docs/plano/plano-implementacao-ledger.md`](docs/plano/plano-implementacao-ledger.md) | Plano de implementação completo (estrutura, fluxos, etapas e critérios de aceite) |
| [`docs/adr/`](docs/adr/) | Decisões de arquitetura (ADRs 001–016, status `Aceito`) |
| [`docs/contexto/contexto.md`](docs/contexto/contexto.md) | Requisitos originais do desafio |
| [`docs/contexto/SWA - desafio-arquiteto-software-set26.pdf`](docs/contexto/SWA%20-%20desafio-arquiteto-software-set26.pdf) | Enunciado original (PDF) |
| [`docs/contexto/arquitetura.drawio`](docs/contexto/arquitetura.drawio) | Diagrama de arquitetura |
| [`infra/README.md`](infra/README.md) | Stack local (Docker Compose), seed, JMeter, dbt e build/testes .NET |

## Estrutura

```
src/
├── Ledger.Contracts/             # contratos compartilhados (NuGet local)
├── Ledger.Infrastructure/        # options, resiliência, outbox, topologia RabbitMQ
├── Ledger.Api/                   # API Vertical Slice (HTTP + gRPC gateway)
├── Ledger.Api.Bff/               # BFF mobile (HTTP) que consome o backend via gRPC
├── Ledger.Worker.Outbox/         # publica eventos da outbox no RabbitMQ
├── Ledger.Worker.Movimentacoes/  # aplica transferências ACID + projeta extrato
└── Ledger.ExtratoExport/         # exporta extrato mensal para Delta Lake
tests/
└── Ledger.UnitTests/             # testes unitários (xUnit)
infra/                            # Docker Compose, dbt, JMeter, scripts
docs/                             # plano, ADRs e contexto
local-nuget/                      # feed NuGet local (Ledger.Contracts + espelhos)
```

## Compilação e testes (sem Docker)

Requer o SDK .NET 10. O `NuGet.Config` aponta somente para o feed local
`local-nuget/`, já populado com `Ledger.Contracts` e os pacotes externos.

```bash
cd infra
make pack           # empacota Ledger.Contracts -> local-nuget/
make restore-dotnet # restaura a solução do feed local
make build-dotnet   # compila a solução em Release
make test           # roda os testes unitários
```

## Subindo a stack (com Docker)

```bash
cd infra
make env            # cria infra/.env a partir de .env.example
make deps           # sobe as dependências (postgres, rabbitmq, redis, mongodb, minio)
make up             # build + sobe API e workers (perfil app)
make smoke          # valida saúde da stack
make stress         # teste de stress via JMeter
make stress-e2e     # fluxo E2E via BFF com verificação de saldo, extrato e DLQ
make dlq-list       # triagem da DLQ (replay/purge via make dlq-replay / dlq-purge)
```

Veja [`infra/README.md`](infra/README.md) para a referência completa de serviços,
variáveis de ambiente, seed e dbt.
