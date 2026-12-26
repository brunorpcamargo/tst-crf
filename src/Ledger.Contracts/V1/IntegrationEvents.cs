namespace Ledger.Contracts.V1;

public sealed record MovimentacaoSolicitada(
    string OperationId,
    string IdempotencyKey,
    string PayloadHash,
    string ContaOrigemId,
    string ContaDestinoId,
    long ValorCentavos,
    string CorrelationId);
