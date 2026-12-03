using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Dapper;
using Microsoft.Net.Http.Headers;
using Npgsql;

namespace ControlPlane.Api.Tests;

public class UserSessionRestartTests
{
    [OperatorApprovalHttpFact]
    public async Task PersistentSessionsSurviveProcessRestartAndLogoutRemainsRevoked()
    {
        await WithTables(async (cs, db) =>
        {
            var alice = await CreateUser(cs, "alice");
            var bob = await CreateUser(cs, "bob");
            await WithKeyring(async directory =>
            {
                string aliceCookie;
                string bobCookie;
                await using (var first = await ApiProcess.StartAsync(cs, directory))
                {
                    aliceCookie = await first.Login("alice");
                    bobCookie = await first.Login("bob");
                    Assert.NotEmpty(Directory.GetFiles(directory, "key-*.xml"));
                    if (!OperatingSystem.IsWindows())
                        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                            File.GetUnixFileMode(directory));
                }

                await using (var restarted = await ApiProcess.StartAsync(cs, directory))
                {
                    await restarted.AssertIdentity(aliceCookie, alice);
                    await restarted.AssertIdentity(bobCookie, bob);
                    using var noCsrf = await restarted.Send(HttpMethod.Post, "/auth/logout", aliceCookie);
                    Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
                    using var crossOrigin = await restarted.Send(HttpMethod.Post, "/auth/logout", aliceCookie,
                        origin: "https://attacker.example.test");
                    Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
                    var csrf = await restarted.Csrf(aliceCookie);
                    using var logout = await restarted.Send(HttpMethod.Post, "/auth/logout",
                        aliceCookie + "; " + csrf.Cookie, csrf.Token);
                    Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
                }

                await using var afterLogout = await ApiProcess.StartAsync(cs, directory);
                await afterLogout.AssertRejected(aliceCookie);
                await afterLogout.AssertIdentity(bobCookie, bob);
                await afterLogout.AssertRejected(HicUserSession.CookieName + "=invalid");
                await db.ExecuteAsync("update hic_user_sessions set revoked_at_utc = now() where user_id = @bob",
                    new { bob });
                await afterLogout.AssertRejected(bobCookie);
                Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                    "select count(*) from hic_user_sessions where user_id = @alice and revoked_at_utc is not null",
                    new { alice }));
            });
        });
    }

    [SessionRestartTheory]
    [InlineData("Development", "https://hic.example.test")]
    [InlineData("Production", "https://hic.example.test")]
    public async Task HttpsOriginAlwaysIssuesSecurePersistentCookie(string environment, string origin)
    {
        await WithTables(async (cs, _) =>
        {
            await CreateUser(cs, "alice");
            await WithKeyring(async directory =>
            {
                await using var api = await ApiProcess.StartAsync(cs, directory, environment, origin);
                await api.Login("alice", origin, secure: true);
            });
        });
    }

    [SessionRestartTheory]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("unknown")]
    public async Task RestartRejectsInactiveDatabaseSessionDespiteValidProtectedCookie(string state)
    {
        await WithTables(async (cs, db) =>
        {
            await CreateUser(cs, "alice");
            await WithKeyring(async directory =>
            {
                string cookie;
                await using (var first = await ApiProcess.StartAsync(cs, directory))
                    cookie = await first.Login("alice");
                await db.ExecuteAsync(state switch
                {
                    "expired" => """
                        update hic_user_sessions set created_at_utc = now() - interval '20 minutes',
                            expires_at_utc = now() - interval '1 second'
                        """,
                    "revoked" => "update hic_user_sessions set revoked_at_utc = now()",
                    _ => "delete from hic_user_sessions"
                });
                await using var restarted = await ApiProcess.StartAsync(cs, directory);
                await restarted.AssertRejected(cookie);
            });
        });
    }

    [OperatorApprovalHttpFact]
    public async Task LosingKeyringInvalidatesExistingSessionAfterRestart()
    {
        await WithTables(async (cs, _) =>
        {
            await CreateUser(cs, "alice");
            await WithKeyring(async directory =>
            {
                string cookie;
                await using (var first = await ApiProcess.StartAsync(cs, directory))
                    cookie = await first.Login("alice");
                Assert.NotEmpty(Directory.GetFiles(directory, "key-*.xml", SearchOption.AllDirectories));
                Directory.Delete(directory, recursive: true);
                await using var restarted = await ApiProcess.StartAsync(cs, directory);
                await restarted.AssertRejected(cookie);
            });
        });
    }

    private static Task WithTables(Func<string, NpgsqlConnection, Task> test) =>
        PasswordResetPostgresTests.WithTables(async (cs, db) =>
        {
            try { await test(cs, db); }
            finally { await db.ExecuteAsync("drop table if exists execution_plans restrict;"); }
        });

    private static async Task<Guid> CreateUser(string cs, string username)
    {
        var user = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(
            cs, $"{username}@example.test", username)).Identity);
        Assert.True(await LocalCredentialStore.SetInitialPasswordAsync(cs, user.Id, "synthetic-session-password"));
        return user.Id;
    }

    private static async Task WithKeyring(Func<string, Task> test)
    {
        // Keep disposable synthetic keys outside the checkout and the application's real keyring.
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HIC", "Tests", "session-restart-" + Guid.NewGuid().ToString("N"));
        try { await test(directory); }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ApiProcess(Process process, HttpClient client, Task<string> output, Task<string> error)
        : IAsyncDisposable
    {
        private const string Origin = "http://127.0.0.1:19482";

        internal static async Task<ApiProcess> StartAsync(string cs, string keyring,
            string environment = "Development", string origin = Origin)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(HicUserSessionStore).Assembly.Location);
            start.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
            start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
            start.Environment["ASPNETCORE_HOSTINGSTARTUPASSEMBLIES"] = "";
            start.Environment["ConnectionStrings__Postgres"] = cs;
            start.Environment["ConnectionStrings__Redis"] = "127.0.0.1:26379,defaultDatabase=15";
            start.Environment["DatabaseMigrations__Enabled"] = "false";
            start.Environment["HIC_AUTH_TRUSTED_ORIGIN"] = origin;
            start.Environment["HIC_AUTH_KEYRING_DIRECTORY"] = keyring;
            start.Environment["Logging__LogLevel__Default"] = "Warning";
            start.Environment["Logging__LogLevel__Microsoft.AspNetCore.DataProtection"] = "Trace";
            start.Environment["HIC_TEST_USERS_ENABLED"] = "false";
            var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start isolated test API.");
            var api = new ApiProcess(process, new HttpClient(new HttpClientHandler { UseCookies = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}")
            }, process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            if (origin.StartsWith("https://", StringComparison.Ordinal))
                api.client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
            try
            {
                for (var attempt = 0; attempt < 150 && !process.HasExited; attempt++)
                {
                    try
                    {
                        using var response = await api.client.GetAsync("/health");
                        if (response.IsSuccessStatusCode) return api;
                    }
                    catch (HttpRequestException) { }
                    await Task.Delay(200);
                }
                throw new TimeoutException("Isolated session test API did not become ready; output withheld.");
            }
            catch
            {
                await api.DisposeAsync();
                throw;
            }
        }

        private HttpClient client { get; } = client;

        internal async Task<string> Login(string username, string origin = Origin, bool secure = false)
        {
            var csrf = await Csrf(null);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
            {
                Content = JsonContent.Create(new { identifier = username, password = "synthetic-session-password" })
            };
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Cookie", csrf.Cookie);
            request.Headers.Add(HicUserSession.CsrfHeaderName, csrf.Token);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var header = CookieHeader(response, HicUserSession.CookieName);
            var parsed = SetCookieHeaderValue.Parse(header);
            Assert.True(parsed.HttpOnly);
            Assert.Equal(secure, parsed.Secure);
            Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Lax, parsed.SameSite);
            var expires = parsed.Expires;
            Assert.NotNull(expires);
            Assert.InRange(expires.Value - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
            return header.Split(';')[0];
        }

        internal async Task<(string Cookie, string Token)> Csrf(string? cookie)
        {
            using var response = await Send(HttpMethod.Get, "/auth/csrf", cookie);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            return (CookieHeader(response, HicUserSession.AntiforgeryCookieName).Split(';')[0],
                json.GetProperty("requestToken").GetString()!);
        }

        private static string CookieHeader(HttpResponseMessage response, string name)
        {
            Assert.True(response.Headers.TryGetValues("Set-Cookie", out var headers));
            var matches = headers!.Where(value => value.StartsWith(name + "=", StringComparison.Ordinal)).ToArray();
            Assert.True(matches.Length == 1, "Expected exactly one named cookie; values withheld.");
            return matches[0];
        }

        internal async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? cookie,
            string? csrf = null, string origin = Origin)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Origin", origin);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (csrf is not null) request.Headers.Add(HicUserSession.CsrfHeaderName, csrf);
            return await client.SendAsync(request);
        }

        internal async Task AssertIdentity(string cookie, Guid expected)
        {
            using var response = await Send(HttpMethod.Get, "/account/me", cookie);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(expected, json.GetProperty("id").GetGuid());
        }

        internal async Task AssertRejected(string cookie)
        {
            using var account = await Send(HttpMethod.Get, "/account/me", cookie);
            Assert.Equal(HttpStatusCode.Unauthorized, account.StatusCode);
            using var personal = await Send(HttpMethod.Get, "/personal/tasks", cookie);
            Assert.Equal(HttpStatusCode.Unauthorized, personal.StatusCode);
            using var session = await Send(HttpMethod.Get, "/auth/session", cookie);
            Assert.Equal(HttpStatusCode.OK, session.StatusCode);
            var json = await session.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(json.GetProperty("authenticated").GetBoolean());
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            process.Dispose();
            var logs = await output + await error;
            Assert.False(logs.Contains("<masterKey", StringComparison.OrdinalIgnoreCase) ||
                logs.Contains("<value>", StringComparison.OrdinalIgnoreCase),
                "Data Protection key material must never appear in child-process logs; output withheld.");
        }
    }
}

public sealed class SessionRestartTheoryAttribute : TheoryAttribute
{
    public SessionRestartTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HIC_R1_TEST_POSTGRES")) ||
            Environment.GetEnvironmentVariable("HIC_R1_TEST_REDIS") != "127.0.0.1:26379")
            Skip = "Requires dedicated PostgreSQL and disposable loopback Redis via HIC_R1_TEST_POSTGRES/HIC_R1_TEST_REDIS.";
    }
}
