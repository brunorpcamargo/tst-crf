using Ledger.Infrastructure.Options;
using Xunit;

namespace Ledger.UnitTests;

public sealed class OptionsDefaultsTests
{
    [Fact]
    public void ResilienceOptions_Has_Sane_Defaults()
    {
        var options = new ResilienceOptions();
        Assert.Equal(5, options.TimeoutSeconds);
        Assert.Equal(5, options.Retry.MaxAttempts);
        Assert.Equal(1000, options.Retry.BaseDelayMs);
        Assert.Equal(2, options.Retry.BackoffMultiplier);
        Assert.Equal(0.5, options.CircuitBreaker.FailureRatio);
        Assert.Equal(20, options.CircuitBreaker.MinimumThroughput);
        Assert.Equal(30, options.CircuitBreaker.BreakDurationSeconds);
    }

    [Fact]
    public void IdempotencyOptions_HashTtlHours_Defaults_To_One()
    {
        Assert.Equal(1, new IdempotencyOptions().HashTtlHours);
    }

    [Fact]
    public void OutboxOptions_Has_Sane_Defaults()
    {
        var options = new OutboxOptions();
        Assert.Equal(50, options.BatchSize);
        Assert.Equal(1000, options.PollIntervalMs);
        Assert.Equal(10, options.MaxAttempts);
    }

    [Fact]
    public void GrpcOptions_Points_To_Internal_Worker()
    {
        var options = new GrpcOptions();
        Assert.Equal(8082, options.Port);
        Assert.Equal("http://worker-movimentacoes:8082", options.MovimentacoesAddress);
    }
}
