using MongoDB.Driver;

namespace Ledger.Infrastructure.Outbox;

public sealed class MongoOutboxStore : IOutboxStore
{
    private readonly IMongoCollection<OutboxDocument> _collection;

    public MongoOutboxStore(IMongoClient client, OutboxMongoSettings settings)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(settings);
        _collection = client.GetDatabase(settings.Database).GetCollection<OutboxDocument>(settings.Collection);
    }

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken)
    {
        var uniqueKey = new CreateIndexModel<OutboxDocument>(
            Builders<OutboxDocument>.IndexKeys.Ascending(static x => x.IdempotencyKey),
            new CreateIndexOptions { Unique = true, Name = "ux_outbox_idempotency_key" });

        var pending = new CreateIndexModel<OutboxDocument>(
            Builders<OutboxDocument>.IndexKeys
                .Ascending(static x => x.Status)
                .Ascending(static x => x.NextAttemptAtUtc),
            new CreateIndexOptions { Name = "ix_outbox_status_next_attempt" });

        await _collection.Indexes.CreateManyAsync([uniqueKey, pending], cancellationToken).ConfigureAwait(false);
    }

    public async Task<OutboxAddResult> AddAsync(OutboxDocument document, CancellationToken cancellationToken)
    {
        try
        {
            await _collection.InsertOneAsync(document, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new OutboxAddResult(true, document);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            var existing = await GetByIdempotencyKeyAsync(document.IdempotencyKey, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Outbox duplicate key detected but existing document was not found.", ex);
            return new OutboxAddResult(false, existing);
        }
    }

    public async Task<OutboxDocument?> GetByIdAsync(string id, CancellationToken cancellationToken)
    {
        var filter = Builders<OutboxDocument>.Filter.Eq(static x => x.Id, id);
        return await _collection.Find(filter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<OutboxDocument?> GetByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        var filter = Builders<OutboxDocument>.Filter.Eq(static x => x.IdempotencyKey, idempotencyKey);
        return await _collection.Find(filter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<OutboxDocument?> ClaimNextAsync(string leaseOwner, TimeSpan leaseDuration, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var claimableStatus = Builders<OutboxDocument>.Filter.In(
            static x => x.Status,
            [OutboxStatus.Pending, OutboxStatus.Retry]);

        var filter = Builders<OutboxDocument>.Filter.Or(
            Builders<OutboxDocument>.Filter.And(
                claimableStatus,
                Builders<OutboxDocument>.Filter.Lte(static x => x.NextAttemptAtUtc, now)),
            Builders<OutboxDocument>.Filter.And(
                Builders<OutboxDocument>.Filter.Eq(static x => x.Status, OutboxStatus.Publishing),
                Builders<OutboxDocument>.Filter.Lte(static x => x.LeaseExpiresAtUtc, now)));

        var update = Builders<OutboxDocument>.Update
            .Set(static x => x.Status, OutboxStatus.Publishing)
            .Set(static x => x.LeaseOwner, leaseOwner)
            .Set(static x => x.LeaseExpiresAtUtc, now.Add(leaseDuration))
            .Inc(static x => x.Attempts, 1)
            .Set(static x => x.LastError, null);

        var options = new FindOneAndUpdateOptions<OutboxDocument>
        {
            Sort = Builders<OutboxDocument>.Sort.Ascending(static x => x.NextAttemptAtUtc),
            ReturnDocument = ReturnDocument.After,
        };

        return await _collection.FindOneAndUpdateAsync(filter, update, options, cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkPublishedAsync(string id, string leaseOwner, DateTime publishedAtUtc, CancellationToken cancellationToken)
    {
        var filter = Builders<OutboxDocument>.Filter.And(
            Builders<OutboxDocument>.Filter.Eq(static x => x.Id, id),
            Builders<OutboxDocument>.Filter.Eq(static x => x.LeaseOwner, leaseOwner),
            Builders<OutboxDocument>.Filter.Eq(static x => x.Status, OutboxStatus.Publishing));

        var update = Builders<OutboxDocument>.Update
            .Set(static x => x.Status, OutboxStatus.Published)
            .Set(static x => x.PublishedAtUtc, publishedAtUtc)
            .Unset(static x => x.LeaseOwner)
            .Unset(static x => x.LeaseExpiresAtUtc)
            .Set(static x => x.LastError, null);

        await _collection.UpdateOneAsync(filter, update, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkRetryAsync(string id, string leaseOwner, string error, DateTime nextAttemptAtUtc, CancellationToken cancellationToken)
    {
        var filter = Builders<OutboxDocument>.Filter.And(
            Builders<OutboxDocument>.Filter.Eq(static x => x.Id, id),
            Builders<OutboxDocument>.Filter.Eq(static x => x.LeaseOwner, leaseOwner));

        var update = Builders<OutboxDocument>.Update
            .Set(static x => x.Status, OutboxStatus.Retry)
            .Set(static x => x.NextAttemptAtUtc, nextAttemptAtUtc)
            .Set(static x => x.LastError, Truncate(error))
            .Unset(static x => x.LeaseOwner)
            .Unset(static x => x.LeaseExpiresAtUtc);

        await _collection.UpdateOneAsync(filter, update, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkFailedAsync(string id, string leaseOwner, string error, CancellationToken cancellationToken)
    {
        var filter = Builders<OutboxDocument>.Filter.And(
            Builders<OutboxDocument>.Filter.Eq(static x => x.Id, id),
            Builders<OutboxDocument>.Filter.Eq(static x => x.LeaseOwner, leaseOwner));

        var update = Builders<OutboxDocument>.Update
            .Set(static x => x.Status, OutboxStatus.Failed)
            .Set(static x => x.LastError, Truncate(error))
            .Unset(static x => x.LeaseOwner)
            .Unset(static x => x.LeaseExpiresAtUtc);

        await _collection.UpdateOneAsync(filter, update, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string Truncate(string value) => value.Length <= 1000 ? value : value[..1000];
}
