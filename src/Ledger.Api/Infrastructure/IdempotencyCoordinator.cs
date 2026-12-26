using Ledger.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace Ledger.Api.Infrastructure;

public sealed class IdempotencyCoordinator
{
    private readonly IIdempotencyStore _store;
    private readonly IOptions<IdempotencyOptions> _options;
    private readonly ILogger<IdempotencyCoordinator> _logger;

    public IdempotencyCoordinator(IIdempotencyStore store, IOptions<IdempotencyOptions> options, ILogger<IdempotencyCoordinator> logger)
    {
        _store = store;
        _options = options;
        _logger = logger;
    }

    public TimeSpan Ttl => TimeSpan.FromHours(Math.Max(1, _options.Value.HashTtlHours));

    public async Task<IdempotencyAcquireResult> TryAcquireAsync(string key, string payloadHash, string operationId, CancellationToken cancellationToken)
    {
        try
        {
            return await _store.TryAcquireAsync(key, payloadHash, operationId, Ttl, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Cache de idempotencia indisponivel; seguindo com a garantia unica do MongoDB.");
            return new IdempotencyAcquireResult(IdempotencyOutcome.Acquired);
        }
    }

    public async Task ReleaseAsync(string key, string payloadHash, CancellationToken cancellationToken)
    {
        try
        {
            await _store.ReleaseAsync(key, payloadHash, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao liberar chave de idempotencia no cache.");
        }
    }

    public async Task OverwriteAsync(string key, string payloadHash, string operationId, CancellationToken cancellationToken)
    {
        try
        {
            await _store.OverwriteAsync(key, payloadHash, operationId, Ttl, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao atualizar chave de idempotencia no cache.");
        }
    }
}
