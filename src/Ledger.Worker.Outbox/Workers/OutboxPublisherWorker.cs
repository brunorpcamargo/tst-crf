using System.Text;
using System.Text.Json;
using Ledger.Contracts.V1;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Outbox;
using Ledger.Infrastructure.RabbitMq;
using Microsoft.Extensions.Options;

namespace Ledger.Worker.Outbox.Workers;

public sealed class OutboxPublisherWorker : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IOutboxStore _store;
    private readonly RabbitMqPublisher _publisher;
    private readonly IOptions<OutboxOptions> _outboxOptions;
    private readonly IOptions<ResilienceOptions> _resilienceOptions;
    private readonly ILogger<OutboxPublisherWorker> _logger;

    public OutboxPublisherWorker(
        IOutboxStore store,
        RabbitMqPublisher publisher,
        IOptions<OutboxOptions> outboxOptions,
        IOptions<ResilienceOptions> resilienceOptions,
        ILogger<OutboxPublisherWorker> logger)
    {
        _store = store;
        _publisher = publisher;
        _outboxOptions = outboxOptions;
        _resilienceOptions = resilienceOptions;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _outboxOptions.Value;
        var retryOptions = _resilienceOptions.Value.Retry;
        var leaseDuration = TimeSpan.FromSeconds(Math.Max(30, _resilienceOptions.Value.TimeoutSeconds * Math.Max(1, retryOptions.MaxAttempts) + 5));
        var leaseOwner = $"{Environment.MachineName}-{Environment.ProcessId}-{Guid.CreateVersion7():N}";

        await _store.EnsureIndexesAsync(stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = 0;
                while (processed < Math.Max(1, options.BatchSize) && !stoppingToken.IsCancellationRequested)
                {
                    var document = await _store.ClaimNextAsync(leaseOwner, leaseDuration, stoppingToken).ConfigureAwait(false);
                    if (document is null)
                    {
                        break;
                    }

                    processed++;
                    await HandleClaimedAsync(document, leaseOwner, retryOptions, stoppingToken).ConfigureAwait(false);
                }

                if (processed == 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(50, options.PollIntervalMs)), stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha no ciclo de publicacao da outbox; nova tentativa apos {PollIntervalMs}ms.", options.PollIntervalMs);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(100, options.PollIntervalMs)), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClaimedAsync(
        OutboxDocument document,
        string leaseOwner,
        ResilienceOptions.RetryOptions retryOptions,
        CancellationToken cancellationToken)
    {
        var options = _outboxOptions.Value;

        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["operationId"] = document.Id,
            ["correlationId"] = document.CorrelationId,
            ["attempt"] = document.Attempts,
            ["workerRole"] = "outbox",
        }))
        {
            if (document.Attempts > options.MaxAttempts)
            {
                _logger.LogError("Outbox excedeu o maximo de tentativas apos recuperar lease.");
                await _store.MarkFailedAsync(document.Id, leaseOwner, "Maximo de tentativas excedido apos recuperar lease.", cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                var (body, exchange, routingKey) = BuildPayload(document);
                var headers = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["x-correlation-id"] = Encoding.UTF8.GetBytes(document.CorrelationId),
                    ["x-idempotency-key"] = Encoding.UTF8.GetBytes(document.IdempotencyKey),
                    ["x-payload-hash"] = Encoding.UTF8.GetBytes(document.PayloadHash),
                    ["x-attempt"] = Encoding.UTF8.GetBytes(document.Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ["x-message-type"] = Encoding.UTF8.GetBytes(document.Tipo),
                };

                _publisher.Publish(
                    body,
                    document.Id,
                    document.CorrelationId,
                    document.TraceParent,
                    headers,
                    exchange: exchange,
                    routingKey: routingKey,
                    retryQueue: RabbitMqTopology.RetryQueue);
                await _store.MarkPublishedAsync(document.Id, leaseOwner, DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Evento {Tipo} publicado no RabbitMQ.", document.Tipo);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Falha ao publicar evento; aplicando backoff.");
                var error = $"{ex.GetType().Name}: {ex.Message}";
                if (document.Attempts >= options.MaxAttempts)
                {
                    await _store.MarkFailedAsync(document.Id, leaseOwner, error, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var delay = OutboxBackoff.Calculate(document.Attempts, retryOptions);
                    await _store.MarkRetryAsync(document.Id, leaseOwner, error, DateTime.UtcNow.Add(delay), cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private static (byte[] Body, string Exchange, string RoutingKey) BuildPayload(OutboxDocument document)
    {
        return (
            JsonSerializer.SerializeToUtf8Bytes(new MovimentacaoSolicitada(
                document.Id,
                document.IdempotencyKey,
                document.PayloadHash,
                document.TipoMovimentacao,
                NullIfEmpty(document.ContaOrigemId),
                NullIfEmpty(document.ContaDestinoId),
                document.ValorCentavos,
                document.CorrelationId)),
            RabbitMqTopology.Exchange,
            RabbitMqTopology.RoutingKey);
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
