using Dapper;
using Npgsql;

namespace ControlPlane.Api.Tests;

public sealed class ProductSchemaMigratorTests
{
    private static readonly string[] MigrationIds =
    [
        "010-user-identities.sql",
        "011-local-credentials.sql",
        "012-hic-user-sessions.sql",
        "013-password-reset-tokens.sql",
        "014-personal-tasks.sql",
        "015-personal-conversations.sql",
        "017-registration-invites.sql",
        "018-personal-task-runs.sql",
        "019-operator-key-daily-quota.sql",
        "020-mail-delivery-states.sql"
    ];

    [PostgresFact]
    public async Task FreshSchema_AppliesProductMigrationsAndQuota()
    {
        await WithSchema(async connectionString =>
        {
            await ProductSchemaMigrator.ApplyAsync(connectionString);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();

            var applied = (await connection.QueryAsync<string>(
                "select migration_id from schema_migrations order by migration_id;")).ToArray();
            Assert.Equal(MigrationIds.Order(), applied);
            Assert.Equal(2, await connection.ExecuteScalarAsync<int>(
                "select version from app_schema_versions where version = 2;"));
            Assert.True(await connection.ExecuteScalarAsync<bool>(
                "select to_regclass('hic_personal_task_runs') is not null;"));
            Assert.True(await connection.ExecuteScalarAsync<bool>(
                "select to_regclass('hic_operator_key_daily_usage') is not null;"));
            Assert.True(await connection.ExecuteScalarAsync<bool>(
                "select to_regclass('hic_mail_delivery_states') is not null;"));
            Assert.DoesNotContain(applied, id => id.StartsWith("003-", StringComparison.Ordinal));
            Assert.DoesNotContain(applied, id => id.StartsWith("004-", StringComparison.Ordinal));
        });
    }

