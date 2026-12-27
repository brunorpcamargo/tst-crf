using System.Data;
using Dapper;
using Ledger.Contracts.V1;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Resilience;
using Microsoft.Extensions.Options;
using Npgsql;
using Polly;

namespace Ledger.Worker.Movimentacoes.Data;

public enum TransferOutcomeKind
{
    Applied,
    AlreadyProcessed,
    BusinessFailure,
    InvalidMessage,
    Conflict,
}

public sealed record TransferOutcome(TransferOutcomeKind Kind, string? ErrorCode = null);

public sealed record CreateAccountResult(bool Created, AccountRow Account);

public sealed class TransferService
{
    private sealed record LedgerEntryInsert(
        Guid Id,
        Guid OperationId,
        Guid AccountId,
        Guid ParceiroContaId,
        string Tipo,
        string Descritivo,
        long ValorCentavos,
        long SaldoAposCentavos,
        string CorrelationId,
        DateTime CreatedAt);

    private readonly NpgsqlDataSource _dataSource;
    private readonly ResiliencePipeline _pipeline;

    public TransferService(NpgsqlDataSource dataSource, ResiliencePipelineFactory pipelineFactory, IOptions<ResilienceOptions> options)
    {
        _dataSource = dataSource;
        _pipeline = pipelineFactory.For("postgres-movimentacoes", options.Value);
    }

