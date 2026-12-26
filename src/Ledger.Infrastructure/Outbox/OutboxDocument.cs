using MongoDB.Bson.Serialization.Attributes;

namespace Ledger.Infrastructure.Outbox;

public sealed class OutboxDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public string IdempotencyKey { get; set; } = string.Empty;
    public string PayloadHash { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string? TraceParent { get; set; }
    public string Status { get; set; } = OutboxStatus.Pending;
    public int Attempts { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime NextAttemptAtUtc { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public string? LeaseOwner { get; set; }
    public string? LastError { get; set; }
    public string ContaOrigemId { get; set; } = string.Empty;
    public string ContaDestinoId { get; set; } = string.Empty;
    public long ValorCentavos { get; set; }
}
