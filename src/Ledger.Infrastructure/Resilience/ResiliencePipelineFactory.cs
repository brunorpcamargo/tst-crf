using System.Collections.Concurrent;
using Ledger.Infrastructure.Options;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;

namespace Ledger.Infrastructure.Resilience;

public sealed class ResiliencePipelineFactory
{
    private readonly ConcurrentDictionary<string, ResiliencePipeline> _pipelines = new(StringComparer.Ordinal);

    public ResiliencePipeline For(string dependency, ResilienceOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dependency);
        ArgumentNullException.ThrowIfNull(options);
        return _pipelines.GetOrAdd(dependency, _ => Build(options));
    }

    public static ResiliencePipeline Build(ResilienceOptions options)
    {
        var builder = new ResiliencePipelineBuilder();

        builder.AddTimeout(TimeSpan.FromSeconds(options.TimeoutSeconds));

        builder.AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = Math.Max(0, options.Retry.MaxAttempts - 1),
            Delay = TimeSpan.FromMilliseconds(options.Retry.BaseDelayMs),
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            ShouldHandle = new PredicateBuilder().Handle<Exception>(static ex => ex is not OperationCanceledException),
        });

        var samplingSeconds = Math.Max(30, options.CircuitBreaker.BreakDurationSeconds);
        builder.AddCircuitBreaker(new CircuitBreakerStrategyOptions
        {
            FailureRatio = options.CircuitBreaker.FailureRatio,
            MinimumThroughput = options.CircuitBreaker.MinimumThroughput,
            SamplingDuration = TimeSpan.FromSeconds(samplingSeconds),
            BreakDuration = TimeSpan.FromSeconds(options.CircuitBreaker.BreakDurationSeconds),
            ShouldHandle = new PredicateBuilder().Handle<Exception>(static ex => ex is not OperationCanceledException),
        });

        return builder.Build();
    }
}
