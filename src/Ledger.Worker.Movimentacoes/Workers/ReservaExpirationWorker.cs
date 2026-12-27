using System.Text;
using System.Text.Json;
using Ledger.Contracts.V1;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.RabbitMq;
using Ledger.Worker.Movimentacoes.Data;
using Microsoft.Extensions.Options;

namespace Ledger.Worker.Movimentacoes.Workers;

public sealed class ReservaExpirationWorker : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ReservaService _service;
    private readonly RabbitMqPublisher _publisher;
    private readonly IOptions<OutboxOptions> _options;
    private readonly ILogger<ReservaExpirationWorker> _logger;

    public ReservaExpirationWorker(
        ReservaService service,
        RabbitMqPublisher publisher,
        IOptions<OutboxOptions> options,
        ILogger<ReservaExpirationWorker> logger)
    {
        _service = service;
        _publisher = publisher;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(1000, _options.Value.PollIntervalMs));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var liberadas = await _service.LiberarExpiradasAsync(stoppingToken).ConfigureAwait(false);
                foreach (var reserva in liberadas)
                {
                    PublishLiberada(reserva);
                }

                if (liberadas.Count > 0)
                {
                    _logger.LogInformation("{Count} reserva(s) expirada(s) liberada(s).", liberadas.Count);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao liberar reservas expiradas; nova tentativa em {IntervalMs}ms.", interval.TotalMilliseconds);
            }

            await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
        }
    }

    private void PublishLiberada(ReservaRow reserva)
    {
        var payload = new ReservaLiberada(
            reserva.Id.ToString(),
            reserva.ContaId.ToString(),
            reserva.ValorCentavos,
            "expirada",
            reserva.CorrelationId);

        var body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var headers = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["x-correlation-id"] = Encoding.UTF8.GetBytes(reserva.CorrelationId),
        };

        _publisher.Publish(
            body,
            reserva.Id.ToString(),
            reserva.CorrelationId,
            null,
            headers,
            exchange: RabbitMqTopology.ReservaExchange,
            routingKey: RabbitMqTopology.ReservaRoutingLiberada,
            retryQueue: RabbitMqTopology.RetryQueue);
    }
}
