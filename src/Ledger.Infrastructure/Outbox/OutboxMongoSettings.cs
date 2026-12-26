namespace Ledger.Infrastructure.Outbox;

public sealed class OutboxMongoSettings
{
    public string Database { get; init; } = "ledger_outbox";
    public string Collection { get; init; } = "outbox";
}
