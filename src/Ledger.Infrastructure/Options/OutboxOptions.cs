namespace Ledger.Infrastructure.Options;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    public int BatchSize { get; set; } = 50;
    public int PollIntervalMs { get; set; } = 1000;
    public int MaxAttempts { get; set; } = 10;
}
