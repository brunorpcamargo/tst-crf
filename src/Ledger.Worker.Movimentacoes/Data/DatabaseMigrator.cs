using Npgsql;

namespace Ledger.Worker.Movimentacoes.Data;

public static class DatabaseMigrator
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS accounts (
            id uuid PRIMARY KEY,
            nome text NOT NULL,
            saldo_centavos bigint NOT NULL DEFAULT 0 CHECK (saldo_centavos >= 0),
            created_at timestamptz NOT NULL DEFAULT now()
        );

        CREATE TABLE IF NOT EXISTS operations (
            id uuid PRIMARY KEY,
            idempotency_key text NOT NULL UNIQUE,
            payload_hash text NOT NULL,
            status text NOT NULL,
            correlation_id text NOT NULL,
            error_code text,
            tipo text NOT NULL DEFAULT 'Transferencia' CHECK (tipo IN ('Transferencia', 'Credito', 'Debito')),
            conta_origem_id uuid,
            conta_destino_id uuid,
            valor_centavos bigint NOT NULL CHECK (valor_centavos > 0),
            created_at timestamptz NOT NULL DEFAULT now(),
            processed_at timestamptz
        );

        CREATE TABLE IF NOT EXISTS ledger_entries (
            id uuid PRIMARY KEY,
            operation_id uuid NOT NULL REFERENCES operations(id),
            account_id uuid NOT NULL REFERENCES accounts(id),
            parceiro_conta_id uuid NOT NULL,
            tipo text NOT NULL CHECK (tipo IN ('CREDITO', 'DEBITO')),
            descritivo text NOT NULL DEFAULT 'Transferencia' CHECK (descritivo IN ('Transferencia', 'Recebimento', 'Pagamento')),
            valor_centavos bigint NOT NULL CHECK (valor_centavos > 0),
            saldo_apos_centavos bigint NOT NULL,
            correlation_id text NOT NULL,
            created_at timestamptz NOT NULL DEFAULT now(),
            UNIQUE (operation_id, account_id, tipo)
        );

        CREATE TABLE IF NOT EXISTS pending_extrato_projection (
            entry_id uuid PRIMARY KEY REFERENCES ledger_entries(id),
            attempts integer NOT NULL DEFAULT 0,
            next_attempt_at timestamptz,
            sent_at timestamptz
        );

        CREATE INDEX IF NOT EXISTS ix_pending_extrato_pending
            ON pending_extrato_projection (sent_at, next_attempt_at);

        ALTER TABLE accounts
            ADD COLUMN IF NOT EXISTS saldo_reservado bigint NOT NULL DEFAULT 0
            CHECK (saldo_reservado >= 0);

        CREATE TABLE IF NOT EXISTS reservas (
            id uuid PRIMARY KEY,
            conta_id uuid NOT NULL REFERENCES accounts(id),
            valor_centavos bigint NOT NULL CHECK (valor_centavos > 0),
            status text NOT NULL CHECK (status IN ('Ativa', 'Confirmada', 'Liberada')),
            idempotency_key text NOT NULL UNIQUE,
            correlation_id text NOT NULL,
            motivo text,
            tipo text NOT NULL DEFAULT 'Debito' CHECK (tipo IN ('Transferencia', 'Debito')),
            conta_destino_id uuid,
            created_at timestamptz NOT NULL DEFAULT now(),
            confirmed_at timestamptz,
            released_at timestamptz,
            expires_at timestamptz NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_reservas_expiry
            ON reservas (expires_at) WHERE status = 'Ativa';

        ALTER TABLE operations
            ADD COLUMN IF NOT EXISTS tipo text NOT NULL DEFAULT 'Transferencia'
            CHECK (tipo IN ('Transferencia', 'Credito', 'Debito'));
        ALTER TABLE operations ALTER COLUMN conta_origem_id DROP NOT NULL;
        ALTER TABLE operations ALTER COLUMN conta_destino_id DROP NOT NULL;

        ALTER TABLE ledger_entries
            ADD COLUMN IF NOT EXISTS descritivo text NOT NULL DEFAULT 'Transferencia'
            CHECK (descritivo IN ('Transferencia', 'Recebimento', 'Pagamento'));

        ALTER TABLE reservas
            ADD COLUMN IF NOT EXISTS tipo text NOT NULL DEFAULT 'Debito'
            CHECK (tipo IN ('Transferencia', 'Debito'));
        ALTER TABLE reservas
            ADD COLUMN IF NOT EXISTS conta_destino_id uuid;
        """;

    public static async Task MigrateAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(SchemaSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
