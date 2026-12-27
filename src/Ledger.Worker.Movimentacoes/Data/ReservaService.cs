using System.Data;
using Dapper;
using Ledger.Contracts.V1;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Resilience;
using Microsoft.Extensions.Options;
using Npgsql;
using Polly;

namespace Ledger.Worker.Movimentacoes.Data;

public enum ReservaOutcomeKind
{
    Efetivada,
    JaEfetivada,
    Confirmada,
    JaConfirmada,
    Liberada,
    JaLiberada,
    SaldoInsuficiente,
    ContaNaoEncontrada,
    ReservaNaoEncontrada,
    EstadoInvalido,
    InvalidMessage,
    Conflict,
}

public sealed record ReservaOutcome(ReservaOutcomeKind Kind, string? ErrorCode = null);

public sealed class ReservaService
{
    private const string StatusAtiva = "Ativa";
    private const string StatusConfirmada = "Confirmada";
    private const string StatusLiberada = "Liberada";

    private readonly NpgsqlDataSource _dataSource;
    private readonly ResiliencePipeline _pipeline;

    public ReservaService(NpgsqlDataSource dataSource, ResiliencePipelineFactory pipelineFactory, IOptions<ResilienceOptions> options)
    {
        _dataSource = dataSource;
        _pipeline = pipelineFactory.For("postgres-reservas", options.Value);
    }

    public async Task<ReservaOutcome> ReservarAsync(ReservaSolicitada message, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token => await ReservarCoreAsync(message, token).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ReservaOutcome> ConfirmarAsync(ReservaConfirmar message, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token => await ConfirmarCoreAsync(message, token).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ReservaOutcome> LiberarAsync(ReservaLiberar message, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token => await LiberarCoreAsync(message, token).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReservaRow>> LiberarExpiradasAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        var expired = (await connection.QueryAsync<ReservaRow>(
            """
            SELECT id, conta_id, valor_centavos, status, idempotency_key, correlation_id, motivo, tipo, conta_destino_id,
                   created_at, confirmed_at, released_at, expires_at
            FROM reservas
            WHERE status = 'Ativa' AND expires_at <= now()
            FOR UPDATE SKIP LOCKED
            """,
            transaction: transaction).ConfigureAwait(false)).ToList();

        var liberadas = new List<ReservaRow>(expired.Count);
        foreach (var reserva in expired)
        {
            await connection.ExecuteAsync(
                "UPDATE accounts SET saldo_reservado = saldo_reservado - @ValorCentavos WHERE id = @ContaId",
                new { reserva.ValorCentavos, reserva.ContaId },
                transaction).ConfigureAwait(false);

            await connection.ExecuteAsync(
                """
                UPDATE reservas
                SET status = 'Liberada', motivo = 'expirada', released_at = now()
                WHERE id = @Id
                """,
                new { reserva.Id },
                transaction).ConfigureAwait(false);

            liberadas.Add(reserva);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return liberadas;
    }

    public async Task<ReservaRow?> GetReservaAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<ReservaRow>(
            """
            SELECT id, conta_id, valor_centavos, status, idempotency_key, correlation_id, motivo, tipo, conta_destino_id,
                   created_at, confirmed_at, released_at, expires_at
            FROM reservas
            WHERE id = @Id
            """,
            new { Id = id }).ConfigureAwait(false);
    }

    private async Task<ReservaOutcome> ReservarCoreAsync(ReservaSolicitada message, CancellationToken cancellationToken)
    {
        var tipo = string.IsNullOrWhiteSpace(message.Tipo) ? MovimentacaoTipo.Debito : message.Tipo;

        if (!Guid.TryParse(message.ReservaId, out var reservaId) ||
            !Guid.TryParse(message.ContaId, out var contaId) ||
            reservaId == Guid.Empty ||
            contaId == Guid.Empty ||
            message.ValorCentavos <= 0 ||
            string.IsNullOrWhiteSpace(message.IdempotencyKey) ||
            string.IsNullOrWhiteSpace(message.PayloadHash))
        {
            return new ReservaOutcome(ReservaOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
        }

        Guid? destinoId = null;
        if (tipo == MovimentacaoTipo.Transferencia)
        {
            if (!Guid.TryParse(message.ContaDestinoId, out var d) || d == Guid.Empty || d == contaId)
            {
                return new ReservaOutcome(ReservaOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
            }

            destinoId = d;
        }
        else if (tipo != MovimentacaoTipo.Debito)
        {
            return new ReservaOutcome(ReservaOutcomeKind.InvalidMessage, "TIPO_INVALIDO");
        }

        var computedHash = PayloadHash.ComputeReserva(message);
        if (!string.Equals(computedHash, message.PayloadHash, StringComparison.Ordinal))
        {
            return new ReservaOutcome(ReservaOutcomeKind.InvalidMessage, "HASH_INVALIDO");
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        var account = await connection.QuerySingleOrDefaultAsync<AccountRow>(
            """
            SELECT id, nome, saldo_centavos, saldo_reservado, created_at
            FROM accounts
            WHERE id = @ContaId
            FOR UPDATE
            """,
            new { ContaId = contaId },
            transaction).ConfigureAwait(false);

        if (account is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.ContaNaoEncontrada, "CONTA_NAO_ENCONTRADA");
        }

        if (account.SaldoCentavos - account.SaldoReservado < message.ValorCentavos)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.SaldoInsuficiente, "SALDO_INSUFICIENTE");
        }

        var inserted = await connection.ExecuteAsync(
            """
            INSERT INTO reservas (id, conta_id, valor_centavos, status, idempotency_key, correlation_id, tipo, conta_destino_id, expires_at)
            VALUES (@Id, @ContaId, @ValorCentavos, 'Ativa', @IdempotencyKey, @CorrelationId, @Tipo, @ContaDestinoId, @ExpiresAt)
            ON CONFLICT (idempotency_key) DO NOTHING
            """,
            new
            {
                Id = reservaId,
                ContaId = contaId,
                message.ValorCentavos,
                message.IdempotencyKey,
                message.CorrelationId,
                Tipo = tipo,
                ContaDestinoId = destinoId,
                ExpiresAt = message.ExpiresAtUtc,
            },
            transaction).ConfigureAwait(false);

        if (inserted == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.JaEfetivada);
        }

        await connection.ExecuteAsync(
            """
            UPDATE accounts
            SET saldo_reservado = saldo_reservado + @ValorCentavos
            WHERE id = @ContaId
            """,
            new { message.ValorCentavos, ContaId = contaId },
            transaction).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ReservaOutcome(ReservaOutcomeKind.Efetivada);
    }

    private async Task<ReservaOutcome> ConfirmarCoreAsync(ReservaConfirmar message, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(message.ReservaId, out var reservaId) || reservaId == Guid.Empty ||
            string.IsNullOrWhiteSpace(message.IdempotencyKey))
        {
            return new ReservaOutcome(ReservaOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        var reserva = await connection.QuerySingleOrDefaultAsync<ReservaRow>(
            """
            SELECT id, conta_id, valor_centavos, status, idempotency_key, correlation_id, motivo, tipo, conta_destino_id,
                   created_at, confirmed_at, released_at, expires_at
            FROM reservas
            WHERE id = @Id
            FOR UPDATE
            """,
            new { Id = reservaId },
            transaction).ConfigureAwait(false);

        if (reserva is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.ReservaNaoEncontrada, "RESERVA_NAO_ENCONTRADA");
        }

        if (reserva.Status == StatusConfirmada)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.JaConfirmada);
        }

