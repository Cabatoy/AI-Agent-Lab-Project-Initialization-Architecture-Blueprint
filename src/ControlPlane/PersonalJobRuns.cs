using System.Text;
using System.Text.Json;
using Dapper;
using Hic.JobProviders;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using StackExchange.Redis;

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
    internal static void Map(WebApplication app, string connectionString, string? trustedOrigin, IJobProviderClient? client = null,
        IPersonalJobQueue? queue = null, int dailyOperatorKeyJobLimit = OperatorKeyQuotaSettings.DefaultDailyLimit)
    {
        var store = new SqlPersonalJobStore(connectionString);
        var quotaStore = new SqlOperatorKeyQuotaStore(connectionString);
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
            if (!JobProviderCatalog.TryAdmit(request.ProviderId, out var option, out var admissionError))
                return Results.BadRequest(new { error = admissionError });
            var suppliedKey = string.IsNullOrWhiteSpace(request.ApiKey) ? null : request.ApiKey;
            if (suppliedKey is not null && !JobProviderCatalog.IsAcceptableHostedKey(suppliedKey))
                return Results.BadRequest(new { error = "provider-key-rejected" });
            if (!await store.IsReadyAsync(cancellationToken))
                return StorageUnavailable();
            var task = await store.FindOwnedTaskAsync(userId, id, cancellationToken);
            if (task is null)
                return Results.NotFound();
            try
            {
                if (option.Transport == JobProviderTransport.OfflineMock)
                {
                    if (suppliedKey is not null)
                        return Results.BadRequest(new { error = "provider-key-rejected" });
                    var offline = await runner.ExecuteAsync(store, userId, task, option.Id, null, cancellationToken);
                    return Results.Created($"/personal/tasks/{id}/runs/{offline.Id}", offline);
                }

                if (option.Availability != JobProviderAvailability.HostedFree ||
                    option.Transport != JobProviderTransport.OpenAiChatCompletions)
                    return Results.BadRequest(new { error = "provider-not-selectable" });
                if (suppliedKey is not null)
                {
                    var direct = await runner.ExecuteAsync(store, userId, task, option.Id, suppliedKey, cancellationToken);
                    return Results.Created($"/personal/tasks/{id}/runs/{direct.Id}", direct);
                }
                if (queue is null)
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Personal job worker queue is not available.");

                var now = DateTime.UtcNow;
                var quotaDate = DateOnly.FromDateTime(now);
                if (!await quotaStore.TryConsumeAsync(userId, quotaDate, dailyOperatorKeyJobLimit, cancellationToken))
                    return Results.Json(new { error = "provider-quota-exceeded" }, statusCode: StatusCodes.Status429TooManyRequests);

                PersonalJobRun? run = null;
                try
                {
                    run = await store.StartAsync(userId, task.Id, option.Id, now, cancellationToken)
                        ?? throw new InvalidOperationException("The owned personal task could not be started.");
                    var payload = PersonalJobQueue.Serialize(new PersonalJobQueueMessage(
                        run.Id, task.Id, userId, option.Id, task.Title, task.Description));
                    await queue.EnqueueAsync(payload, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    await quotaStore.RefundAsync(userId, quotaDate, CancellationToken.None);
                    if (run is null || cancellationToken.IsCancellationRequested)
                        throw;
                    app.Logger.LogWarning("Personal job enqueue failed. RunId={RunId}, ErrorType={ErrorType}", run.Id, ex.GetType().Name);
                    await store.FinishAsync(userId, run.Id, "Failed", null, "provider-request-failed", DateTime.UtcNow, cancellationToken);
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Personal job could not be queued.");
                }

                var queuedRun = run ?? throw new InvalidOperationException("The owned personal task could not be started.");
                app.Logger.LogInformation("Personal job queued. RunId={RunId}, ProviderId={ProviderId}", queuedRun.Id, option.Id);
                return Results.Created($"/personal/tasks/{id}/runs/{queuedRun.Id}", queuedRun);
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

        app.MapPost("/personal/runs/{runId:guid}/result", async (Guid runId, HttpContext context, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var parsed = await ReadWorkerResultAsync(context.Request, cancellationToken);
            if (parsed.Error is not null)
                return Results.BadRequest(new { error = parsed.Error });
            var body = parsed.Body!;
            var updated = await store.FinishAsync(body.OwnerId, runId, body.Status, body.Output, body.ErrorCode, DateTime.UtcNow, cancellationToken);
            return updated is null
                ? Results.Conflict(new { error = "provider-request-failed" })
                : Results.Ok(updated);
        }).WithMetadata(new RequestSizeLimitAttribute(16384));
    }

    private static async Task<(WorkerResultBody? Body, string? Error)> ReadWorkerResultAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        string raw;
        using (var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true))
            raw = await reader.ReadToEndAsync(cancellationToken);
        if (raw.Length is 0 or > 16384)
            return (null, "provider-request-failed");

        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (null, "provider-request-failed");

            var allowed = new HashSet<string>(StringComparer.Ordinal) { "ownerId", "status", "output", "errorCode" };
            var forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "apiKey", "api_key", "apikey", "authorization", "key", "token", "secret", "password",
                "modelApiKey", "model_api_key"
            };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var tainted = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    return (null, "provider-request-failed");
                if (forbidden.Contains(property.Name))
                    tainted = true;
                else if (!allowed.Contains(property.Name))
                    return (null, "provider-request-failed");
            }

            if (tainted)
                return (null, "provider-key-rejected");
            if (!document.RootElement.TryGetProperty("ownerId", out var ownerElement) ||
                !Guid.TryParse(ownerElement.ValueKind == JsonValueKind.String ? ownerElement.GetString() : null, out var ownerId) ||
                !document.RootElement.TryGetProperty("status", out var statusElement) ||
                statusElement.ValueKind != JsonValueKind.String)
                return (null, "provider-request-failed");

            var status = statusElement.GetString();
            if (!TryOptionalString(document.RootElement, "output", out var output) ||
                !TryOptionalString(document.RootElement, "errorCode", out var errorCode))
                return (null, "provider-request-failed");
            if (status == "Completed" && errorCode is null && !string.IsNullOrWhiteSpace(output) && output.Length <= 8000)
                return (new WorkerResultBody(ownerId, "Completed", output, null), null);
            if (status == "Failed" && output is null && JobProviderCatalog.IsFixedError(errorCode))
                return (new WorkerResultBody(ownerId, "Failed", null, errorCode), null);
            return (null, "provider-request-failed");
        }
        catch (JsonException)
        {
            return (null, "provider-request-failed");
        }
    }

    private static bool TryOptionalString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
            return true;
        if (property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString();
        return true;
    }

    private sealed record WorkerResultBody(Guid OwnerId, string Status, string? Output, string? ErrorCode);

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

internal sealed class RedisPersonalJobQueue(IDatabase database, string queueKey) : IPersonalJobQueue
{
    public async Task EnqueueAsync(string payload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await database.ListRightPushAsync(queueKey, payload).WaitAsync(cancellationToken);
    }
}
