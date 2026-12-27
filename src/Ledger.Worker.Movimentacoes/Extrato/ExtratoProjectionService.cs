using System.Globalization;
using Dapper;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Outbox;
using Ledger.Worker.Movimentacoes.Data;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Ledger.Worker.Movimentacoes.Extrato;

public sealed class ExtratoProjectionService
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly MongoExtratoStore _store;
    private readonly IOptions<OutboxOptions> _outboxOptions;
    private readonly IOptions<ResilienceOptions> _resilienceOptions;
    private readonly ILogger<ExtratoProjectionService> _logger;

    public ExtratoProjectionService(
        NpgsqlDataSource dataSource,
        MongoExtratoStore store,
        IOptions<OutboxOptions> outboxOptions,
        IOptions<ResilienceOptions> resilienceOptions,
        ILogger<ExtratoProjectionService> logger)
    {
        _dataSource = dataSource;
        _store = store;
        _outboxOptions = outboxOptions;
        _resilienceOptions = resilienceOptions;
        _logger = logger;
    }

    public async Task<int> ProcessPendingAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var pending = (await connection.QueryAsync<PendingExtratoRow>(
            """
            SELECT p.entry_id, p.attempts, l.account_id, l.operation_id, l.correlation_id,
                   l.tipo, l.descritivo, l.valor_centavos, l.saldo_apos_centavos, l.parceiro_conta_id, l.created_at
            FROM pending_extrato_projection p
            JOIN ledger_entries l ON l.id = p.entry_id
            WHERE p.sent_at IS NULL
              AND (p.next_attempt_at IS NULL OR p.next_attempt_at <= now())
            ORDER BY l.created_at
            LIMIT @BatchSize
            """,
            new { BatchSize = Math.Max(1, _outboxOptions.Value.BatchSize) }).ConfigureAwait(false)).ToList();

        var sent = 0;
        foreach (var row in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await _store.UpsertAsync(Map(row), cancellationToken).ConfigureAwait(false);
                await connection.ExecuteAsync(
                    """
                    UPDATE pending_extrato_projection
                    SET sent_at = now(), attempts = attempts + 1
                    WHERE entry_id = @EntryId
                    """,
                    new { row.EntryId }).ConfigureAwait(false);
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var attempts = row.Attempts + 1;
                var delay = OutboxBackoff.Calculate(attempts, _resilienceOptions.Value.Retry);
                await connection.ExecuteAsync(
                    """
                    UPDATE pending_extrato_projection
                    SET attempts = @Attempts, next_attempt_at = @NextAttemptAt
                    WHERE entry_id = @EntryId
                    """,
                    new { row.EntryId, Attempts = attempts, NextAttemptAt = DateTime.UtcNow.Add(delay) }).ConfigureAwait(false);
                _logger.LogWarning(
                    ex,
                    "Falha ao projetar extrato {EntryId}; tentativa {Attempt} reagendada para {DelayMs}ms.",
                    row.EntryId,
                    attempts,
                    delay.TotalMilliseconds);
            }
        }

        return sent;
    }

    private static ExtratoDocument Map(PendingExtratoRow row)
    {
        var dataHora = DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc);
        return new ExtratoDocument
        {
            Id = row.EntryId.ToString(),
            ContaId = row.AccountId.ToString(),
            OperationId = row.OperationId.ToString(),
            CorrelationId = row.CorrelationId,
            Tipo = row.Tipo,
            Descritivo = row.Descritivo,
            ValorCentavos = row.ValorCentavos,
            SaldoAposCentavos = row.SaldoAposCentavos,
            ParceiroContaId = row.ParceiroContaId.ToString(),
            DataHoraUtc = dataHora,
            MesReferencia = dataHora.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        };
    }
}