        if (reserva.Status != StatusAtiva)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.EstadoInvalido, "RESERVA_NAO_ATIVA");
        }

        var isTransferencia = reserva.Tipo == MovimentacaoTipo.Transferencia;
        var destinoId = isTransferencia ? reserva.ContaDestinoId : null;

        var accountIds = new List<Guid> { reserva.ContaId };
        if (destinoId.HasValue)
        {
            accountIds.Add(destinoId.Value);
        }

        accountIds = accountIds.Distinct().OrderBy(static id => id).ToList();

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

        if (accounts.Count != accountIds.Count)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.ContaNaoEncontrada, "CONTA_NAO_ENCONTRADA");
        }

        var now = DateTime.UtcNow;

        // Débito da origem (liquida o hold).
        var origemSaldoApos = await connection.QuerySingleAsync<long>(
            """
            UPDATE accounts
            SET saldo_centavos = saldo_centavos - @ValorCentavos,
                saldo_reservado = saldo_reservado - @ValorCentavos
            WHERE id = @ContaId
            RETURNING saldo_centavos
            """,
            new { reserva.ValorCentavos, reserva.ContaId },
            transaction).ConfigureAwait(false);

        var descritivo = MovimentacaoTipo.Descritivo(reserva.Tipo);
        var entries = new List<(Guid Id, Guid AccountId, Guid ParceiroId, string Tipo, long SaldoApos)>
        {
            (Guid.CreateVersion7(), reserva.ContaId, destinoId ?? reserva.ContaId, "DEBITO", origemSaldoApos),
        };

        if (destinoId.HasValue)
        {
            var destinoSaldoApos = await connection.QuerySingleAsync<long>(
                """
                UPDATE accounts
                SET saldo_centavos = saldo_centavos + @ValorCentavos
                WHERE id = @ContaId
                RETURNING saldo_centavos
                """,
                new { reserva.ValorCentavos, ContaId = destinoId.Value },
                transaction).ConfigureAwait(false);

            entries.Add((Guid.CreateVersion7(), destinoId.Value, reserva.ContaId, "CREDITO", destinoSaldoApos));
        }

        var operationId = reservaId;
        await connection.ExecuteAsync(
            """
            INSERT INTO operations
                (id, idempotency_key, payload_hash, status, correlation_id, tipo, conta_origem_id, conta_destino_id, valor_centavos, processed_at)
            VALUES
                (@Id, @IdempotencyKey, @PayloadHash, 'Completed', @CorrelationId, @Tipo, @ContaOrigemId, @ContaDestinoId, @ValorCentavos, @ProcessedAt)
            ON CONFLICT (idempotency_key) DO NOTHING
            """,
            new
            {
                Id = operationId,
                IdempotencyKey = $"reserva-confirmar:{reservaId}",
                PayloadHash = PayloadHash.ComputeReserva(reserva.ContaId.ToString(), reserva.ValorCentavos),
                reserva.CorrelationId,
                Tipo = reserva.Tipo,
                ContaOrigemId = reserva.ContaId,
                ContaDestinoId = destinoId,
                reserva.ValorCentavos,
                ProcessedAt = now,
            },
            transaction).ConfigureAwait(false);

        var entryRows = entries.Select(e => new
        {
            e.Id,
            OperationId = operationId,
            AccountId = e.AccountId,
            ParceiroContaId = e.ParceiroId,
            Tipo = e.Tipo,
            Descritivo = descritivo,
            ValorCentavos = reserva.ValorCentavos,
            SaldoAposCentavos = e.SaldoApos,
            CorrelationId = reserva.CorrelationId,
            CreatedAt = now,
        }).ToList();

        await connection.ExecuteAsync(
            """
            INSERT INTO ledger_entries
                (id, operation_id, account_id, parceiro_conta_id, tipo, descritivo, valor_centavos, saldo_apos_centavos, correlation_id, created_at)
            VALUES
                (@Id, @OperationId, @AccountId, @ParceiroContaId, @Tipo, @Descritivo, @ValorCentavos, @SaldoAposCentavos, @CorrelationId, @CreatedAt)
            """,
            entryRows,
            transaction).ConfigureAwait(false);

        await connection.ExecuteAsync(
            "INSERT INTO pending_extrato_projection (entry_id) VALUES (@EntryId)",
            entries.Select(e => new { EntryId = e.Id }),
            transaction).ConfigureAwait(false);

        await connection.ExecuteAsync(
            """
            UPDATE reservas
            SET status = 'Confirmada', confirmed_at = @Now
            WHERE id = @Id
            """,
            new { Id = reservaId, Now = now },
            transaction).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ReservaOutcome(ReservaOutcomeKind.Confirmada);
    }

    private async Task<ReservaOutcome> LiberarCoreAsync(ReservaLiberar message, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(message.ReservaId, out var reservaId) || reservaId == Guid.Empty ||
            string.IsNullOrWhiteSpace(message.IdempotencyKey))
        {
            return new ReservaOutcome(ReservaOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        var reserva = await connection.QuerySingleOrDefaultAsync<ReservaRow>(
            """
            SELECT id, conta_id, valor_centavos, status, idempotency_key, correlation_id, motivo, tipo, conta_destino_id,
                   created_at, confirmed_at, released_at, expires_at
            FROM reservas
            WHERE id = @Id
            FOR UPDATE
            """,
            new { Id = reservaId },
            transaction).ConfigureAwait(false);

        if (reserva is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.ReservaNaoEncontrada, "RESERVA_NAO_ENCONTRADA");
        }

        if (reserva.Status == StatusLiberada)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.JaLiberada);
        }

        if (reserva.Status != StatusAtiva)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ReservaOutcome(ReservaOutcomeKind.EstadoInvalido, "RESERVA_NAO_ATIVA");
        }

        await connection.ExecuteAsync(
            """
            UPDATE accounts
            SET saldo_reservado = saldo_reservado - @ValorCentavos
            WHERE id = @ContaId
            """,
            new { reserva.ValorCentavos, reserva.ContaId },
            transaction).ConfigureAwait(false);

        await connection.ExecuteAsync(
            """
            UPDATE reservas
            SET status = 'Liberada', motivo = @Motivo, released_at = @Now
            WHERE id = @Id
            """,
            new { Id = reservaId, Motivo = message.Motivo, Now = DateTime.UtcNow },
            transaction).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ReservaOutcome(ReservaOutcomeKind.Liberada);
    }
}
