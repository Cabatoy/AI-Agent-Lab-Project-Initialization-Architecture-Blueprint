using Dapper;
using Npgsql;

internal static class ExecutionSchema
{
    internal const int Version = 2;

    internal static string MigrationSql
    {
        get
        {
            using var stream = typeof(ExecutionSchema).Assembly.GetManifestResourceStream("ExecutionOwnershipMigration")
                ?? throw new InvalidOperationException("Execution schema migration resource is missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    internal static async Task VerifyAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        var exists = await connection.ExecuteScalarAsync<bool>(
            "select to_regclass('app_schema_versions') is not null;");
        if (!exists || !await connection.ExecuteScalarAsync<bool>(
                "select exists(select 1 from app_schema_versions where version = @Version);", new { Version }))
            throw new InvalidOperationException("Execution schema v2 requires an explicitly approved migration before R2 startup.");
    }

    internal static async Task InitializeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        await connection.ExecuteAsync(new CommandDefinition("""
            create table if not exists tasks (
                id uuid primary key,
                title text not null,
                description text not null,
                status text not null,
                attempt_count integer not null default 0,
                result text null,
                error_message text null,
                created_at_utc timestamp with time zone not null,
                updated_at_utc timestamp with time zone not null
            );

            create table if not exists task_status_transitions (
                id uuid primary key,
                task_id uuid not null references tasks(id) on delete cascade,
                from_status text not null,
                to_status text not null,
                source text not null,
                changed_at_utc timestamp with time zone not null,
                note text null
            );

            create index if not exists ix_task_status_transitions_task_id_changed_at
                on task_status_transitions(task_id, changed_at_utc desc);

            create table if not exists execution_plans (
                id uuid primary key,
                project_key text null,
                request_title text not null,
                request_description text null,
                status text not null,
                plan_summary text not null,
                created_at_utc timestamp with time zone not null,
                updated_at_utc timestamp with time zone not null
            );

            alter table execution_plans add column if not exists project_key text null;
            alter table execution_plans add column if not exists request_title text not null default '';
            alter table execution_plans add column if not exists request_description text null;
            alter table execution_plans add column if not exists status text not null default 'Proposed';
            alter table execution_plans add column if not exists plan_summary text not null default '';
            alter table execution_plans add column if not exists created_at_utc timestamp with time zone not null default now();
            alter table execution_plans add column if not exists updated_at_utc timestamp with time zone not null default now();

            create index if not exists ix_execution_plans_created_at
                on execution_plans(created_at_utc desc);

            alter table tasks add column if not exists attempt_count integer not null default 0;
            alter table tasks add column if not exists result text null;
            alter table tasks add column if not exists error_message text null;
            """, transaction: transaction, cancellationToken: cancellationToken));
    }
}
