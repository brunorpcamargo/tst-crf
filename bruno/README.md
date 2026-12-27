# Coleção Bruno — Ledger BFF

Testes das chamadas do BFF mobile (`Ledger.Api.Bff`) para uso no
[Bruno](https://www.usebruno.com/) (cliente de API como Postman/Insomnia).

## Conteúdo

```
bruno/
├── bruno.json                 # metadados da coleção Bruno
├── bff-openapi.yaml           # spec OpenAPI 3.1 do BFF (importável)
├── environments/
│   └── Local.bru              # ambiente local (baseUrl, contas, chave, mês)
├── Health/health.bru          # GET  /health
├── Contas/
│   ├── criar-conta-a.bru      # POST /mobile/v1/clientes
│   └── criar-conta-b.bru      # POST /mobile/v1/clientes
├── Transferencias/
│   ├── criar-transferencia.bru# POST /mobile/v1/transferencias (tipo=transferencia)
│   ├── credito-recebimento.bru# POST (tipo=credito, acrescentar saldo)
│   ├── debito-pagamento.bru   # POST (tipo=debito, pagamento de boleto)
│   ├── status-transferencia.bru # GET /mobile/v1/transferencias/{id}
│   ├── transferencia-idempotente.bru # mesma chave + mesmo payload -> 202/opId
│   └── transferencia-mesma-chave-payload-diferente.bru # 202/opId original
├── Saldo/
│   ├── consultar-saldo-a.bru  # GET /mobile/v1/saldo/{contaId}
│   └── consultar-saldo-b.bru  # GET /mobile/v1/saldo/{contaId}
├── Extrato/
│   └── consultar-extrato-a.bru# GET /mobile/v1/extrato/{contaId}?mes=yyyy-MM
└── Erros/                     # cenários de erro conhecidos (400/404)
    ├── Contas/                # id inválido, nome vazio, saldo negativo
    ├── Transferencias/        # sem idempotency, conta inválida, origem=destino,
    │                          # valor inválido, status id inválido/não encontrada
    ├── Saldo/                 # conta inválida / inexistente
    └── Extrato/               # conta inválida / inexistente, mês inválido
```

## Pré-requisitos

BFF no ar na porta `8083` (e, indiretamente, o `worker-movimentacoes` via gRPC):

```bash
cd infra
make deps   # sobe as dependências
make up     # sobe API + workers + BFF (perfil app)
```

## Como usar no Bruno

1. **Abrir a coleção:** no Bruno, `Open Collection` → selecione a pasta `bruno/`.
2. **Selecionar o ambiente:** no dropdown de ambientes, escolha `Local`
   (define `baseUrl`, `contaA`, `contaB`, `idempotencyKey`, `correlationId`, `mes`).
3. **Executar em ordem** (a transferência captura o `operationId` para o status):
   1. `Health`
   2. `Criar Conta A` e `Criar Conta B`
   3. `Criar Transferência (A -> B)` → captura `operationId`
   4. `Status Transferência`
   5. `Saldo Conta A` / `Saldo Conta B`
   6. `Extrato Conta A`

## Notas de comportamento

- **Tipos de movimentação** (`tipo` no body do POST `/mobile/v1/transferencias`):
  - `transferencia` — débito origem + crédito destino (exige `contaOrigemId` e `contaDestinoId`);
  - `credito` — acrescentar saldo / recebimento de valores (exige `contaDestinoId`);
  - `debito` — remover saldo / pagamento de boleto (exige `contaOrigemId`).
  Cada lançamento no extrato carrega um `descritivo` (`Transferencia`, `Recebimento` ou `Pagamento`).
- **Idempotência:** `X-Idempotency-Key` é obrigatório no POST de transferência.
  Reenviar com a **mesma** chave retorna `202` com o mesmo `operationId` (não
  duplica); para uma nova transferência, altere `idempotencyKey` no ambiente.
  Requisições dedicadas:
  - `Transferencia Idempotente` — mesma chave + mesmo payload → `202` com o
    mesmo `operationId`.
  - `Transferencia - mesma chave, payload diferente` — no BFF, o primeiro envio
    vence e também retorna `202` com o `operationId` original. O
    `409 IDEMPOTENCY_CONFLICT` (payload divergente) existe só na API principal
    (`/api/v1/movimentacoes`), não no BFF.
- **Assíncrono:** o POST responde `202` e a transferência é processada pelo
  `worker-outbox` → `worker-movimentacoes`. O saldo/extrato só refletem após o
  processamento (consistência eventual no extrato).
- **Correlação:** `X-Correlation-Id` é opcional (o BFF gera se ausente). O valor
  é propagado até o gRPC e retornado em `correlationId` nas respostas.
- **Erros:** respostas de erro seguem o envelope `{ codigo, mensagem, correlationId }`
  (ex.: `VALIDACAO`, `CONTA_NAO_ENCONTRADA`, `MOVIMENTACAO_NAO_ENCONTRADA`, `RATE_LIMITED`).

## Cenários de erro (pasta `Erros/`)

Cada requisição em `Erros/` cobre um erro conhecido do BFF, com assertion de
status e do `codigo` no corpo:

| Requisição | Status | Código |
|---|---|---|
| Criar Conta - id invalido | 400 | `VALIDACAO` |
| Criar Conta - nome vazio | 400 | `VALIDACAO` |
| Criar Conta - saldo negativo | 400 | `VALIDACAO` |
| Transferencia - sem X-Idempotency-Key | 400 | `IDEMPOTENCY_KEY_OBRIGATORIA` |
| Transferencia - conta invalida | 400 | `VALIDACAO` |
| Transferencia - origem igual destino | 400 | `VALIDACAO` |
| Transferencia - valor invalido | 400 | `VALIDACAO` |
| Status Transferencia - id invalido | 400 | `VALIDACAO` |
| Status Transferencia - nao encontrada | 404 | `MOVIMENTACAO_NAO_ENCONTRADA` |
| Saldo - conta invalida | 400 | `VALIDACAO` |
| Saldo - conta inexistente | 404 | `CONTA_NAO_ENCONTRADA` |
| Extrato - conta invalida | 400 | `VALIDACAO` |
| Extrato - mes invalido | 400 | `VALIDACAO` |
| Extrato - conta inexistente | 404 | `CONTA_NAO_ENCONTRADA` |

> O `429 RATE_LIMITED` depende do limite global por segundo (não é determinístico
> em uma única chamada); use o teste de stress (JMeter) para exercitá-lo.

## Spec OpenAPI

O arquivo `bff-openapi.yaml` descreve os mesmos endpoints. Para importar no Bruno:
`New Collection` → `Import` → `OpenAPI Spec` → selecione `bff-openapi.yaml`
(alternativa à coleção `.bru` nativa).
