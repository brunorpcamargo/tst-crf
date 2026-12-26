namespace Ledger.Infrastructure.Outbox;

public static class OutboxStatus
{
    public const string Pending = "Pending";
    public const string Publishing = "Publishing";
    public const string Published = "Published";
    public const string Retry = "Retry";
    public const string Failed = "Failed";
}
