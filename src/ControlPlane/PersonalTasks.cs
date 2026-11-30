using Dapper;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

internal sealed record PersonalTask(Guid Id, string Title, string Description, DateTime CreatedAtUtc);
internal sealed record CreatePersonalTaskRequest(string? Title, string? Description);

internal static class PersonalTaskSchema
{
    internal static string MigrationSql
    {
        get
        {
            using var stream = typeof(PersonalTaskSchema).Assembly.GetManifestResourceStream("PersonalTaskMigration")
                ?? throw new InvalidOperationException("Personal task migration resource is missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}

internal static class PersonalTaskEndpoints
{
    internal static void Map(WebApplication app, string connectionString, string? trustedOrigin)
    {
        var group = app.MapGroup("/personal/tasks").RequireAuthorization("HicUser");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        group.MapGet("/", async (HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!HicUserSessionStore.TryGetSession(context.User, out _, out var userId))
                return Results.Unauthorized();
            await using var connection = new NpgsqlConnection(connectionString);
            var tasks = await connection.QueryAsync<PersonalTask>(new CommandDefinition("""
                select id, title, description, created_at_utc as CreatedAtUtc
                from hic_personal_tasks where owner_user_id = @userId
                order by created_at_utc desc, id;
                """, new { userId }, cancellationToken: cancellationToken));
            return Results.Ok(tasks);
        });

        group.MapGet("/{id:guid}", async (Guid id, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!HicUserSessionStore.TryGetSession(context.User, out _, out var userId))
                return Results.Unauthorized();
            await using var connection = new NpgsqlConnection(connectionString);
            var task = await connection.QuerySingleOrDefaultAsync<PersonalTask>(new CommandDefinition("""
                select id, title, description, created_at_utc as CreatedAtUtc
                from hic_personal_tasks where id = @id and owner_user_id = @userId;
                """, new { id, userId }, cancellationToken: cancellationToken));
            return task is null ? Results.NotFound() : Results.Ok(task);
        });

        group.MapPost("/", async (CreatePersonalTaskRequest request, HttpContext context,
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
            if (string.IsNullOrWhiteSpace(request.Title))
                return Results.BadRequest(new { error = "Title is required." });

            var task = new PersonalTask(Guid.NewGuid(), request.Title.Trim(),
                request.Description?.Trim() ?? string.Empty, DateTime.UtcNow);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.ExecuteAsync(new CommandDefinition("""
                insert into hic_personal_tasks (id, owner_user_id, title, description, created_at_utc)
                values (@Id, @userId, @Title, @Description, @CreatedAtUtc);
                """, new { task.Id, userId, task.Title, task.Description, task.CreatedAtUtc },
                cancellationToken: cancellationToken));
            return Results.Created($"/personal/tasks/{task.Id}", task);
        }).WithMetadata(new RequestSizeLimitAttribute(16384));
    }
}
