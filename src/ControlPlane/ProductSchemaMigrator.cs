using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

internal static class ProductSchemaMigrator
{
    private const long AdvisoryLockKey = 265010019;

    private static readonly ProductMigration[] Migrations =
    [
        new("010-user-identities.sql", "user_identities", UserIdentitySchema.MigrationSql),
        new("011-local-credentials.sql", "local_password_credentials", LocalCredentialSchema.MigrationSql),
        new("012-hic-user-sessions.sql", "hic_user_sessions", HicUserSessionSchema.MigrationSql),
        new("013-password-reset-tokens.sql", "hic_password_reset_tokens", PasswordResetSchema.MigrationSql),
        new("014-personal-tasks.sql", "hic_personal_tasks", PersonalTaskSchema.MigrationSql),
        new("015-personal-conversations.sql", "hic_personal_conversations", PersonalConversationSchema.MigrationSql),
        new("017-registration-invites.sql", "hic_registration_invites", RegistrationInviteSchema.MigrationSql),
        new("018-personal-task-runs.sql", "hic_personal_task_runs", PersonalJobSchema.MigrationSql),
        new("019-operator-key-daily-quota.sql", "hic_operator_key_daily_usage", OperatorKeyQuotaSchema.MigrationSql),
        new("020-mail-delivery-states.sql", "hic_mail_delivery_states", ControlPlane.Api.TransactionalMail.MailDeliverySchema.MigrationSql)
    ];

