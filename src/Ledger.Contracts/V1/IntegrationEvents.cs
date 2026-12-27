namespace Ledger.Contracts.V1;

public sealed record MovimentacaoSolicitada(
    string OperationId,
    string IdempotencyKey,
    string PayloadHash,
    string Tipo,
    string? ContaOrigemId,
    string? ContaDestinoId,
    long ValorCentavos,
    string CorrelationId);

// ---------------------------------------------------------------------------
// Saga de reserva de saldo (coreografia). Cada comando transita um passo do
// saga e cada evento de desfecho sinaliza o resultado do passo.
// ---------------------------------------------------------------------------

public sealed record ReservaSolicitada(
    string ReservaId,
    string ContaId,
    long ValorCentavos,
    string IdempotencyKey,
    string PayloadHash,
    string CorrelationId,
    DateTime ExpiresAtUtc,
    string Tipo,
    string? ContaDestinoId);

public sealed record ReservaConfirmar(
    string ReservaId,
    string IdempotencyKey,
    string CorrelationId);

public sealed record ReservaLiberar(
    string ReservaId,
    string Motivo,
    string IdempotencyKey,
    string CorrelationId);

public sealed record ReservaEfetivada(
    string ReservaId,
    string ContaId,
    long ValorCentavos,
    string CorrelationId);

public sealed record ReservaConfirmada(
    string ReservaId,
    string ContaId,
    long ValorCentavos,
    string CorrelationId);

public sealed record ReservaLiberada(
    string ReservaId,
    string ContaId,
    long ValorCentavos,
    string Motivo,
    string CorrelationId);
