namespace Ledger.Infrastructure.Options;

public sealed class ResilienceOptions
{
    public const string SectionName = "Resilience";

    public int TimeoutSeconds { get; set; } = 5;
    public RetryOptions Retry { get; set; } = new();
    public CircuitBreakerOptions CircuitBreaker { get; set; } = new();

    public sealed class RetryOptions
    {
        public int MaxAttempts { get; set; } = 5;
        public int BaseDelayMs { get; set; } = 1000;
        public double BackoffMultiplier { get; set; } = 2;
    }

    public sealed class CircuitBreakerOptions
    {
        public double FailureRatio { get; set; } = 0.5;
        public int MinimumThroughput { get; set; } = 20;
        public int BreakDurationSeconds { get; set; } = 30;
    }
}
