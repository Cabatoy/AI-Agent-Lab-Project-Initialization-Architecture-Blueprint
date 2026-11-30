using Dapper;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

internal sealed record PersonalConversation(Guid Id, string Title, DateTime CreatedAtUtc);
internal sealed record CreatePersonalConversationRequest(string? Title);
internal sealed record PersonalConversationMessage(Guid Id, string Text, DateTime CreatedAtUtc);
internal sealed record CreatePersonalConversationMessageRequest(string? Text);

internal static class PersonalConversationSchema
{
    internal static string MigrationSql
    {
        get
        {
            using var stream = typeof(PersonalConversationSchema).Assembly.GetManifestResourceStream("PersonalConversationMigration")
                ?? throw new InvalidOperationException("Personal conversation migration resource is missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}

internal static class PersonalConversationEndpoints
{
    private const int MaxTitleLength = 200;
    private const int MaxMessageLength = 4000;

    internal static void Map(WebApplication app, string connectionString, string? trustedOrigin)
    {
        var group = app.MapGroup("/personal/conversations").RequireAuthorization("HicUser");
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
            var conversations = await connection.QueryAsync<PersonalConversation>(new CommandDefinition("""
                select id, title, created_at_utc as CreatedAtUtc
                from hic_personal_conversations where owner_user_id = @userId
                order by created_at_utc desc, id;
                """, new { userId }, cancellationToken: cancellationToken));
            return Results.Ok(conversations);
        });

        group.MapGet("/{id:guid}", async (Guid id, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!HicUserSessionStore.TryGetSession(context.User, out _, out var userId))
                return Results.Unauthorized();
            await using var connection = new NpgsqlConnection(connectionString);
            var conversation = await connection.QuerySingleOrDefaultAsync<PersonalConversation>(new CommandDefinition("""
                select id, title, created_at_utc as CreatedAtUtc
                from hic_personal_conversations where id = @id and owner_user_id = @userId;
                """, new { id, userId }, cancellationToken: cancellationToken));
            return conversation is null ? Results.NotFound() : Results.Ok(conversation);
        });

        group.MapGet("/{id:guid}/messages", async (Guid id, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!HicUserSessionStore.TryGetSession(context.User, out _, out var userId))
                return Results.Unauthorized();
            await using var connection = new NpgsqlConnection(connectionString);
            using var results = await connection.QueryMultipleAsync(new CommandDefinition("""
                select exists(select 1 from hic_personal_conversations where id = @id and owner_user_id = @userId);
                select m.id, m.text, m.created_at_utc as CreatedAtUtc
                from hic_personal_conversation_messages m
                join hic_personal_conversations c on c.id = m.conversation_id
                where c.id = @id and c.owner_user_id = @userId
                order by m.created_at_utc, m.id;
                """, new { id, userId }, cancellationToken: cancellationToken));
            if (!await results.ReadSingleAsync<bool>()) return Results.NotFound();
            return Results.Ok(await results.ReadAsync<PersonalConversationMessage>());
        });

        group.MapPost("/{id:guid}/messages", async (Guid id, CreatePersonalConversationMessageRequest request,
            HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!HicUserSessionStore.TryGetSession(context.User, out _, out var userId))
                return Results.Unauthorized();
            if (trustedOrigin is null)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Authentication is not configured.");
            if (!HicAuthRequestGuard.HasTrustedOrigin(context.Request, trustedOrigin))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!await HicAuthRequestGuard.HasValidCsrfAsync(context, antiforgery))
                return Results.BadRequest();
            var text = request.Text?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length > MaxMessageLength)
                return Results.BadRequest(new { error = $"Text is required and must be at most {MaxMessageLength} characters." });
            var message = new PersonalConversationMessage(Guid.NewGuid(), text, DateTime.UtcNow);
            await using var connection = new NpgsqlConnection(connectionString);
            var inserted = await connection.ExecuteAsync(new CommandDefinition("""
                insert into hic_personal_conversation_messages (id, conversation_id, text, created_at_utc)
                select @Id, c.id, @Text, @CreatedAtUtc
                from hic_personal_conversations c where c.id = @conversationId and c.owner_user_id = @userId;
                """, new { message.Id, conversationId = id, userId, message.Text, message.CreatedAtUtc }, cancellationToken: cancellationToken));
            return inserted == 0 ? Results.NotFound() : Results.Created($"/personal/conversations/{id}/messages/{message.Id}", message);
        }).WithMetadata(new RequestSizeLimitAttribute(32768));

        group.MapPost("/", async (CreatePersonalConversationRequest request, HttpContext context,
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
            var title = request.Title?.Trim();
            if (string.IsNullOrEmpty(title) || title.Length > MaxTitleLength)
                return Results.BadRequest(new { error = $"Title is required and must be at most {MaxTitleLength} characters." });

            var conversation = new PersonalConversation(Guid.NewGuid(), title, DateTime.UtcNow);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.ExecuteAsync(new CommandDefinition("""
                insert into hic_personal_conversations (id, owner_user_id, title, created_at_utc)
                values (@Id, @userId, @Title, @CreatedAtUtc);
                """, new { conversation.Id, userId, conversation.Title, conversation.CreatedAtUtc },
                cancellationToken: cancellationToken));
            return Results.Created($"/personal/conversations/{conversation.Id}", conversation);
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }
}