    public async Task<TransferOutcome> ApplyAsync(MovimentacaoSolicitada message, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token => await ApplyCoreAsync(message, token).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<TransferOutcome> ApplyCoreAsync(MovimentacaoSolicitada message, CancellationToken cancellationToken)
    {
        var tipo = string.IsNullOrWhiteSpace(message.Tipo) ? MovimentacaoTipo.Transferencia : message.Tipo;

        if (!Guid.TryParse(message.OperationId, out var operationId) ||
            operationId == Guid.Empty ||
            message.ValorCentavos <= 0 ||
            string.IsNullOrWhiteSpace(message.IdempotencyKey) ||
            string.IsNullOrWhiteSpace(message.PayloadHash))
        {
            return new TransferOutcome(TransferOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
        }

        Guid? origemId = null;
        Guid? destinoId = null;
        switch (tipo)
        {
            case MovimentacaoTipo.Transferencia:
                if (!TryParseGuid(message.ContaOrigemId, out var o) || !TryParseGuid(message.ContaDestinoId, out var d) || o == d)
                {
                    return new TransferOutcome(TransferOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
                }

                origemId = o;
                destinoId = d;
                break;

            case MovimentacaoTipo.Credito:
                if (!TryParseGuid(message.ContaDestinoId, out var cd))
                {
                    return new TransferOutcome(TransferOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
                }

                destinoId = cd;
                break;

            case MovimentacaoTipo.Debito:
                if (!TryParseGuid(message.ContaOrigemId, out var co))
                {
                    return new TransferOutcome(TransferOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
                }

                origemId = co;
                break;

            default:
                return new TransferOutcome(TransferOutcomeKind.InvalidMessage, "TIPO_INVALIDO");
        }

        var computedHash = PayloadHash.Compute(message);
        if (!string.Equals(computedHash, message.PayloadHash, StringComparison.Ordinal))
        {
            return new TransferOutcome(TransferOutcomeKind.InvalidMessage, "HASH_INVALIDO");
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        var inserted = await connection.ExecuteAsync(
            """
            INSERT INTO operations
                (id, idempotency_key, payload_hash, status, correlation_id, tipo, conta_origem_id, conta_destino_id, valor_centavos)
            VALUES
                (@Id, @IdempotencyKey, @PayloadHash, 'Processing', @CorrelationId, @Tipo, @ContaOrigemId, @ContaDestinoId, @ValorCentavos)
            ON CONFLICT DO NOTHING
            """,
            new
            {
                Id = operationId,
                message.IdempotencyKey,
                message.PayloadHash,
                message.CorrelationId,
                Tipo = tipo,
                ContaOrigemId = origemId,
                ContaDestinoId = destinoId,
                message.ValorCentavos,
            },
            transaction).ConfigureAwait(false);

        if (inserted == 0)
        {
            var existing = await connection.QuerySingleOrDefaultAsync<OperationRow>(
                """
                SELECT id, idempotency_key, payload_hash, status, correlation_id, error_code, tipo,
                       conta_origem_id, conta_destino_id, valor_centavos, created_at, processed_at
                FROM operations
                WHERE id = @Id OR idempotency_key = @IdempotencyKey
                LIMIT 1
                """,
                new { Id = operationId, message.IdempotencyKey },
                transaction).ConfigureAwait(false);
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

            if (existing is null)
            {
                return new TransferOutcome(TransferOutcomeKind.InvalidMessage, "CONFLITO_OPERACAO");
            }

            if (existing.Id != operationId || !string.Equals(existing.PayloadHash, message.PayloadHash, StringComparison.Ordinal))
            {
                return new TransferOutcome(TransferOutcomeKind.Conflict, "IDEMPOTENCY_CONFLICT");
            }

            return string.Equals(existing.Status, "Failed", StringComparison.Ordinal)
                ? new TransferOutcome(TransferOutcomeKind.BusinessFailure, existing.ErrorCode)
                : new TransferOutcome(TransferOutcomeKind.AlreadyProcessed);
        }

        var accountIds = new[] { origemId, destinoId }
            .Where(static id => id.HasValue)
            .Select(static id => id!.Value)
            .Distinct()
            .OrderBy(static id => id)
            .ToArray();

        var accounts = (await connection.QueryAsync<AccountRow>(
            """
            SELECT id, nome, saldo_centavos, saldo_reservado, created_at
            FROM accounts
            WHERE id = ANY(@Ids)
            ORDER BY id
            FOR UPDATE
            """,
            new { Ids = accountIds },
            transaction).ConfigureAwait(false)).ToList();

        if (accounts.Count != accountIds.Length)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await RecordFailureAsync(operationId, message, tipo, origemId, destinoId, "CONTA_NAO_ENCONTRADA", cancellationToken).ConfigureAwait(false);
            return new TransferOutcome(TransferOutcomeKind.BusinessFailure, "CONTA_NAO_ENCONTRADA");
        }

        var now = DateTime.UtcNow;
        var entries = new List<LedgerEntryInsert>();

        if (origemId.HasValue)
        {
            var origem = accounts.Single(account => account.Id == origemId.Value);
            if (origem.SaldoCentavos - origem.SaldoReservado < message.ValorCentavos)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                await RecordFailureAsync(operationId, message, tipo, origemId, destinoId, "SALDO_INSUFICIENTE", cancellationToken).ConfigureAwait(false);
                return new TransferOutcome(TransferOutcomeKind.BusinessFailure, "SALDO_INSUFICIENTE");
            }

            var origemSaldoApos = await connection.QuerySingleAsync<long>(
                """
                UPDATE accounts
                SET saldo_centavos = saldo_centavos - @ValorCentavos
                WHERE id = @ContaId AND (saldo_centavos - saldo_reservado) >= @ValorCentavos
                RETURNING saldo_centavos
                """,
                new { message.ValorCentavos, ContaId = origemId.Value },
                transaction).ConfigureAwait(false);

            entries.Add(new LedgerEntryInsert(
                Guid.CreateVersion7(),
                operationId,
                origemId.Value,
                destinoId ?? origemId.Value,
                "DEBITO",
                MovimentacaoTipo.Descritivo(tipo),
                message.ValorCentavos,
                origemSaldoApos,
                message.CorrelationId,
                now));
        }

        if (destinoId.HasValue)
        {
            var destinoSaldoApos = await connection.QuerySingleAsync<long>(
                """
                UPDATE accounts
                SET saldo_centavos = saldo_centavos + @ValorCentavos
                WHERE id = @ContaId
                RETURNING saldo_centavos
                """,
                new { message.ValorCentavos, ContaId = destinoId.Value },
                transaction).ConfigureAwait(false);

            entries.Add(new LedgerEntryInsert(
                Guid.CreateVersion7(),
                operationId,
                destinoId.Value,
                origemId ?? destinoId.Value,
                "CREDITO",
                MovimentacaoTipo.Descritivo(tipo),
                message.ValorCentavos,
                destinoSaldoApos,
                message.CorrelationId,
                now));
        }

        await connection.ExecuteAsync(
            """
            INSERT INTO ledger_entries
                (id, operation_id, account_id, parceiro_conta_id, tipo, descritivo, valor_centavos, saldo_apos_centavos, correlation_id, created_at)
            VALUES
                (@Id, @OperationId, @AccountId, @ParceiroContaId, @Tipo, @Descritivo, @ValorCentavos, @SaldoAposCentavos, @CorrelationId, @CreatedAt)
            """,
            entries,
            transaction).ConfigureAwait(false);

        await connection.ExecuteAsync(
            """
            INSERT INTO pending_extrato_projection (entry_id)
            VALUES (@EntryId)
            """,
            entries.Select(static e => new { EntryId = e.Id }),
            transaction).ConfigureAwait(false);

        await connection.ExecuteAsync(
            """
            UPDATE operations
            SET status = 'Completed', processed_at = @ProcessedAt
            WHERE id = @Id
            """,
            new { Id = operationId, ProcessedAt = now },
            transaction).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new TransferOutcome(TransferOutcomeKind.Applied);
    }

    private async Task RecordFailureAsync(
        Guid operationId,
        MovimentacaoSolicitada message,
        string tipo,
        Guid? origemId,
        Guid? destinoId,
        string errorCode,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            """
            INSERT INTO operations
                (id, idempotency_key, payload_hash, status, correlation_id, error_code, tipo,
                 conta_origem_id, conta_destino_id, valor_centavos, processed_at)
            VALUES
                (@Id, @IdempotencyKey, @PayloadHash, 'Failed', @CorrelationId, @ErrorCode, @Tipo,
                 @ContaOrigemId, @ContaDestinoId, @ValorCentavos, @ProcessedAt)
            ON CONFLICT (idempotency_key) DO NOTHING
            """,
            new
            {
                Id = operationId,
                message.IdempotencyKey,
                message.PayloadHash,
                message.CorrelationId,
                ErrorCode = errorCode,
                Tipo = tipo,
                ContaOrigemId = origemId,
                ContaDestinoId = destinoId,
                message.ValorCentavos,
                ProcessedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
    }

    private static bool TryParseGuid(string? value, out Guid guid)
    {
        guid = Guid.Empty;
        return !string.IsNullOrWhiteSpace(value) && Guid.TryParse(value, out guid) && guid != Guid.Empty;
    }

    public async Task<CreateAccountResult> CreateAccountAsync(Guid id, string nome, long saldoInicialCentavos, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token =>
            {
                await using var connection = await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
                var inserted = await connection.ExecuteAsync(
                    """
                    INSERT INTO accounts (id, nome, saldo_centavos)
                    VALUES (@Id, @Nome, @SaldoCentavos)
                    ON CONFLICT (id) DO NOTHING
                    """,
                    new { Id = id, Nome = nome, SaldoCentavos = saldoInicialCentavos }).ConfigureAwait(false);

                var account = await connection.QuerySingleAsync<AccountRow>(
                    """
                    SELECT id, nome, saldo_centavos, saldo_reservado, created_at
                    FROM accounts
                    WHERE id = @Id
                    """,
                    new { Id = id }).ConfigureAwait(false);

                return new CreateAccountResult(inserted == 1, account);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccountRow?> GetAccountAsync(Guid id, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token =>
            {
                await using var connection = await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
                return await connection.QuerySingleOrDefaultAsync<AccountRow>(
                    """
                    SELECT id, nome, saldo_centavos, saldo_reservado, created_at
                    FROM accounts
                    WHERE id = @Id
                    """,
                    new { Id = id }).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<OperationRow?> GetOperationAsync(Guid id, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token =>
            {
                await using var connection = await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
                return await connection.QuerySingleOrDefaultAsync<OperationRow>(
                    """
                    SELECT id, idempotency_key, payload_hash, status, correlation_id, error_code, tipo,
                           conta_origem_id, conta_destino_id, valor_centavos, created_at, processed_at
                    FROM operations
                    WHERE id = @Id
                    """,
                    new { Id = id }).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }
}
