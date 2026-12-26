using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Outbox;
using Xunit;

namespace Ledger.UnitTests;

public sealed class OutboxBackoffTests
{
    private static ResilienceOptions.RetryOptions Retry(double multiplier = 2) =>
        new() { MaxAttempts = 3, BaseDelayMs = 200, BackoffMultiplier = multiplier };

    [Fact]
    public void First_Attempt_Uses_Base_Delay()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(200), OutboxBackoff.Calculate(1, Retry()));
    }

    [Fact]
    public void Backoff_Grows_Exponentially()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(200), OutboxBackoff.Calculate(1, Retry()));
        Assert.Equal(TimeSpan.FromMilliseconds(400), OutboxBackoff.Calculate(2, Retry()));
        Assert.Equal(TimeSpan.FromMilliseconds(800), OutboxBackoff.Calculate(3, Retry()));
    }

    [Fact]
    public void Backoff_Is_Capped_At_Ten_Minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), OutboxBackoff.Calculate(20, Retry(multiplier: 10)));
    }

    [Fact]
    public void Zero_Or_Negative_Attempts_Clamp_To_One()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(200), OutboxBackoff.Calculate(0, Retry()));
        Assert.Equal(TimeSpan.FromMilliseconds(200), OutboxBackoff.Calculate(-5, Retry()));
    }
}
