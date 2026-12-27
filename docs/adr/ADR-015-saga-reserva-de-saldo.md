# ADR-015 — Saga de reserva de saldo em duas fases (coreografia)

- **Data:** 2026-12-26
- **Status:** Proposto
- **Decisão relacionada:** [ADR-007](../adr/ADR-007-postgresql-como-fonte-da-verdade-e-transfer-ncia-acid.md) e [ADR-010](../adr/ADR-010-extrato-no-mongodb-como-proje-o-idempotente-p-s-commit.md)

## Contexto

Além das transferências definitivas (débito + crédito atômicos), há cenários em que
é preciso **imobilizar saldo temporariamente** (hold) antes de uma liquidação futura,
com a possibilidade de **compensação** (liberação) se a liquidação não ocorrer a tempo.

O desafio original prevê "em erro, saldos não afetados ou compensados" e "extorno".
A transferência definitiva é atômica (ADR-007) e não exige compensação interna; já a
reserva introduz um estado intermediário (`Ativa`) que precisa ser resolvido entre
duas fases distribuídas no tempo: **confirmar** ou **liberar**.

## Decisão

Implementar a reserva de saldo como um **Saga interno** (não exposto ao cliente):

- Estado da conta ganha `saldo_reservado` (hold); o saldo **disponível** passa a ser
  `saldo_centavos - saldo_reservado`.
- Nova tabela `reservas` registra cada hold com ciclo de vida `Ativa → Confirmada | Liberada`
  e um prazo de expiração (`expires_at`).
- A reserva **não é exposta** via HTTP/gRPC. O BFF/API expõem apenas três operações de
  negócio — `pagamento` (débito), `transferencia` e `credito` — e o saga é acionado
  **internamente** no `worker-movimentacoes`:

  - `debito` (pagamento) → **Reservar** (hold, `saldo_reservado += valor`) → **Confirmar**
    (débito real + lançamento `DEBITO` com descritivo "Pagamento");
  - `transferencia` → **Reservar** (hold origem) → **Confirmar** (débito origem + crédito
    destino, descritivo "Transferencia");
  - `credito` → direto, sem hold (crédito `CREDITO`, descritivo "Recebimento").

- Em falha na liquidação, o hold é **liberado** (compensação, `saldo_reservado -= valor`).
- A **compensação por timeout** é disparada por um *scanner* periódico
  (`ReservaExpirationWorker`) que varre `reservas` `Ativa` vencidas e libera o hold.
- Cada passo emite o **evento de desfecho** correspondente (`ReservaEfetivada`,
  `ReservaConfirmada`, `ReservaLiberada`) na fila durável `ledger.reservas.eventos`
  (observabilidade/coreografia futura).
- A transferência/débito passam a gastar apenas o saldo **disponível**
  (`saldo_centavos - saldo_reservado`), preservando os holds ativos.

## Consequências

- A reserva e a liquidação/liberação são transações locais separadas, orquestradas
  **sincronamente no consumidor** de movimentação; cada handler é idempotente
  (entrega at-least-once).
- A liberação é uma **compensação real** (devolve o valor ao disponível), mantendo o
  livro-razão imutável: confirmar gera lançamentos de débito/crédito; liberar apenas
  desfaz o hold, sem lançamentos novos.
- O `TransferService` (crédito) e o `ReservaService.Confirmar` (débito/transferência)
  validam o disponível (`saldo - saldo_reservado`), o que altera sutilmente a semântica
  de saldo insuficiente (agora considera os holds ativos).
- Sem exposição ao cliente e sem orquestrador central: o saga é um detalhe interno do
  worker; a rastreabilidade continua por `correlationId`/`operationId`/`reservaId`.
