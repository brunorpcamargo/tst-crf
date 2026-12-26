using StackExchange.Redis;

namespace Ledger.Api.Infrastructure;

public enum IdempotencyOutcome
{
    Acquired,
    Duplicate,
    Conflict,
}

public sealed record IdempotencyAcquireResult(IdempotencyOutcome Outcome, string? ExistingOperationId = null);

public interface IIdempotencyStore
{
    Task<IdempotencyAcquireResult> TryAcquireAsync(string key, string payloadHash, string operationId, TimeSpan ttl, CancellationToken cancellationToken);
    Task ReleaseAsync(string key, string payloadHash, CancellationToken cancellationToken);
    Task OverwriteAsync(string key, string payloadHash, string operationId, TimeSpan ttl, CancellationToken cancellationToken);
}

public sealed class RedisIdempotencyStore : IIdempotencyStore
{
    private const string AcquireScript = """
        local current = redis.call('GET', KEYS[1])
        if not current then
            redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[3])
            return 'A'
        end
        local sep = string.find(current, '|', 1, true)
        local storedHash = string.sub(current, 1, sep - 1)
        if storedHash == ARGV[2] then
            return 'D:' .. string.sub(current, sep + 1)
        end
        return 'C'
        """;

    private const string ReleaseScript = """
        local current = redis.call('GET', KEYS[1])
        if not current then
            return 0
        end
        local sep = string.find(current, '|', 1, true)
        if string.sub(current, 1, sep - 1) == ARGV[1] then
            redis.call('DEL', KEYS[1])
            return 1
        end
        return 0
        """;

    private readonly IConnectionMultiplexer _redis;

    public RedisIdempotencyStore(IConnectionMultiplexer redis)
    {
        _redis = redis;
    }

    public async Task<IdempotencyAcquireResult> TryAcquireAsync(string key, string payloadHash, string operationId, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var database = _redis.GetDatabase();
        var result = await database.ScriptEvaluateAsync(
            AcquireScript,
            keys: [BuildKey(key)],
            values: [$"{payloadHash}|{operationId}", payloadHash, (long)Math.Max(1, ttl.TotalMilliseconds)]).ConfigureAwait(false);

        var text = (string?)result;
        if (string.Equals(text, "A", StringComparison.Ordinal))
        {
            return new IdempotencyAcquireResult(IdempotencyOutcome.Acquired);
        }

        if (text is not null && text.StartsWith("D:", StringComparison.Ordinal))
        {
            return new IdempotencyAcquireResult(IdempotencyOutcome.Duplicate, text[2..]);
        }

        return new IdempotencyAcquireResult(IdempotencyOutcome.Conflict);
    }

    public async Task ReleaseAsync(string key, string payloadHash, CancellationToken cancellationToken)
    {
        var database = _redis.GetDatabase();
        await database.ScriptEvaluateAsync(ReleaseScript, keys: [BuildKey(key)], values: [payloadHash]).ConfigureAwait(false);
    }

    public async Task OverwriteAsync(string key, string payloadHash, string operationId, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var database = _redis.GetDatabase();
        await database.StringSetAsync(BuildKey(key), $"{payloadHash}|{operationId}", ttl).ConfigureAwait(false);
    }

    private static RedisKey BuildKey(string key) => $"ledger:idem:{key}";
}
