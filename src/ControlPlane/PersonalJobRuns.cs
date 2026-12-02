using Dapper;
using Hic.JobProviders;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

internal static class PersonalJobSchema
{
    internal static string MigrationSql
    {
        get
        {
            using var stream = typeof(PersonalJobSchema).Assembly.GetManifestResourceStream("PersonalTaskRunMigration")
                ?? throw new InvalidOperationException("Personal job migration resource is missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}

internal sealed class SqlPersonalJobStore : IPersonalJobStore
{
    private readonly string _connectionString;

    internal SqlPersonalJobStore(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "select to_regclass('hic_personal_task_runs') is not null;",
            cancellationToken: cancellationToken));
    }

    public async Task<OwnedPersonalTask?> FindOwnedTaskAsync(Guid ownerId, Guid taskId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        return await connection.QuerySingleOrDefaultAsync<OwnedPersonalTask>(new CommandDefinition("""
            select id, title, description
            from hic_personal_tasks
            where id = @taskId and owner_user_id = @ownerId;
            """, new { ownerId, taskId }, cancellationToken: cancellationToken));
    }

    public async Task<PersonalJobRun?> StartAsync(Guid ownerId, Guid taskId, string providerId, DateTime createdAtUtc, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        return await connection.QuerySingleOrDefaultAsync<PersonalJobRun>(new CommandDefinition("""
            insert into hic_personal_task_runs
                (id, owner_user_id, task_id, provider_id, status, output_text, error_code, created_at_utc, completed_at_utc)
            select @Id, t.owner_user_id, t.id, @ProviderId, 'Executing', null, null, @CreatedAtUtc, null
            from hic_personal_tasks t
            where t.id = @TaskId and t.owner_user_id = @OwnerId
            returning id, task_id as TaskId, provider_id as ProviderId, status,
                      output_text as Output, error_code as ErrorCode,
                      created_at_utc as CreatedAtUtc, completed_at_utc as CompletedAtUtc;
            """, new { Id = Guid.NewGuid(), OwnerId = ownerId, TaskId = taskId, ProviderId = providerId, CreatedAtUtc = createdAtUtc },
            cancellationToken: cancellationToken));
    }

    public async Task<PersonalJobRun?> FinishAsync(Guid ownerId, Guid runId, string status, string? output, string? errorCode, DateTime completedAtUtc, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        return await connection.QuerySingleOrDefaultAsync<PersonalJobRun>(new CommandDefinition("""
            update hic_personal_task_runs
            set status = @Status, output_text = @Output, error_code = @ErrorCode, completed_at_utc = @CompletedAtUtc
            where id = @Id and owner_user_id = @OwnerId and status = 'Executing'
            returning id, task_id as TaskId, provider_id as ProviderId, status,
                      output_text as Output, error_code as ErrorCode,
                      created_at_utc as CreatedAtUtc, completed_at_utc as CompletedAtUtc;
            """, new { Id = runId, OwnerId = ownerId, Status = status, Output = output, ErrorCode = errorCode, CompletedAtUtc = completedAtUtc },
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<PersonalJobRun>> ListAsync(Guid ownerId, Guid taskId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        var runs = await connection.QueryAsync<PersonalJobRun>(new CommandDefinition("""
            select r.id, r.task_id as TaskId, r.provider_id as ProviderId, r.status,
                   r.output_text as Output, r.error_code as ErrorCode,
                   r.created_at_utc as CreatedAtUtc, r.completed_at_utc as CompletedAtUtc
            from hic_personal_task_runs r
            join hic_personal_tasks t on t.id = r.task_id and t.owner_user_id = r.owner_user_id
            where r.owner_user_id = @ownerId and r.task_id = @taskId
            order by r.created_at_utc desc, r.id;
            """, new { ownerId, taskId }, cancellationToken: cancellationToken));
        return runs.AsList();
    }
}

internal static class PersonalJobEndpoints
{
    internal static void Map(WebApplication app, string connectionString, string? trustedOrigin, IJobProviderClient? client = null)
    {
        var store = new SqlPersonalJobStore(connectionString);
        var runner = new PersonalJobRunner(client ?? new JobProviderClient());
        var group = app.MapGroup("/personal").RequireAuthorization("HicUser");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        group.MapGet("/providers", () => Results.Ok(JobProviderCatalog.All.Select(ProviderResponse.From).ToArray()))
            .Produces<IReadOnlyList<ProviderResponse>>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        group.MapGet("/tasks/{id:guid}/runs", async (Guid id, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!HicUserSessionStore.TryGetSession(context.User, out _, out var userId))
                return Results.Unauthorized();
            if (!await store.IsReadyAsync(cancellationToken))
                return StorageUnavailable();
            if (await store.FindOwnedTaskAsync(userId, id, cancellationToken) is null)
                return Results.NotFound();
            return Results.Ok(await store.ListAsync(userId, id, cancellationToken));
        });

        group.MapPost("/tasks/{id:guid}/runs", async (Guid id, StartPersonalJobRequest request, HttpContext context,
            IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!HicUserSessionStore.TryGetSession(context.User, out _, out var userId))
                return Results.Unauthorized();
            if (trustedOrigin is null)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Authentication is not configured.");
            if (!HicAuthRequestGuard.HasTrustedOrigin(context.Request, trustedOrigin))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!await HicAuthRequestGuard.HasValidCsrfAsync(context, antiforgery))
                return Results.BadRequest();
            if (!await store.IsReadyAsync(cancellationToken))
                return StorageUnavailable();
            var task = await store.FindOwnedTaskAsync(userId, id, cancellationToken);
            if (task is null)
                return Results.NotFound();
            try
            {
                var run = await runner.ExecuteAsync(store, userId, task, request.ProviderId, request.ApiKey, cancellationToken);
                return Results.Created($"/personal/tasks/{id}/runs/{run.Id}", run);
            }
            catch (JobRequestRejectedException rejected)
            {
                return Results.BadRequest(new { error = rejected.ErrorCode });
            }
            catch (InvalidOperationException)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Personal job run could not be recorded.");
            }
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    private static IResult StorageUnavailable() =>
        Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Personal job storage is not available.");

    internal sealed record ProviderResponse(
        string Id,
        string DisplayName,
        string Availability,
        bool Selectable,
        bool RequiresKey,
        string? DefaultModel,
        string? EndpointHost,
        string LimitNote)
    {
        internal static ProviderResponse From(JobProviderOption option) => new(
            option.Id, option.DisplayName, AvailabilityName(option.Availability), option.Selectable,
            option.RequiresKey, option.DefaultModel, option.EndpointHost, option.LimitNote);

        private static string AvailabilityName(JobProviderAvailability availability) => availability switch
        {
            JobProviderAvailability.HostedFree => "hosted-free",
            JobProviderAvailability.OfflineVerification => "offline-verification",
            JobProviderAvailability.ReservedLocal => "reserved-local",
            _ => throw new InvalidOperationException($"Unsupported provider availability: {availability}")
        };
    }
}

internal sealed record StartPersonalJobRequest(string? ProviderId, string? ApiKey);
