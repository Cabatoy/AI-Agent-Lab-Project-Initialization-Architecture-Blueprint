using System.Globalization;
using Dapper;
using Microsoft.Extensions.Configuration;
using Npgsql;

internal static class OperatorKeyQuotaSettings
{
    internal const int DefaultDailyLimit = 5;

    internal static int GetDailyLimit(IConfiguration configuration)
    {
        var limit = configuration.GetValue<int?>("ProviderQuota:DailyOperatorKeyJobLimit");
        if (limit is null)
            return DefaultDailyLimit;
        if (limit < 1)
            throw new InvalidOperationException("ProviderQuota:DailyOperatorKeyJobLimit must be greater than zero.");
        return limit.Value;
    }
}

internal static class OperatorKeyQuotaSchema
{
    internal static string MigrationSql
    {
        get
        {
            using var stream = typeof(OperatorKeyQuotaSchema).Assembly.GetManifestResourceStream("OperatorKeyQuotaMigration")
                ?? throw new InvalidOperationException("Operator key quota migration resource is missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}

internal sealed class SqlOperatorKeyQuotaStore(string connectionString)
{
    internal async Task<bool> TryConsumeAsync(Guid ownerId, DateOnly utcDate, int dailyLimit, CancellationToken cancellationToken)
    {
        if (dailyLimit < 1)
            throw new ArgumentOutOfRangeException(nameof(dailyLimit));

        await using var connection = new NpgsqlConnection(connectionString);
        return await connection.QuerySingleOrDefaultAsync<bool>(new CommandDefinition("""
            insert into hic_operator_key_daily_usage (owner_user_id, usage_date_utc, job_count)
            values (@OwnerId, cast(@UtcDate as date), 1)
            on conflict (owner_user_id, usage_date_utc) do update
            set job_count = hic_operator_key_daily_usage.job_count + 1
            where hic_operator_key_daily_usage.job_count < @DailyLimit
            returning true;
            """, new { OwnerId = ownerId, UtcDate = utcDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), DailyLimit = dailyLimit },
            cancellationToken: cancellationToken));
    }

    internal async Task RefundAsync(Guid ownerId, DateOnly utcDate, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var parameters = new
        {
            OwnerId = ownerId,
            UtcDate = utcDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };
        var jobCount = await connection.QuerySingleOrDefaultAsync<int?>(new CommandDefinition("""
            select job_count
            from hic_operator_key_daily_usage
            where owner_user_id = @OwnerId
              and usage_date_utc = cast(@UtcDate as date)
            for update;
            """, parameters, transaction, cancellationToken: cancellationToken));
        if (jobCount is 1)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                delete from hic_operator_key_daily_usage
                where owner_user_id = @OwnerId
                  and usage_date_utc = cast(@UtcDate as date)
                  and job_count = @JobCount;
                """, new { parameters.OwnerId, parameters.UtcDate, JobCount = jobCount.Value },
                transaction, cancellationToken: cancellationToken));
        }
        else if (jobCount is > 1)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                update hic_operator_key_daily_usage
                set job_count = job_count - 1
                where owner_user_id = @OwnerId
                  and usage_date_utc = cast(@UtcDate as date)
                  and job_count = @JobCount;
                """, new { parameters.OwnerId, parameters.UtcDate, JobCount = jobCount.Value },
                transaction, cancellationToken: cancellationToken));
        }
        await transaction.CommitAsync(cancellationToken);
    }
}
