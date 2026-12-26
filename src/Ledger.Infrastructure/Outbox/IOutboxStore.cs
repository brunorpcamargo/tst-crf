namespace Ledger.Infrastructure.Outbox;

public interface IOutboxStore
{
    Task EnsureIndexesAsync(CancellationToken cancellationToken);
    Task<OutboxAddResult> AddAsync(OutboxDocument document, CancellationToken cancellationToken);
    Task<OutboxDocument?> GetByIdAsync(string id, CancellationToken cancellationToken);
    Task<OutboxDocument?> GetByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken);
    Task<OutboxDocument?> ClaimNextAsync(string leaseOwner, TimeSpan leaseDuration, CancellationToken cancellationToken);
    Task MarkPublishedAsync(string id, string leaseOwner, DateTime publishedAtUtc, CancellationToken cancellationToken);
    Task MarkRetryAsync(string id, string leaseOwner, string error, DateTime nextAttemptAtUtc, CancellationToken cancellationToken);
    Task MarkFailedAsync(string id, string leaseOwner, string error, CancellationToken cancellationToken);
}

public sealed record OutboxAddResult(bool Added, OutboxDocument Document);
