namespace Ledger.Worker.Movimentacoes.Data;

public sealed class AccountRow
{
    public Guid Id { get; set; }
    public string Nome { get; set; } = string.Empty;
    public long SaldoCentavos { get; set; }
    public long SaldoReservado { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class ReservaRow
{
    public Guid Id { get; set; }
    public Guid ContaId { get; set; }
    public long ValorCentavos { get; set; }
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string? Motivo { get; set; }
    public string Tipo { get; set; } = string.Empty;
    public Guid? ContaDestinoId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public sealed class PendingExtratoRow
{
    public Guid EntryId { get; set; }
    public int Attempts { get; set; }
    public Guid AccountId { get; set; }
    public Guid OperationId { get; set; }
    public string CorrelationId { get; set; } = string.Empty;
    public string Tipo { get; set; } = string.Empty;
    public string Descritivo { get; set; } = string.Empty;
    public long ValorCentavos { get; set; }
    public long SaldoAposCentavos { get; set; }
    public Guid ParceiroContaId { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class OperationRow
{
    public Guid Id { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PayloadHash { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public string Tipo { get; set; } = string.Empty;
    public Guid? ContaOrigemId { get; set; }
    public Guid? ContaDestinoId { get; set; }
    public long ValorCentavos { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
}