    internal static async Task ApplyAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        foreach (var migration in Migrations)
            ValidateMigration(migration);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "select pg_advisory_lock(@LockKey);",
            new { LockKey = AdvisoryLockKey },
            cancellationToken: cancellationToken));

        try
        {
            await EnsureExecutionSchemaAsync(connection, cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition("""
                create table if not exists schema_migrations (
                    migration_id text primary key,
                    checksum text not null,
                    applied_at_utc timestamptz not null default now()
                );
                """, cancellationToken: cancellationToken));

            foreach (var migration in Migrations)
                await ApplyMigrationAsync(connection, migration, cancellationToken);
        }
        finally
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "select pg_advisory_unlock(@LockKey);",
                new { LockKey = AdvisoryLockKey },
                cancellationToken: CancellationToken.None));
        }
    }

    internal static void ValidateMigrationSql(string sql)
    {
        var tokens = Tokenize(sql);
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Word is "DO" or "EXECUTE")
                throw new InvalidOperationException(
                    "Procedural and dynamic SQL are not permitted in product migrations.");

            if (token.Word is "DROP" or "TRUNCATE")
                throw new InvalidOperationException("Destructive SQL is not permitted in product migrations.");

            if (token.Word != "DELETE" || index > 0 && tokens[index - 1].Word == "ON")
                continue;

            var hasWhere = tokens.Skip(index + 1)
                .TakeWhile(next => next.Statement == token.Statement)
                .Any(next => next.Word == "WHERE" && next.Depth == token.Depth);
            if (!hasWhere)
                throw new InvalidOperationException("Unconditional DELETE is not permitted in product migrations.");
        }
    }

    private static async Task EnsureExecutionSchemaAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        if (await HasExecutionSchemaAsync(connection, cancellationToken))
            return;

        var publicSchemaHasObjects = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            select exists (
                select 1
                from pg_catalog.pg_class c
                join pg_catalog.pg_namespace n on n.oid = c.relnamespace
                where n.nspname = 'public' and c.relkind in ('r', 'p', 'v', 'm', 'S')
            );
            """, cancellationToken: cancellationToken));
        if (publicSchemaHasObjects)
            throw new ProductSchemaMigrationException(
                "HIC v2 bootstrap refused because the public schema is not empty.");

        try
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await ExecutionSchema.InitializeAsync(connection, transaction, cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                ExecutionSchema.MigrationSql,
                transaction: transaction,
                cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new ProductSchemaMigrationException(
                "HIC v2 bootstrap failed; product database migrations are blocked.");
        }
    }

    private static async Task<bool> HasExecutionSchemaAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        var hasVersionTable = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "select to_regclass('app_schema_versions') is not null;",
            cancellationToken: cancellationToken));
        return hasVersionTable && await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "select exists (select 1 from app_schema_versions where version = 2);",
            cancellationToken: cancellationToken));
    }

    private static async Task ApplyMigrationAsync(
        NpgsqlConnection connection,
        ProductMigration migration,
        CancellationToken cancellationToken)
    {
        var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(migration.Sql)))
            .ToLowerInvariant();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var recordedChecksum = await connection.QuerySingleOrDefaultAsync<string>(
                new CommandDefinition(
                    "select checksum from schema_migrations where migration_id = @MigrationId;",
                        new { MigrationId = migration.Id },
                    transaction,
                    cancellationToken: cancellationToken));
            var targetExists = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "select to_regclass(@TargetTable) is not null;",
                new { migration.TargetTable },
                transaction,
                cancellationToken: cancellationToken));

            if (recordedChecksum is not null)
            {
                if (!string.Equals(recordedChecksum, checksum, StringComparison.Ordinal))
                    throw new ProductSchemaMigrationException(
                        $"Product migration checksum mismatch for '{migration.Id}'.");
                if (!targetExists)
                    throw new ProductSchemaMigrationException(
                        $"Product migration target is missing for '{migration.Id}'.");
                await transaction.CommitAsync(cancellationToken);
                return;
            }

            if (!targetExists)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    migration.Sql,
                    transaction: transaction,
                    cancellationToken: cancellationToken));
            }

            await connection.ExecuteAsync(new CommandDefinition("""
                insert into schema_migrations (migration_id, checksum)
                values (@MigrationId, @Checksum);
                """, new { MigrationId = migration.Id, Checksum = checksum },
                transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
        }
        catch (ProductSchemaMigrationException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
        catch (OperationCanceledException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
        catch (Exception)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw new ProductSchemaMigrationException(
                $"Product migration '{migration.Id}' failed; startup is blocked.");
        }
    }

    private static void ValidateMigration(ProductMigration migration)
    {
        try
        {
            ValidateMigrationSql(migration.Sql);
        }
        catch (InvalidOperationException)
        {
            throw new ProductSchemaMigrationException(
                $"Unsafe SQL was rejected in product migration '{migration.Id}'.");
        }
    }

    private static List<SqlToken> Tokenize(string sql)
    {
        var tokens = new List<SqlToken>();
        var depth = 0;
        var statement = 0;
        for (var index = 0; index < sql.Length;)
        {
            if (sql[index] == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                index = sql.IndexOf('\n', index + 2);
                if (index < 0)
                    break;
                continue;
            }

            if (sql[index] == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                index = SkipBlockComment(sql, index + 2);
                continue;
            }

            if (sql[index] is '\'' or '"')
            {
                index = SkipQuoted(sql, index, sql[index]);
                continue;
            }

            if (sql[index] == '$' && TryReadDollarQuote(sql, index, out var endDelimiter))
            {
                index = SkipDollarQuoted(sql, index, endDelimiter);
                continue;
            }

            if (sql[index] == ';')
            {
                statement++;
                index++;
                continue;
            }

            if (sql[index] == '(')
            {
                depth++;
                index++;
                continue;
            }

            if (sql[index] == ')')
            {
                depth = Math.Max(0, depth - 1);
                index++;
                continue;
            }

            if (char.IsLetter(sql[index]) || sql[index] == '_')
            {
                var start = index++;
                while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$'))
                    index++;
                tokens.Add(new SqlToken(sql[start..index].ToUpperInvariant(), depth, statement));
                continue;
            }

            index++;
        }

        return tokens;
    }

    private static int SkipBlockComment(string sql, int index)
    {
        var nesting = 1;
        while (index < sql.Length && nesting > 0)
        {
            if (index + 1 < sql.Length && sql[index] == '/' && sql[index + 1] == '*')
            {
                nesting++;
                index += 2;
            }
            else if (index + 1 < sql.Length && sql[index] == '*' && sql[index + 1] == '/')
            {
                nesting--;
                index += 2;
            }
            else
            {
                index++;
            }
        }

        return index;
    }

    private static int SkipQuoted(string sql, int index, char quote)
    {
        index++;
        while (index < sql.Length)
        {
            if (sql[index] == quote)
            {
                if (index + 1 < sql.Length && sql[index + 1] == quote)
                {
                    index += 2;
                    continue;
                }

                return index + 1;
            }

            index++;
        }

        return index;
    }

    private static bool TryReadDollarQuote(string sql, int index, out string endDelimiter)
    {
        var closing = sql.IndexOf('$', index + 1);
        if (closing >= 0 && sql.AsSpan(index + 1, closing - index - 1)
                .ToArray().All(character => char.IsLetterOrDigit(character) || character == '_'))
        {
            endDelimiter = sql[index..(closing + 1)];
            return true;
        }

        endDelimiter = string.Empty;
        return false;
    }

    private static int SkipDollarQuoted(string sql, int index, string endDelimiter)
    {
        var end = sql.IndexOf(endDelimiter, index + endDelimiter.Length, StringComparison.Ordinal);
        return end < 0 ? sql.Length : end + endDelimiter.Length;
    }

    private sealed record ProductMigration(string Id, string TargetTable, string Sql);

    private sealed record SqlToken(string Word, int Depth, int Statement);
}

internal sealed class ProductSchemaMigrationException(string message) : InvalidOperationException(message);
