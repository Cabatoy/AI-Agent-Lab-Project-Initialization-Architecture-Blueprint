using ControlPlane.Api.TransactionalMail;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

internal sealed record PasswordForgotRequest(string? Identifier);
internal sealed record PasswordCompleteRequest(string? Token, string? NewPassword);

internal static class PasswordRecoveryEndpoints
{
    internal static void Map(WebApplication app, string connectionString, string? trustedAuthOrigin,
        string? trustedResetOrigin, PasswordResetStore? resetStore)
    {
        var linkOrigin = HicAuthRequestGuard.NormalizeTrustedOrigin(trustedResetOrigin, isDevelopment: false);

        app.MapPost("/auth/password/forgot", async (HttpContext context, PasswordForgotRequest request,
            IAntiforgery antiforgery, ITransactionalMailSender sender, CancellationToken cancellationToken) =>
        {
            if (trustedAuthOrigin is null || linkOrigin is null || resetStore is null ||
                sender is not CaptureTransactionalMailSink)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (!HicAuthRequestGuard.HasTrustedOrigin(context.Request, trustedAuthOrigin))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!await HicAuthRequestGuard.HasValidCsrfAsync(context, antiforgery))
                return Results.StatusCode(StatusCodes.Status400BadRequest);
            if (string.IsNullOrWhiteSpace(request.Identifier) || request.Identifier.Length > 320)
                return Results.BadRequest();

            var user = await UserIdentityStore.FindByIdentifierAsync(connectionString, request.Identifier, cancellationToken);
            if (user is not null)
            {
                var expiresAt = DateTimeOffset.UtcNow.Add(PasswordResetStore.Lifetime);
                var token = await resetStore.IssueAsync(user.Id, cancellationToken);
                if (token is not null)
                {
                    var link = $"{linkOrigin}/?reset_token={Uri.EscapeDataString(token)}";
                    var intent = MailIntent.CreatePasswordReset(user.NormalizedEmail,
                        SelectLocale(context.Request.Headers.AcceptLanguage.ToString()),
                        Guid.NewGuid().ToString("N"), expiresAt, link, "HIC user") with
                    { RecipientUserId = user.Id };
                    var delivered = false;
                    try
                    {
                        var result = await sender.SendAsync(intent, cancellationToken);
                        delivered = result.Status is TransactionalMailSendStatus.Captured or TransactionalMailSendStatus.Duplicate;
                        if (!delivered)
                            app.Logger.LogWarning("Password recovery mail was not captured: {Status}.", result.Status);
                    }
                    catch (Exception)
                    {
                        app.Logger.LogError("Password recovery mail was rejected; details withheld.");
                    }
                    if (!delivered)
                    {
                        // Fail closed even for ambiguous capture: any delivered link then becomes unusable.
                        try { await resetStore.CancelAsync(user.Id, token, CancellationToken.None); }
                        catch (Exception) { app.Logger.LogError("Password recovery cancellation failed; details withheld."); }
                    }
                }
            }
            return Results.Json(new { accepted = true }, statusCode: StatusCodes.Status202Accepted);
        })
            .AllowAnonymous()
            .RequireRateLimiting("hic-password-recovery")
            .WithMetadata(new RequestSizeLimitAttribute(4096));

        app.MapPost("/auth/password/reset", async (HttpContext context, PasswordCompleteRequest request,
            IAntiforgery antiforgery, ITransactionalMailSender sender, CancellationToken cancellationToken) =>
        {
            if (trustedAuthOrigin is null || linkOrigin is null || resetStore is null ||
                sender is not CaptureTransactionalMailSink)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (!HicAuthRequestGuard.HasTrustedOrigin(context.Request, trustedAuthOrigin))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!await HicAuthRequestGuard.HasValidCsrfAsync(context, antiforgery))
                return Results.StatusCode(StatusCodes.Status400BadRequest);
            if (request.NewPassword is null || request.NewPassword.Length is < 12 or > 1024)
                return Results.BadRequest();
            var ownerId = await resetStore.ResetPasswordByTokenReturningOwnerAsync(
                request.Token, request.NewPassword, cancellationToken);
            if (ownerId is null)
                return Results.BadRequest();
            try
            {
                var owner = await UserIdentityStore.FindByIdAsync(connectionString, ownerId.Value, CancellationToken.None);
                if (owner is not null)
                {
                    var intent = MailIntent.CreatePasswordChanged(owner.NormalizedEmail,
                        SelectLocale(context.Request.Headers.AcceptLanguage.ToString()), Guid.NewGuid().ToString("N"),
                        DateTimeOffset.UtcNow, "HIC user") with { RecipientUserId = owner.Id };
                    var result = await sender.SendAsync(intent, CancellationToken.None);
                    if (result.Status is not (TransactionalMailSendStatus.Captured or TransactionalMailSendStatus.Duplicate))
                        app.Logger.LogWarning("Password changed notification was not captured: {Status}.", result.Status);
                }
            }
            catch (Exception)
            {
                // Reset and session revocation already committed. Notification is best effort, not a rollback.
                app.Logger.LogError("Password changed notification failed; details withheld.");
            }
            return Results.NoContent();
        })
            .AllowAnonymous()
            .RequireRateLimiting("hic-password-recovery")
            .WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    // Proposed default: supported request language, EN fallback; no browser-selected templates or links.
    internal static string SelectLocale(string? acceptLanguage)
    {
        if (string.IsNullOrEmpty(acceptLanguage) || acceptLanguage.Length > 512)
            return "en";
        var supported = acceptLanguage.Split(',').Take(16)
            .Select(value => System.Net.Http.Headers.StringWithQualityHeaderValue.TryParse(value, out var language)
                ? language : null)
            .Where(value => value is not null && (value.Quality ?? 1) > 0)
            .OrderByDescending(value => value!.Quality ?? 1);
        foreach (var language in supported)
        {
            var primary = language!.Value.Split('-')[0];
            if (primary.Equals("tr", StringComparison.OrdinalIgnoreCase)) return "tr";
            if (primary.Equals("en", StringComparison.OrdinalIgnoreCase)) return "en";
        }
        return "en";
    }
}
