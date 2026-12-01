using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

internal sealed record RegistrationRequest(string? Token, string? Username, string? Password);

internal static class RegistrationEndpoints
{
    internal static void Map(WebApplication app, string connectionString, string? trustedOrigin,
        IConfiguration configuration)
    {
        RegistrationInviteStore? store = null;
        if (string.Equals(configuration["HIC_REGISTRATION_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var key = Convert.FromBase64String(configuration["HIC_REGISTRATION_KEY"] ?? "");
                store = new RegistrationInviteStore(connectionString, key);
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                app.Logger.LogWarning("Registration is not configured; registration is unavailable.");
            }
        }

        app.MapPost("/auth/register", async (HttpContext context, RegistrationRequest request,
            IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (store is null || trustedOrigin is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (!HicAuthRequestGuard.HasTrustedOrigin(context.Request, trustedOrigin))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!await HicAuthRequestGuard.HasValidCsrfAsync(context, antiforgery))
                return Results.StatusCode(StatusCodes.Status400BadRequest);
            return request.Username?.Contains('\0') != true &&
                await store.RedeemAsync(request.Token, request.Username, request.Password, cancellationToken)
                ? Results.NoContent()
                : Results.BadRequest(new { error = "Registration could not be completed." });
        })
            .AllowAnonymous()
            .RequireRateLimiting("hic-registration")
            // Allow JSON escapes for the maximum supported password length.
            .WithMetadata(new RequestSizeLimitAttribute(8192));
    }
}
