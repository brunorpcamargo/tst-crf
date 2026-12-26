using Ledger.Infrastructure.Options;
using Ledger.Worker.Movimentacoes.Extrato;
using Microsoft.Extensions.Options;

namespace Ledger.Worker.Movimentacoes.Workers;

public sealed class ExtratoProjectionWorker : BackgroundService
{
    private readonly ExtratoProjectionService _service;
    private readonly IOptions<OutboxOptions> _options;
    private readonly ILogger<ExtratoProjectionWorker> _logger;

    public ExtratoProjectionWorker(ExtratoProjectionService service, IOptions<OutboxOptions> options, ILogger<ExtratoProjectionWorker> logger)
    {
        _service = service;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(100, _options.Value.PollIntervalMs));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await _service.ProcessPendingAsync(stoppingToken).ConfigureAwait(false);
                if (processed == 0)
                {
                    await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao processar projecao de extrato; nova tentativa em {IntervalMs}ms.", interval.TotalMilliseconds);
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
        }
    }
}
