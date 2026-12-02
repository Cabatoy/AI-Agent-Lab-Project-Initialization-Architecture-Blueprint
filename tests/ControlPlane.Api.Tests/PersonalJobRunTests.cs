using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Dapper;
using Hic.JobProviders;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ControlPlane.Api.Tests;

public class PersonalJobRunTests
{
    [Fact]
    public void Catalog_ShowsHostedChoicesAndKeepsLocalProvidersUnselectable()
    {
        var selectable = JobProviderCatalog.All.Where(option => option.Selectable).Select(option => option.Id).ToArray();
        Assert.Equal(["groq", "gemini", "openrouter", "offline-mock"], selectable);
        Assert.Equal(["groq", "gemini", "openrouter"], JobProviderCatalog.All
            .Where(option => option.Availability == JobProviderAvailability.HostedFree)
            .Select(option => option.Id));
        Assert.All(new[] { "groq", "gemini", "openrouter" }, id =>
            Assert.True(JobProviderCatalog.TryGetSelectable(id, out _)));
        Assert.DoesNotContain(JobProviderCatalog.All, option => option.Id == "disabled");
        Assert.All(JobProviderCatalog.All.Where(option => option.Availability == JobProviderAvailability.ReservedLocal),
            option => Assert.False(option.Selectable));
        Assert.DoesNotContain("api_key", PersonalJobSchema.MigrationSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Not applied by Control Plane startup", PersonalJobSchema.MigrationSql, StringComparison.Ordinal);
        Assert.All(JobProviderCatalog.All.Where(option => option.ChatCompletionsUri is not null),
            option => Assert.True(JobProviderCatalog.IsAllowlistedEndpoint(option.ChatCompletionsUri!)));
    }

    [Fact]
    public async Task OfflineProvider_IsDeterministicAndDoesNotUseTheNetwork()
    {
        var calls = 0;
        using var handler = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var client = new JobProviderClient(handler);
        var option = JobProviderCatalog.All.Single(item => item.Id == JobProviderCatalog.OfflineMockId);
        var prompt = JobProviderCatalog.BuildPrompt("Title", "Body");

        var first = await client.CompleteAsync(option, prompt, null, CancellationToken.None);
        var second = await client.CompleteAsync(option, prompt, null, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.True(first.Succeeded);
        Assert.Equal(JobProviderCatalog.OfflineOutput(prompt), first.Output);
        Assert.Equal(first.Output, second.Output);
        Assert.StartsWith("HIC_OFFLINE_PROVIDER_OK\nsha256=", first.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostedProvider_ReadsOnlyMessageContentAndHidesSecrets()
    {
        const string key = "synthetic-provider-key";
        const string bodySecret = "upstream-secret-body";
        using var handler = new StubHandler((request, _) =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(key, request.Headers.Authorization?.Parameter);
            var response = request.RequestUri!.Host == "api.groq.com"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"choices":[{"message":{"content":"hosted-result-ok"},"secret":"{{bodySecret}}"}]}""", Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent(bodySecret + key)
                };
            return Task.FromResult(response);
        });
        var client = new JobProviderClient(handler);
        var groq = JobProviderCatalog.All.Single(item => item.Id == "groq");
        var gemini = JobProviderCatalog.All.Single(item => item.Id == "gemini");

        var ok = await client.CompleteAsync(groq, "prompt", key, CancellationToken.None);
        var rejected = await client.CompleteAsync(gemini, "prompt", key, CancellationToken.None);

        Assert.Equal("hosted-result-ok", ok.Output);
        Assert.DoesNotContain(key, ok.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(bodySecret, ok.Output, StringComparison.Ordinal);
        Assert.Equal("provider-key-rejected", rejected.ErrorCode);
        Assert.Null(rejected.Output);
    }

    [Fact]
    public async Task HostedProvider_DoesNotFollowRedirectsOrAcceptAnUnlistedEndpoint()
    {
        var calls = 0;
        using var handler = new StubHandler((_, _) =>
        {
            calls++;
            var redirected = new HttpResponseMessage(HttpStatusCode.Redirect);
        redirected.Headers.Location = new Uri("https://api.groq.com/openai/v1/chat/completions");
        redirected.Content = new StringContent("redirect-secret");
        return Task.FromResult(redirected);
        });
        var client = new JobProviderClient(handler);
        var groq = JobProviderCatalog.All.Single(item => item.Id == "groq");
        var redirected = await client.CompleteAsync(groq, "prompt", "synthetic-provider-key", CancellationToken.None);
        var forged = new JobProviderOption("groq", "Groq", JobProviderAvailability.HostedFree, true, true,
            JobProviderTransport.OpenAiChatCompletions, "model", "127.0.0.1",
            new Uri("http://127.0.0.1/chat"), "forged");
        var blocked = await client.CompleteAsync(forged, "prompt", "synthetic-provider-key", CancellationToken.None);

        Assert.Equal("provider-request-failed", redirected.ErrorCode);
        Assert.Equal("provider-not-selectable", blocked.ErrorCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Runner_CompletesOfflineWithoutRetainingAKeyAndRejectsPhaseTwo()
    {
        var store = new MemoryJobStore();
        var task = new OwnedPersonalTask(Guid.NewGuid(), "Fix the login", "Add a test.");
        store.Tasks.Add(task);
        var runner = new PersonalJobRunner(new JobProviderClient());

        var completed = await runner.ExecuteAsync(store, Guid.NewGuid(), task, "offline-mock", null, CancellationToken.None);
        var stored = Assert.Single(store.Runs);

        Assert.Equal("Completed", completed.Status);
        Assert.Equal(JobProviderCatalog.OfflineOutput(JobProviderCatalog.BuildPrompt(task.Title, task.Description)), completed.Output);
        Assert.Equal(completed.Output, stored.Output);
        await Assert.ThrowsAsync<JobRequestRejectedException>(() =>
            runner.ExecuteAsync(store, Guid.NewGuid(), task, "local-ollama", null, CancellationToken.None));
        foreach (var missing in new string?[] { null, "", " ", "disabled", "DISABLED" })
        {
            var rejected = await Assert.ThrowsAsync<JobRequestRejectedException>(() =>
                runner.ExecuteAsync(store, Guid.NewGuid(), task, missing, null, CancellationToken.None));
            Assert.Equal("provider-required", rejected.ErrorCode);
        }
        Assert.Single(store.Runs);
        await Assert.ThrowsAsync<JobRequestRejectedException>(() =>
            runner.ExecuteAsync(store, Guid.NewGuid(), task, "groq", null, CancellationToken.None));
        Assert.Single(store.Runs);
    }

    [Fact]
    public async Task AnonymousJobRequests_AreRejectedWithoutADatabase()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAntiforgery();
        builder.Services.AddAuthentication(HicUserSession.Scheme).AddCookie(HicUserSession.Scheme, options =>
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = 401;
                return Task.CompletedTask;
            });
        builder.Services.AddAuthorization(options => options.AddPolicy("HicUser", policy =>
            policy.AddAuthenticationSchemes(HicUserSession.Scheme).RequireAuthenticatedUser()));
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        PersonalJobEndpoints.Map(app, "invalid", "https://hic.example.test");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/personal/providers")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync($"/personal/tasks/{Guid.NewGuid()}/runs", new { providerId = "offline-mock" })).StatusCode);
    }

    [PostgresFact]
    public async Task OwnedRun_StoresOutputWithoutTheKeyAndHidesItFromAnotherAccount()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, _) =>
        {
            try
            {
                await db.ExecuteAsync(UserIdentitySchema.MigrationSql);
                await db.ExecuteAsync(HicUserSessionSchema.MigrationSql);
                await db.ExecuteAsync(PersonalTaskSchema.MigrationSql);
                var owner = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "alice@example.test", "alice")).Identity);
                var other = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "bob@example.test", "bob")).Identity);
                var taskId = Guid.NewGuid();
                await db.ExecuteAsync("""
                    insert into hic_personal_tasks (id, owner_user_id, title, description, created_at_utc)
                    values (@taskId, @ownerId, 'Fix login', 'Cover the form.', now());
                    """, new { taskId, ownerId = owner.Id });
                var sessions = new HicUserSessionStore(cs);
                var ownerSession = Guid.NewGuid();
                var otherSession = Guid.NewGuid();
                await sessions.CreateAsync(ownerSession, owner.Id, DateTime.UtcNow.AddMinutes(10));
                await sessions.CreateAsync(otherSession, other.Id, DateTime.UtcNow.AddMinutes(10));
                const string key = "synthetic-provider-key";
                using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"hosted-result-ok\"}}]}", Encoding.UTF8, "application/json")
                }));
                await using var app = await StartApp(cs, sessions, new JobProviderClient(handler));
                using var ownerClient = await SignIn(app, owner.Id, ownerSession);
                using var otherClient = await SignIn(app, other.Id, otherSession);

                var unavailable = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "offline-mock" });
                Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
                await db.ExecuteAsync(PersonalJobSchema.MigrationSql);

                var missing = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "" });
                Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
                Assert.Contains("provider-required", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);

                var created = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "offline-mock" });
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var offline = await created.Content.ReadFromJsonAsync<PersonalJobRun>();
                Assert.NotNull(offline);
                Assert.Equal("Completed", offline.Status);
                Assert.StartsWith("HIC_OFFLINE_PROVIDER_OK", offline.Output, StringComparison.Ordinal);
                Assert.Equal(HttpStatusCode.NotFound, (await otherClient.GetAsync($"/personal/tasks/{taskId}/runs")).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest,
                    (await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "groq" })).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest,
                    (await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "local-ollama" })).StatusCode);

                var hosted = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs",
                    new { providerId = "groq", apiKey = key });
                Assert.Equal(HttpStatusCode.Created, hosted.StatusCode);
                var hostedRun = await hosted.Content.ReadFromJsonAsync<PersonalJobRun>();
                Assert.Equal("hosted-result-ok", hostedRun!.Output);
                var persisted = await db.QuerySingleAsync<string>("""
                    select coalesce(provider_id, '') || coalesce(status, '') || coalesce(output_text, '') || coalesce(error_code, '')
                    from hic_personal_task_runs where id = @id;
                    """, new { id = hostedRun.Id });
                Assert.DoesNotContain(key, persisted, StringComparison.Ordinal);
                Assert.DoesNotContain(key, hostedRun.Output, StringComparison.Ordinal);
            }
            finally
            {
                await db.ExecuteAsync("drop table if exists hic_personal_task_runs restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_tasks restrict;");
                await db.ExecuteAsync("drop table if exists hic_user_sessions restrict;");
                await db.ExecuteAsync("drop table if exists user_identities restrict;");
            }
        });
    }

    private static async Task<WebApplication> StartApp(string connectionString, HicUserSessionStore sessions, IJobProviderClient client)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAntiforgery(options => options.HeaderName = HicUserSession.CsrfHeaderName);
        builder.Services.AddAuthentication(HicUserSession.Scheme).AddCookie(HicUserSession.Scheme, options =>
        {
            options.Events.OnValidatePrincipal = async context =>
            {
                if (!HicUserSessionStore.TryGetSession(context.Principal!, out var session, out var user) ||
                    !await sessions.IsActiveAsync(session, user))
                    context.RejectPrincipal();
            };
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = 401;
                return Task.CompletedTask;
            };
        });
        builder.Services.AddAuthorization(options => options.AddPolicy("HicUser", policy =>
            policy.AddAuthenticationSchemes(HicUserSession.Scheme).RequireAuthenticatedUser()));
        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/test-login/{user:guid}/{session:guid}", async (HttpContext context, Guid user, Guid session) =>
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.ToString()),
                new Claim(HicUserSession.SessionClaim, session.ToString())
            ], HicUserSession.Scheme));
            await context.SignInAsync(HicUserSession.Scheme, principal);
        });
        app.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));
        PersonalJobEndpoints.Map(app, connectionString, "https://hic.example.test", client);
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpClient> SignIn(WebApplication app, Guid userId, Guid sessionId)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var client = new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = new Uri(address) };
        await client.GetAsync($"/test-login/{userId}/{sessionId}");
        client.DefaultRequestHeaders.Add("Origin", "https://hic.example.test");
        var csrf = await client.GetFromJsonAsync<CsrfResult>("/csrf");
        client.DefaultRequestHeaders.Add(HicUserSession.CsrfHeaderName, csrf!.Token);
        return client;
    }

    private sealed record CsrfResult(string Token);

    private sealed class MemoryJobStore : IPersonalJobStore
    {
        internal List<OwnedPersonalTask> Tasks { get; } = [];
        internal List<PersonalJobRun> Runs { get; } = [];

        public Task<bool> IsReadyAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<OwnedPersonalTask?> FindOwnedTaskAsync(Guid ownerId, Guid taskId, CancellationToken cancellationToken) =>
            Task.FromResult(Tasks.SingleOrDefault(task => task.Id == taskId));

        public Task<PersonalJobRun?> StartAsync(Guid ownerId, Guid taskId, string providerId, DateTime createdAtUtc, CancellationToken cancellationToken)
        {
            if (Tasks.All(task => task.Id != taskId))
                return Task.FromResult<PersonalJobRun?>(null);
            var run = new PersonalJobRun(Guid.NewGuid(), taskId, providerId, "Executing", null, null, createdAtUtc, null);
            Runs.Add(run);
            return Task.FromResult<PersonalJobRun?>(run);
        }

        public Task<PersonalJobRun?> FinishAsync(Guid ownerId, Guid runId, string status, string? output, string? errorCode, DateTime completedAtUtc, CancellationToken cancellationToken)
        {
            var index = Runs.FindIndex(run => run.Id == runId);
            if (index < 0)
                return Task.FromResult<PersonalJobRun?>(null);
            var updated = Runs[index] with { Status = status, Output = output, ErrorCode = errorCode, CompletedAtUtc = completedAtUtc };
            Runs[index] = updated;
            return Task.FromResult<PersonalJobRun?>(updated);
        }

        public Task<IReadOnlyList<PersonalJobRun>> ListAsync(Guid ownerId, Guid taskId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PersonalJobRun>>(Runs.Where(run => run.TaskId == taskId).ToArray());
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

        internal StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        {
            _send = send;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _send(request, cancellationToken);
    }
}
