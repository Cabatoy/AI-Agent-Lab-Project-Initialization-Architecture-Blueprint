using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using ControlPlane.Api.TransactionalMail;
using Dapper;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ControlPlane.Api.Tests;

public class PasswordRecoveryHttpTests
{
    [Fact]
    public async Task RecoveryRejectsCrossOriginMissingCsrfAndThrottlesWithoutDatabaseAccess()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAntiforgery(options => options.HeaderName = HicUserSession.CsrfHeaderName);
        builder.Services.AddRateLimiter(options =>
        {
            options.AddPolicy("hic-password-recovery", HicLoginRateLimit.ForRequest);
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        });
        builder.Services.AddSingleton<ITransactionalMailSender>(
            new WrappedSender(new CaptureTransactionalMailSink("Test", true, "https://hic.example.test")));
        await using var app = builder.Build();
        app.UseRouting();
        app.UseRateLimiter();
        PasswordRecoveryEndpoints.Map(app, "invalid", "https://hic.example.test", "https://hic.example.test",
            new PasswordResetStore("invalid", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        client.DefaultRequestHeaders.Add("Origin", "https://attacker.example.test");
        using var crossOrigin = await client.PostAsJsonAsync("/auth/password/forgot", new { identifier = "alice" });
        Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", "https://hic.example.test");
        for (var i = 0; i < 4; i++)
        {
            using var noCsrf = await client.PostAsJsonAsync("/auth/password/reset", new { token = "invalid", newPassword = "replacement-password" });
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        }
        using var limited = await client.PostAsJsonAsync("/auth/password/forgot", new { identifier = "alice" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [PostgresFact]
    public async Task ForgotAndResetUseCaptureSinkAndRevokeOnlyOwnersSessions()
    {
        await PasswordResetPostgresTests.WithTables(async (cs, db) =>
        {
            var user = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "alice@example.test", "alice")).Identity);
            var other = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "bob@example.test", "bob")).Identity);
            Assert.True(await LocalCredentialStore.SetInitialPasswordAsync(cs, user.Id, "original-password"));
            Assert.True(await LocalCredentialStore.SetInitialPasswordAsync(cs, other.Id, "other-password"));
            var sessions = new HicUserSessionStore(cs);
            var ownerSession = Guid.NewGuid();
            var otherSession = Guid.NewGuid();
            await sessions.CreateAsync(ownerSession, user.Id, DateTime.UtcNow.AddMinutes(10));
            await sessions.CreateAsync(otherSession, other.Id, DateTime.UtcNow.AddMinutes(10));

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddAntiforgery(options => options.HeaderName = HicUserSession.CsrfHeaderName);
            builder.Services.AddRateLimiter(options => options.AddPolicy("hic-password-recovery", HicLoginRateLimit.ForRequest));
            var deliveryStore = new PostgresMailDeliveryStore(cs);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:Provider"] = "InMemorySink",
                ["HIC_MAIL_TRUSTED_RESET_ORIGIN"] = "https://hic.example.test"
            }).Build();
            var sink = Assert.IsType<CaptureTransactionalMailSink>(TransactionalMailConfiguration.Create(config, "Test", deliveryStore));
            var sender = new WrappedSender(sink);
            builder.Services.AddSingleton<ITransactionalMailSender>(sender);
            await using var app = builder.Build();
            app.UseRouting();
            app.UseRateLimiter();
            app.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery) =>
                Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));
            PasswordRecoveryEndpoints.Map(app, cs, "https://hic.example.test", "https://hic.example.test",
                new PasswordResetStore(cs, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("Origin", "https://hic.example.test");
            var csrf = await client.GetFromJsonAsync<CsrfResult>("/csrf");
            client.DefaultRequestHeaders.Add(HicUserSession.CsrfHeaderName, csrf!.Token);
            client.DefaultRequestHeaders.Add("Accept-Language", "tr-TR,en;q=0.8");

            using var unknown = await client.PostAsJsonAsync("/auth/password/forgot", new { identifier = "missing@example.test" });
            using var known = await client.PostAsJsonAsync("/auth/password/forgot", new { identifier = "alice@example.test", userId = other.Id });
            Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
            Assert.Equal(await unknown.Content.ReadAsStringAsync(), await known.Content.ReadAsStringAsync());
            var captured = Assert.Single(sink.Captures);
            Assert.Equal("alice@example.test", captured.Intent.Recipient);
            Assert.Equal(user.Id, captured.Intent.RecipientUserId);
            Assert.NotEqual(Guid.Empty, captured.Intent.CorrelationId);
            Assert.Equal("tr", captured.Intent.Locale);
            Assert.Contains("şifre sıfırlama", captured.Subject);
            Assert.Contains("Şifremi sıfırla", captured.HtmlBody);
            Assert.Contains("Şifre sıfırlama bağlantısı", captured.PlainTextBody);
            var uri = new Uri(captured.Intent.Placeholders["resetUrl"]);
            Assert.Equal("https://hic.example.test", uri.GetLeftPart(UriPartial.Authority));
            var token = Uri.UnescapeDataString(uri.Query["?reset_token=".Length..]);

            using var result = await client.PostAsJsonAsync("/auth/password/reset", new { token, newPassword = "replacement-password", userId = other.Id });
            Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
            var changed = Assert.Single(sink.Captures, mail => mail.Intent.TemplateKey == TransactionalMailTemplateKeys.PasswordChanged);
            Assert.Equal(user.Id, changed.Intent.RecipientUserId);
            Assert.Equal(user.NormalizedEmail, changed.Intent.Recipient);
            Assert.Equal("tr", changed.Intent.Locale);
            Assert.Contains("şifresi değiştirildi", changed.Subject);
            Assert.Contains("Şifreniz değiştirildi", changed.HtmlBody);
            Assert.Contains("şifresi", changed.PlainTextBody);
            Assert.DoesNotContain(token, changed.HtmlBody);
            Assert.DoesNotContain(token, changed.PlainTextBody);
            using var replay = await client.PostAsJsonAsync("/auth/password/reset", new { token, newPassword = "replacement-password" });
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            Assert.Equal(2, sink.Captures.Count);
            Assert.Equal(2, (await deliveryStore.ReadForUserAsync(user.Id)).Count);
            Assert.Empty(await deliveryStore.ReadForUserAsync(other.Id));
            Assert.False(await LocalCredentialStore.VerifyAsync(cs, user.Id, "original-password"));
            Assert.True(await LocalCredentialStore.VerifyAsync(cs, user.Id, "replacement-password"));
            Assert.True(await LocalCredentialStore.VerifyAsync(cs, other.Id, "other-password"));
            Assert.False(await sessions.IsActiveAsync(ownerSession, user.Id));
            Assert.True(await sessions.IsActiveAsync(otherSession, other.Id));

            sender.Fail = true;
            using var failedDelivery = await client.PostAsJsonAsync("/auth/password/forgot", new { identifier = "alice@example.test" });
            Assert.Equal(HttpStatusCode.Accepted, failedDelivery.StatusCode);
            Assert.Equal(await unknown.Content.ReadAsStringAsync(), await failedDelivery.Content.ReadAsStringAsync());
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "select count(*) from hic_password_reset_tokens where invalidated_at_utc is null and user_id = @id",
                new { id = user.Id }));
        });
    }

    private sealed record CsrfResult(string Token);

    private sealed class WrappedSender(ITransactionalMailSender inner) : ITransactionalMailSender
    {
        public bool IsConfigured => inner.IsConfigured;
        public bool Fail { get; set; }

        public Task<TransactionalMailSendResult> SendAsync(MailIntent intent, CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new InvalidOperationException("Synthetic delivery failure");
            return inner.SendAsync(intent, cancellationToken);
        }
    }

    [PostgresFact]
    public async Task MailFailuresKeepForgotGenericAndNeverRollBackSuccessfulReset()
    {
        foreach (var mode in new[] { "failed", "pending", "exception" })
            await PasswordResetPostgresTests.WithTables(async (cs, db) =>
            {
                var user = (await UserIdentityStore.CreateAsync(cs, "alice@example.test", "alice")).Identity!;
                Assert.True(await LocalCredentialStore.SetInitialPasswordAsync(cs, user.Id, "original-password"));
                var resetStore = new PasswordResetStore(cs, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
                var sink = new CaptureTransactionalMailSink(new RejectedDeliveryStore(mode), "Test", true, "https://hic.example.test");
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Services.AddAntiforgery(options => options.HeaderName = HicUserSession.CsrfHeaderName);
                builder.Services.AddRateLimiter(options => options.AddPolicy("hic-password-recovery", HicLoginRateLimit.ForRequest));
                builder.Services.AddSingleton<ITransactionalMailSender>(sink);
                await using var app = builder.Build();
                app.UseRouting();
                app.UseRateLimiter();
                app.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery) =>
                    Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));
                PasswordRecoveryEndpoints.Map(app, cs, "https://hic.example.test", "https://hic.example.test", resetStore);
                await app.StartAsync();
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var client = new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = new Uri(address) };
                client.DefaultRequestHeaders.Add("Origin", "https://hic.example.test");
                var csrf = await client.GetFromJsonAsync<CsrfResult>("/csrf");
                client.DefaultRequestHeaders.Add(HicUserSession.CsrfHeaderName, csrf!.Token);

                using var unknown = await client.PostAsJsonAsync("/auth/password/forgot", new { identifier = "missing@example.test" });
                using var known = await client.PostAsJsonAsync("/auth/password/forgot", new { identifier = user.NormalizedEmail });
                Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
                Assert.Equal(await unknown.Content.ReadAsStringAsync(), await known.Content.ReadAsStringAsync());
                Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
                    select count(*)::int from hic_password_reset_tokens where invalidated_at_utc is null;
                    """));
                Assert.Empty(sink.Captures);

                var sessionId = Guid.NewGuid();
                var sessions = new HicUserSessionStore(cs);
                await sessions.CreateAsync(sessionId, user.Id, DateTime.UtcNow.AddMinutes(10));
                var token = await resetStore.IssueAsync(user.Id);
                using var reset = await client.PostAsJsonAsync("/auth/password/reset", new { token, newPassword = "replacement-password" });
                Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
                Assert.True(await LocalCredentialStore.VerifyAsync(cs, user.Id, "replacement-password"));
                Assert.False(await sessions.IsActiveAsync(sessionId, user.Id));
                using var replay = await client.PostAsJsonAsync("/auth/password/reset", new { token, newPassword = "replacement-password" });
                Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
                Assert.Empty(sink.Captures);
            });
    }

    private sealed class RejectedDeliveryStore(string mode) : IMailDeliveryStore
    {
        public Task<MailDeliveryClaim> ClaimAsync(MailDeliveryState proposed, CancellationToken cancellationToken = default)
        {
            if (mode == "exception") throw new InvalidOperationException("synthetic-secret");
            return Task.FromResult(new MailDeliveryClaim(false, proposed with
            { Status = mode == "failed" ? MailDeliveryStatus.Failed : MailDeliveryStatus.Pending, Attempts = 3 }));
        }
        public Task CompleteAsync(string key, MailDeliveryStatus status, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected test transition.");
        public Task<IReadOnlyList<MailDeliveryState>> ReadForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MailDeliveryState>>([]);
    }
}
