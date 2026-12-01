using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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

public class RegistrationHttpTests
{
    private const string Origin = "https://hic.example.test";

    [Fact]
    public async Task DisabledAndInvalidConfigurationFailClosed()
    {
        foreach (var settings in new[]
        {
            new Dictionary<string, string?>(),
            new Dictionary<string, string?> { ["HIC_REGISTRATION_ENABLED"] = "true" },
            new Dictionary<string, string?> { ["HIC_REGISTRATION_ENABLED"] = "true",
                ["HIC_REGISTRATION_KEY"] = Convert.ToBase64String(new byte[32]) },
            new Dictionary<string, string?> { ["HIC_REGISTRATION_ENABLED"] = "false",
                ["HIC_REGISTRATION_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
        })
        {
            await using var app = await StartAsync("invalid", settings);
            using var client = Client(app);
            using var response = await client.PostAsJsonAsync("/auth/register",
                new { token = "invalid", username = "user", password = "synthetic-password" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
    }

    [Fact]
    public async Task RegistrationEnforcesOriginCsrfJsonMethodAndSeparateRateLimit()
    {
        var settings = EnabledSettings();
        await using var app = await StartAsync("invalid", settings);
        using var client = Client(app);
        using var get = await client.GetAsync("/auth/register");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        client.DefaultRequestHeaders.Add("Origin", "https://attacker.example.test");
        using var crossOrigin = await client.PostAsJsonAsync("/auth/register",
            new { token = "invalid", username = "user", password = "synthetic-password" });
        Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", Origin);
        using var noCsrf = await client.PostAsJsonAsync("/auth/register",
            new { token = "invalid", username = "user", password = "synthetic-password" });
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        await AddCsrfAsync(client);
        using var nonJson = await client.PostAsync("/auth/register", new StringContent("not-json"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, nonJson.StatusCode);
        for (var i = 0; i < 3; i++)
        {
            using var invalid = await client.PostAsJsonAsync("/auth/register",
                new { token = "invalid", username = "user", password = "synthetic-password" });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var limited = await client.PostAsJsonAsync("/auth/register",
            new { token = "invalid", username = "user", password = "synthetic-password" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        using var loginBucket = await client.PostAsync("/login-bucket", null);
        Assert.Equal(HttpStatusCode.NoContent, loginBucket.StatusCode);
    }

    [PostgresFact]
    public async Task InviteRedemptionSupportsLoginRollbackReplayAndAccountIsolation()
    {
        await PasswordResetPostgresTests.WithTables(async (cs, db) =>
        {
            await db.ExecuteAsync(RegistrationInviteSchema.MigrationSql);
            try
            {
                var existing = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "existing@example.test", "existing")).Identity);
                Assert.True(await LocalCredentialStore.SetInitialPasswordAsync(cs, existing.Id, "existing-password"));
                var settings = EnabledSettings();
                var store = new RegistrationInviteStore(cs, Convert.FromBase64String(settings["HIC_REGISTRATION_KEY"]!));
                var token = Assert.IsType<string>(await store.IssueAsync(" NEW@example.test "));
                await using var app = await StartAsync(cs, settings);
                using var client = Client(app);
                client.DefaultRequestHeaders.Add("Origin", Origin);
                await AddCsrfAsync(client);
                using var invalidUsername = await client.PostAsJsonAsync("/auth/register", new { token, username = "invalid\0name", password = "synthetic-password" });
                using var invalidInvite = await client.PostAsJsonAsync("/auth/register", new { token = "invalid", username = "invalid\0name", password = "synthetic-password" });
                Assert.Equal(HttpStatusCode.BadRequest, invalidUsername.StatusCode);
                Assert.Equal(invalidUsername.StatusCode, invalidInvite.StatusCode);
                Assert.Equal(await invalidUsername.Content.ReadAsStringAsync(), await invalidInvite.Content.ReadAsStringAsync());
                using var duplicate = await client.PostAsJsonAsync("/auth/register", new { token, username = " EXISTING ", password = "synthetic-password" });
                Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
                using var success = await client.PostAsJsonAsync("/auth/register", new { token, username = " New-User ", password = "synthetic-password" });
                Assert.Equal(HttpStatusCode.NoContent, success.StatusCode);
                using var replay = await client.PostAsJsonAsync("/auth/register", new { token, username = "other", password = "synthetic-password" });
                Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
                Assert.Equal(await duplicate.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
                var identity = await HicUserAuthenticator.AuthenticateAndCreateSessionAsync(
                    cs, "NEW@example.test", "synthetic-password", Guid.NewGuid(), DateTime.UtcNow.AddMinutes(10));
                Assert.NotNull(identity);
                Assert.Equal("new-user", identity.NormalizedUsername);
                Assert.NotNull(await HicUserAuthenticator.AuthenticateAsync(cs, "new-user", "synthetic-password"));
                Assert.NotNull(await HicUserAuthenticator.AuthenticateAsync(cs, "existing", "existing-password"));
                Assert.Null(await HicUserAuthenticator.AuthenticateAsync(cs, "existing", "synthetic-password"));
                var resetStore = new PasswordResetStore(cs, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
                var resetToken = Assert.IsType<string>(await resetStore.IssueAsync(identity.Id));
                Assert.True(await resetStore.ResetPasswordByTokenAsync(resetToken, "replacement-password"));
                Assert.NotNull(await HicUserAuthenticator.AuthenticateAsync(cs, "new-user", "replacement-password"));
                Assert.Null(await HicUserAuthenticator.AuthenticateAsync(cs, "new-user", "synthetic-password"));
                Assert.NotNull(await HicUserAuthenticator.AuthenticateAsync(cs, "existing", "existing-password"));
            }
            finally { await db.ExecuteAsync("drop table hic_registration_invites restrict;"); }
        });
    }

    [PostgresFact]
    public async Task ConcurrentRequestsAndExpiredInvitesAreHandledAtomically()
    {
        await PasswordResetPostgresTests.WithTables(async (cs, db) =>
        {
            await db.ExecuteAsync(RegistrationInviteSchema.MigrationSql);
            try
            {
                var settings = EnabledSettings();
                var store = new RegistrationInviteStore(cs, Convert.FromBase64String(settings["HIC_REGISTRATION_KEY"]!));
                var shared = Assert.IsType<string>(await store.IssueAsync("shared@example.test"));
                var first = Assert.IsType<string>(await store.IssueAsync("same@example.test"));
                var second = Assert.IsType<string>(await store.IssueAsync(" SAME@example.test "));
                var expired = Assert.IsType<string>(await store.IssueAsync("expired@example.test"));
                await db.ExecuteAsync("update hic_registration_invites set expires_at_utc = clock_timestamp() - interval '1 second' where normalized_email = 'expired@example.test';");
                await using var app = await StartAsync(cs, settings);
                using var firstClient = Client(app);
                using var secondClient = Client(app);
                foreach (var client in new[] { firstClient, secondClient })
                {
                    client.DefaultRequestHeaders.Add("Origin", Origin);
                    await AddCsrfAsync(client);
                }

                async Task<HttpStatusCode> Register(HttpClient client, string token, string username)
                {
                    using var response = await client.PostAsJsonAsync("/auth/register",
                        new { token, username, password = "synthetic-password" });
                    return response.StatusCode;
                }

                var sharedResults = await Task.WhenAll(Register(firstClient, shared, "shared-one"),
                    Register(secondClient, shared, "shared-two"));
                Assert.Single(sharedResults, status => status == HttpStatusCode.NoContent);
                Assert.Single(sharedResults, status => status == HttpStatusCode.BadRequest);
                var emailResults = await Task.WhenAll(Register(firstClient, first, "same-one"),
                    Register(secondClient, second, "same-two"));
                Assert.Single(emailResults, status => status == HttpStatusCode.NoContent);
                Assert.Single(emailResults, status => status == HttpStatusCode.BadRequest);
                Assert.Equal(HttpStatusCode.BadRequest, await Register(firstClient, expired, "expired"));
                Assert.Null(await UserIdentityStore.FindByEmailAsync(cs, "expired@example.test"));
                Assert.Equal(2, await db.ExecuteScalarAsync<int>(
                    "select count(*)::int from hic_registration_invites where redeemed_at_utc is not null"));
            }
            finally { await db.ExecuteAsync("drop table hic_registration_invites restrict;"); }
        });
    }

    private static Dictionary<string, string?> EnabledSettings() => new()
    {
        ["HIC_REGISTRATION_ENABLED"] = "true",
        ["HIC_REGISTRATION_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
    };

    private static async Task<WebApplication> StartAsync(string connectionString, Dictionary<string, string?> settings)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAntiforgery(options => options.HeaderName = HicUserSession.CsrfHeaderName);
        builder.Services.AddRateLimiter(options =>
        {
            options.AddPolicy("hic-registration", HicLoginRateLimit.ForRequest);
            options.AddPolicy("hic-user-login", HicLoginRateLimit.ForRequest);
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        });
        var app = builder.Build();
        app.UseRouting();
        app.UseRateLimiter();
        app.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));
        app.MapPost("/login-bucket", () => Results.NoContent()).RequireRateLimiting("hic-user-login");
        RegistrationEndpoints.Map(app, connectionString, Origin, builder.Configuration);
        await app.StartAsync();
        return app;
    }

    private static HttpClient Client(WebApplication app)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = new Uri(address) };
    }

    private static async Task AddCsrfAsync(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<CsrfResult>("/csrf");
        client.DefaultRequestHeaders.Add(HicUserSession.CsrfHeaderName, csrf!.Token);
    }

    private sealed record CsrfResult(string Token);
}
