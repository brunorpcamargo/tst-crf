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
        if (!Guid.TryParse(message.OperationId, out var operationId) ||
            !Guid.TryParse(message.ContaOrigemId, out var origemId) ||
            !Guid.TryParse(message.ContaDestinoId, out var destinoId) ||
            operationId == Guid.Empty ||
            origemId == Guid.Empty ||
            destinoId == Guid.Empty ||
            origemId == destinoId ||
            message.ValorCentavos <= 0 ||
            string.IsNullOrWhiteSpace(message.IdempotencyKey) ||
            string.IsNullOrWhiteSpace(message.PayloadHash))
        {
            return new TransferOutcome(TransferOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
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
                (id, idempotency_key, payload_hash, status, correlation_id, conta_origem_id, conta_destino_id, valor_centavos)
            VALUES
                (@Id, @IdempotencyKey, @PayloadHash, 'Processing', @CorrelationId, @ContaOrigemId, @ContaDestinoId, @ValorCentavos)
            ON CONFLICT DO NOTHING
            """,
            new
            {
                Id = operationId,
                message.IdempotencyKey,
                message.PayloadHash,
                message.CorrelationId,
                ContaOrigemId = origemId,
                ContaDestinoId = destinoId,
                message.ValorCentavos,
            },
            transaction).ConfigureAwait(false);

        if (inserted == 0)
        {
            var existing = await connection.QuerySingleOrDefaultAsync<OperationRow>(
                """
                SELECT id, idempotency_key, payload_hash, status, correlation_id, error_code,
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

        var accountIds = new[] { origemId, destinoId }.OrderBy(static id => id).ToArray();
        var accounts = (await connection.QueryAsync<AccountRow>(
            """
            SELECT id, nome, saldo_centavos, created_at
            FROM accounts
            WHERE id = ANY(@Ids)
            ORDER BY id
            FOR UPDATE
            """,
            new { Ids = accountIds },
            transaction).ConfigureAwait(false)).ToList();

        if (accounts.Count != 2)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await RecordFailureAsync(operationId, message, "CONTA_NAO_ENCONTRADA", cancellationToken).ConfigureAwait(false);
            return new TransferOutcome(TransferOutcomeKind.BusinessFailure, "CONTA_NAO_ENCONTRADA");
        }

        var origem = accounts.Single(account => account.Id == origemId);
        if (origem.SaldoCentavos < message.ValorCentavos)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await RecordFailureAsync(operationId, message, "SALDO_INSUFICIENTE", cancellationToken).ConfigureAwait(false);
            return new TransferOutcome(TransferOutcomeKind.BusinessFailure, "SALDO_INSUFICIENTE");
        }

        var origemSaldoApos = await connection.QuerySingleAsync<long>(
            """
            UPDATE accounts
            SET saldo_centavos = saldo_centavos - @ValorCentavos
            WHERE id = @ContaOrigemId AND saldo_centavos >= @ValorCentavos
            RETURNING saldo_centavos
            """,
            new { message.ValorCentavos, ContaOrigemId = origemId },
            transaction).ConfigureAwait(false);

        var destinoSaldoApos = await connection.QuerySingleAsync<long>(
            """
            UPDATE accounts
            SET saldo_centavos = saldo_centavos + @ValorCentavos
            WHERE id = @ContaDestinoId
            RETURNING saldo_centavos
            """,
            new { message.ValorCentavos, ContaDestinoId = destinoId },
            transaction).ConfigureAwait(false);

        var now = DateTime.UtcNow;
        var debitEntryId = Guid.CreateVersion7();
        var creditEntryId = Guid.CreateVersion7();

        await connection.ExecuteAsync(
            """
            INSERT INTO ledger_entries
                (id, operation_id, account_id, parceiro_conta_id, tipo, valor_centavos, saldo_apos_centavos, correlation_id, created_at)
            VALUES
                (@Id, @OperationId, @AccountId, @ParceiroContaId, @Tipo, @ValorCentavos, @SaldoAposCentavos, @CorrelationId, @CreatedAt)
            """,
            new[]
            {
                new
                {
                    Id = debitEntryId,
                    OperationId = operationId,
                    AccountId = origemId,
                    ParceiroContaId = destinoId,
                    Tipo = "DEBITO",
                    message.ValorCentavos,
                    SaldoAposCentavos = origemSaldoApos,
                    message.CorrelationId,
                    CreatedAt = now,
                },
                new
                {
                    Id = creditEntryId,
                    OperationId = operationId,
                    AccountId = destinoId,
                    ParceiroContaId = origemId,
                    Tipo = "CREDITO",
                    message.ValorCentavos,
                    SaldoAposCentavos = destinoSaldoApos,
                    message.CorrelationId,
                    CreatedAt = now,
                },
            },
            transaction).ConfigureAwait(false);

        await connection.ExecuteAsync(
            """
            INSERT INTO pending_extrato_projection (entry_id)
            VALUES (@EntryId)
            """,
            new[] { new { EntryId = debitEntryId }, new { EntryId = creditEntryId } },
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

    private async Task RecordFailureAsync(Guid operationId, MovimentacaoSolicitada message, string errorCode, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            """
            INSERT INTO operations
                (id, idempotency_key, payload_hash, status, correlation_id, error_code,
                 conta_origem_id, conta_destino_id, valor_centavos, processed_at)
            VALUES
                (@Id, @IdempotencyKey, @PayloadHash, 'Failed', @CorrelationId, @ErrorCode,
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
                ContaOrigemId = Guid.Parse(message.ContaOrigemId),
                ContaDestinoId = Guid.Parse(message.ContaDestinoId),
                message.ValorCentavos,
                ProcessedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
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
                    SELECT id, nome, saldo_centavos, created_at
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
                    SELECT id, nome, saldo_centavos, created_at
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
                    SELECT id, idempotency_key, payload_hash, status, correlation_id, error_code,
                           conta_origem_id, conta_destino_id, valor_centavos, created_at, processed_at
                    FROM operations
                    WHERE id = @Id
                    """,
                    new { Id = id }).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }
}
