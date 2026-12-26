using MongoDB.Driver;

namespace Ledger.Worker.Movimentacoes.Extrato;

public sealed class MongoExtratoStore
{
    private readonly IMongoCollection<ExtratoDocument> _collection;

    public MongoExtratoStore(IMongoClient client, MongoExtratoSettings settings)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(settings);
        _collection = client.GetDatabase(settings.Database).GetCollection<ExtratoDocument>(settings.Collection);
    }

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken)
    {
        var accountTime = new CreateIndexModel<ExtratoDocument>(
            Builders<ExtratoDocument>.IndexKeys
                .Ascending(static x => x.ContaId)
                .Descending(static x => x.DataHoraUtc),
            new CreateIndexOptions { Name = "ix_extrato_conta_data" });

        var month = new CreateIndexModel<ExtratoDocument>(
            Builders<ExtratoDocument>.IndexKeys
                .Ascending(static x => x.MesReferencia)
                .Ascending(static x => x.DataHoraUtc),
            new CreateIndexOptions { Name = "ix_extrato_mes_data" });

        await _collection.Indexes.CreateManyAsync([accountTime, month], cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertAsync(ExtratoDocument document, CancellationToken cancellationToken)
    {
        var filter = Builders<ExtratoDocument>.Filter.Eq(static x => x.Id, document.Id);
        await _collection.ReplaceOneAsync(
            filter,
            document,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtratoDocument>> ListAsync(string contaId, string? mesReferencia, CancellationToken cancellationToken)
    {
        var filter = Builders<ExtratoDocument>.Filter.Eq(static x => x.ContaId, contaId);
        if (!string.IsNullOrWhiteSpace(mesReferencia))
        {
            filter &= Builders<ExtratoDocument>.Filter.Eq(static x => x.MesReferencia, mesReferencia);
        }

        return await _collection
            .Find(filter)
            .Sort(Builders<ExtratoDocument>.Sort.Descending(static x => x.DataHoraUtc))
            .Limit(500)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
