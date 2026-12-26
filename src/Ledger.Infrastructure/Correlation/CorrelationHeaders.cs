namespace Ledger.Infrastructure.Correlation;

public static class CorrelationHeaders
{
    public const string CorrelationId = "X-Correlation-Id";
    public const string IdempotencyKey = "X-Idempotency-Key";
    public const string TraceParent = "traceparent";
    public const string GrpcCorrelationId = "x-correlation-id";
}
