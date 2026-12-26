using Ledger.Infrastructure.Options;

namespace Ledger.Infrastructure.Outbox;

public static class OutboxBackoff
{
    public static TimeSpan Calculate(int attempt, ResilienceOptions.RetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var normalizedAttempt = Math.Max(1, attempt);
        var multiplier = Math.Pow(Math.Max(1d, options.BackoffMultiplier), normalizedAttempt - 1);
        var delayMs = Math.Max(1d, options.BaseDelayMs * multiplier);
        return TimeSpan.FromMilliseconds(Math.Min(delayMs, TimeSpan.FromMinutes(10).TotalMilliseconds));
    }
}
