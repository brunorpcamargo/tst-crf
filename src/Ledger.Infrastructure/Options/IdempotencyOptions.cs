namespace Ledger.Infrastructure.Options;

public sealed class IdempotencyOptions
{
    public const string SectionName = "Idempotency";

    public int HashTtlHours { get; set; } = 1;
}