    [PostgresFact]
    public async Task ExistingPersonalTaskRuns_AreRecordedWithoutReapplyingMigration()
    {
        await WithSchema(async connectionString =>
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await connection.ExecuteAsync(UserIdentitySchema.MigrationSql);
            await connection.ExecuteAsync(LocalCredentialSchema.MigrationSql);
            await connection.ExecuteAsync(HicUserSessionSchema.MigrationSql);
            await connection.ExecuteAsync(PasswordResetSchema.MigrationSql);
            await connection.ExecuteAsync(PersonalTaskSchema.MigrationSql);
            await connection.ExecuteAsync(PersonalConversationSchema.MigrationSql);
            await connection.ExecuteAsync(RegistrationInviteSchema.MigrationSql);
            await connection.ExecuteAsync(PersonalJobSchema.MigrationSql);

            await ProductSchemaMigrator.ApplyAsync(connectionString);

            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
                "select count(*)::int from schema_migrations where migration_id = '018-personal-task-runs.sql';"));
            Assert.True(await connection.ExecuteScalarAsync<bool>(
                "select to_regclass('hic_operator_key_daily_usage') is not null;"));
            Assert.Equal(MigrationIds.Length, await connection.ExecuteScalarAsync<int>(
                "select count(*)::int from schema_migrations;"));
        });
    }

    [PostgresFact]
    public async Task SecondRun_IsANoOp()
    {
        await WithSchema(async connectionString =>
        {
            await ProductSchemaMigrator.ApplyAsync(connectionString);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var before = await connection.QueryAsync<MigrationRecord>(
                "select migration_id as MigrationId, checksum as Checksum, applied_at_utc as AppliedAtUtc from schema_migrations order by migration_id;");

            await ProductSchemaMigrator.ApplyAsync(connectionString);

            var after = await connection.QueryAsync<MigrationRecord>(
                "select migration_id as MigrationId, checksum as Checksum, applied_at_utc as AppliedAtUtc from schema_migrations order by migration_id;");
            Assert.Equal(before, after);
        });
    }

    [PostgresFact]
    public async Task ConcurrentRuns_ApplyEachMigrationOnce()
    {
        await WithSchema(async connectionString =>
        {
            await Task.WhenAll(
                ProductSchemaMigrator.ApplyAsync(connectionString),
                ProductSchemaMigrator.ApplyAsync(connectionString));

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            Assert.Equal(MigrationIds.Length, await connection.ExecuteScalarAsync<int>(
                "select count(*)::int from schema_migrations;"));
            Assert.Equal(MigrationIds.Length, await connection.ExecuteScalarAsync<int>(
                "select count(distinct migration_id)::int from schema_migrations;"));
        });
    }

    [Fact]
    public void MigrationSql_RejectsDestructiveStatementsAndAllowsConditionalDelete()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ProductSchemaMigrator.ValidateMigrationSql("DROP TABLE tasks;"));
        Assert.Throws<InvalidOperationException>(() =>
            ProductSchemaMigrator.ValidateMigrationSql("TRUNCATE TABLE tasks;"));
        Assert.Throws<InvalidOperationException>(() =>
            ProductSchemaMigrator.ValidateMigrationSql("DELETE FROM tasks;"));
        Assert.Throws<InvalidOperationException>(() =>
            ProductSchemaMigrator.ValidateMigrationSql("DO $$ BEGIN EXECUTE 'DROP TABLE tasks'; END $$;"));
        Assert.Throws<InvalidOperationException>(() =>
            ProductSchemaMigrator.ValidateMigrationSql("EXECUTE 'TRUNCATE TABLE tasks';"));

        ProductSchemaMigrator.ValidateMigrationSql(
            "CREATE TABLE child (id uuid REFERENCES parent(id) ON DELETE CASCADE); DELETE FROM child WHERE id = 'x';");
    }

    private static async Task WithSchema(Func<string, Task> test)
    {
        var baseConnectionString = PostgresFixtureSafety.Configuration(
            Environment.GetEnvironmentVariable("HIC_R1_TEST_POSTGRES"));
        var schema = "hic_r1_migration_" + Guid.NewGuid().ToString("N");
        var marker = "HIC:R1:migration:" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(baseConnectionString);
        await admin.OpenAsync();
        await VerifyTarget(admin);
        await admin.ExecuteAsync($"create schema {schema}; comment on schema {schema} is '{marker}';");
        var expected = await ReadSchema(admin, schema);
        var isolated = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            SearchPath = schema,
            Pooling = false
        }.ConnectionString;

        try
        {
            await test(isolated);
        }
        finally
        {
            await VerifyTarget(admin);
            await using var cleanup = await admin.BeginTransactionAsync();
            var actual = await ReadSchema(admin, schema, cleanup);
            if (actual != expected || expected.Owner != PostgresFixtureSafety.Role ||
                !System.Text.RegularExpressions.Regex.IsMatch(schema, "^hic_r1_migration_[a-f0-9]{32}$") ||
                !System.Text.RegularExpressions.Regex.IsMatch(marker, "^HIC:R1:migration:[a-f0-9]{32}$"))
                throw new InvalidOperationException("Migration test fixture ownership mismatch; resources preserved.");

            foreach (var table in new[]
            {
                "hic_mail_delivery_states", "hic_operator_key_daily_usage", "hic_personal_task_runs", "hic_registration_invites",
                "hic_password_reset_tokens", "hic_personal_conversations", "hic_personal_tasks",
                "hic_user_sessions", "local_password_credentials", "user_identities",
                "task_status_transitions", "task_executions", "execution_plans",
                "app_schema_versions", "tasks", "schema_migrations"
            })
                await admin.ExecuteAsync($"drop table if exists {schema}.{table} restrict;", transaction: cleanup);

            await admin.ExecuteAsync($"drop schema {schema} restrict;", transaction: cleanup);
            await cleanup.CommitAsync();
        }
    }

    private static async Task VerifyTarget(NpgsqlConnection connection)
    {
        var identity = await connection.QuerySingleAsync<TargetIdentity>(@"
            select d.datname as DatabaseName, pg_get_userbyid(d.datdba) as Owner,
                   current_user::text as CurrentRole,
                   shobj_description(d.oid, 'pg_database') as Marker,
                   r.rolsuper as Superuser, r.rolcreaterole as CreateRole, r.rolcreatedb as CreateDatabase
            from pg_database d join pg_roles r on r.rolname = current_user
            where d.datname = current_database();");
        PostgresFixtureSafety.Target(identity);
    }

    private static Task<MigrationTestSchema> ReadSchema(
        NpgsqlConnection connection, string schema, NpgsqlTransaction? transaction = null) =>
        connection.QuerySingleAsync<MigrationTestSchema>(@"
            select n.nspname::text as Schema, pg_get_userbyid(n.nspowner) as Owner,
                   obj_description(n.oid, 'pg_namespace') as Marker, n.oid::bigint as SchemaOid
            from pg_namespace n where n.nspname = @schema;",
            new { schema }, transaction);

    private sealed record MigrationRecord(string MigrationId, string Checksum, DateTime AppliedAtUtc);

    private sealed record MigrationTestSchema(string Schema, string Owner, string? Marker, long SchemaOid);
}
