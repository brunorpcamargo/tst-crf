namespace Ledger.Infrastructure.Options;

public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    public int PermitLimitPerSecond { get; set; } = 200;
}
