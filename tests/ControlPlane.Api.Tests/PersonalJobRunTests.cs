using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging;
using Hic.JobProviders;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ControlPlane.Api.Tests;

public class PersonalJobRunTests
{
    [Fact]
    public void OperatorKeyQuota_DefaultsToFiveDailyJobs()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

        Assert.Equal(5, OperatorKeyQuotaSettings.GetDailyLimit(configuration));
        configuration["ProviderQuota:DailyOperatorKeyJobLimit"] = "2";
        Assert.Equal(2, OperatorKeyQuotaSettings.GetDailyLimit(configuration));
    }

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
        Assert.Contains("Versioned product migration", PersonalJobSchema.MigrationSql, StringComparison.Ordinal);
        Assert.DoesNotContain("Not applied by Control Plane startup", PersonalJobSchema.MigrationSql, StringComparison.Ordinal);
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
                var calls = 0;
                var queue = new MemoryQueue();
                using var handler = new StubHandler((request, _) =>
                {
                    calls++;
                    Assert.Equal(key, request.Headers.Authorization?.Parameter);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"user-key-result\"}}]}", Encoding.UTF8, "application/json")
                    });
                });
                await using var app = await StartApp(cs, sessions, new JobProviderClient(handler), queue);
                using var ownerClient = await SignIn(app, owner.Id, ownerSession);
                using var otherClient = await SignIn(app, other.Id, otherSession);

                var unavailable = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "offline-mock" });
                Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
                await db.ExecuteAsync(PersonalJobSchema.MigrationSql);

                var missing = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "" });
                Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
                Assert.Contains("provider-required", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                await db.ExecuteAsync(OperatorKeyQuotaSchema.MigrationSql);

                var created = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "offline-mock" });
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var offline = await created.Content.ReadFromJsonAsync<PersonalJobRun>();
                Assert.NotNull(offline);
                Assert.Equal("Completed", offline.Status);
                Assert.StartsWith("HIC_OFFLINE_PROVIDER_OK", offline.Output, StringComparison.Ordinal);
                Assert.Equal(HttpStatusCode.NotFound, (await otherClient.GetAsync($"/personal/tasks/{taskId}/runs")).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest,
                    (await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "local-ollama" })).StatusCode);
                foreach (var missingProvider in new[] { "disabled", "DISABLED" })
                {
                    var disabled = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = missingProvider });
                    Assert.Equal(HttpStatusCode.BadRequest, disabled.StatusCode);
                    Assert.Contains("provider-required", await disabled.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                }

                var queued = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "groq" });
                Assert.Equal(HttpStatusCode.Created, queued.StatusCode);
                var executing = await queued.Content.ReadFromJsonAsync<PersonalJobRun>();
                Assert.NotNull(executing);
                Assert.Equal("Executing", executing.Status);
                Assert.Equal("groq", executing.ProviderId);
                var payload = Assert.Single(queue.Payloads);
                using (var document = JsonDocument.Parse(payload))
                {
                    Assert.Equal("groq", document.RootElement.GetProperty("providerId").GetString());
                    Assert.DoesNotContain(document.RootElement.EnumerateObject(),
                        property => property.Name.Contains("key", StringComparison.OrdinalIgnoreCase));
                }
                Assert.DoesNotContain(key, payload, StringComparison.Ordinal);

                var withUserKey = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs",
                    new { providerId = "groq", apiKey = key });
                Assert.Equal(HttpStatusCode.Created, withUserKey.StatusCode);
                var userRun = await withUserKey.Content.ReadFromJsonAsync<PersonalJobRun>();
                Assert.Equal("Completed", userRun!.Status);
                Assert.Equal("user-key-result", userRun.Output);
                Assert.DoesNotContain(key, await withUserKey.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                Assert.Single(queue.Payloads);
                Assert.Equal(1, calls);
                var persisted = await db.QuerySingleAsync<string>("""
                    select coalesce(string_agg(coalesce(provider_id, '') || coalesce(status, '') || coalesce(output_text, '') || coalesce(error_code, ''), ''), '')
                    from hic_personal_task_runs;
                    """);
                Assert.DoesNotContain(key, persisted, StringComparison.Ordinal);
            }
            finally
            {
                await db.ExecuteAsync("drop table if exists hic_operator_key_daily_usage restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_task_runs restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_tasks restrict;");
                await db.ExecuteAsync("drop table if exists hic_user_sessions restrict;");
                await db.ExecuteAsync("drop table if exists user_identities restrict;");
            }
        });
    }

    [PostgresFact]
    public async Task QueuedHostedRun_KeepsTheKeyOutOfRedisPostgresAndLogs()
    {
        const string userKey = "synthetic-provider-key";
        const string operatorKey = "operator-provider-key";
        const string modelKey = "model-provider-key-sentinel";
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, _) =>
        {
            try
            {
                await db.ExecuteAsync(UserIdentitySchema.MigrationSql);
                await db.ExecuteAsync(HicUserSessionSchema.MigrationSql);
                await db.ExecuteAsync(PersonalTaskSchema.MigrationSql);
                await db.ExecuteAsync(PersonalJobSchema.MigrationSql);
                await db.ExecuteAsync(OperatorKeyQuotaSchema.MigrationSql);
                var owner = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "alice@example.test", "alice")).Identity);
                var taskId = Guid.NewGuid();
                await db.ExecuteAsync("""
                    insert into hic_personal_tasks (id, owner_user_id, title, description, created_at_utc)
                    values (@taskId, @ownerId, 'Fix login', 'Cover the form.', now());
                    """, new { taskId, ownerId = owner.Id });
                var sessions = new HicUserSessionStore(cs);
                var ownerSession = Guid.NewGuid();
                await sessions.CreateAsync(ownerSession, owner.Id, DateTime.UtcNow.AddMinutes(10));
                var queue = new MemoryQueue();
                var logs = new List<string>();
                await using var app = await StartApp(cs, sessions, new JobProviderClient(new StubHandler((request, _) =>
                {
                    Assert.Equal(userKey, request.Headers.Authorization?.Parameter);
                    Assert.NotEqual(operatorKey, request.Headers.Authorization?.Parameter);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"user-key-result\"}}]}", Encoding.UTF8, "application/json")
                    });
                })), queue, logs);
                using var ownerClient = await SignIn(app, owner.Id, ownerSession);

                var withUserKey = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "groq", apiKey = userKey });
                Assert.Equal(HttpStatusCode.Created, withUserKey.StatusCode);
                var userRun = await withUserKey.Content.ReadFromJsonAsync<PersonalJobRun>();
                Assert.Equal("Completed", userRun!.Status);
                Assert.Equal("user-key-result", userRun.Output);
                Assert.DoesNotContain(userKey, await withUserKey.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                Assert.Empty(queue.Payloads);

                var queued = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "groq" });
                Assert.Equal(HttpStatusCode.Created, queued.StatusCode);
                var payload = Assert.Single(queue.Payloads);
                Assert.DoesNotContain(userKey, payload, StringComparison.Ordinal);
                Assert.DoesNotContain(operatorKey, payload, StringComparison.Ordinal);
                Assert.DoesNotContain(modelKey, payload, StringComparison.Ordinal);
                Assert.DoesNotContain("apiKey", payload, StringComparison.OrdinalIgnoreCase);

                var providerBodies = new List<string>();
                var keys = new MutableKeys { Value = operatorKey };
                var personal = new PersonalJobWorker(new JobProviderClient(new StubHandler(async (request, token) =>
                {
                    Assert.Equal(JobProviderCatalog.All.Single(option => option.Id == "groq").ChatCompletionsUri, request.RequestUri);
                    Assert.Equal(operatorKey, request.Headers.Authorization?.Parameter);
                    Assert.NotEqual(userKey, request.Headers.Authorization?.Parameter);
                    providerBodies.Add(await request.Content!.ReadAsStringAsync(token));
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"hosted-result-ok\"}}]}", Encoding.UTF8, "application/json")
                    };
                })), keys);
                var workerLogs = new List<string>();
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                var worker = new Worker(new CollectingLogger<Worker>(workerLogs), new ExplodingModel(), personal,
                    new ModelOptions("ollama", "http://127.0.0.1:11434", "llama3", modelKey, 30), address);
                using var workerHttp = new HttpClient();
                await worker.ProcessPersonalJobAsync(workerHttp, payload, CancellationToken.None);

                keys.Value = null;
                var missing = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "groq" });
                Assert.Equal(HttpStatusCode.Created, missing.StatusCode);
                await worker.ProcessPersonalJobAsync(workerHttp, Assert.Single(queue.Payloads.Skip(1)), CancellationToken.None);
                foreach (var providerId in new[] { "", "disabled", "DISABLED" })
                {
                    var rejected = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId });
                    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                    Assert.Contains("provider-required", await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                }

                Assert.Equal(2, queue.Payloads.Count);
                Assert.All(queue.Payloads, item =>
                {
                    Assert.DoesNotContain(userKey, item, StringComparison.Ordinal);
                    Assert.DoesNotContain(operatorKey, item, StringComparison.Ordinal);
                    Assert.DoesNotContain(modelKey, item, StringComparison.Ordinal);
                    Assert.Contains("\"providerId\":\"groq\"", item, StringComparison.Ordinal);
                });
                Assert.Single(providerBodies);
                Assert.DoesNotContain(userKey, providerBodies[0], StringComparison.Ordinal);
                Assert.DoesNotContain(operatorKey, providerBodies[0], StringComparison.Ordinal);
                Assert.DoesNotContain(modelKey, providerBodies[0], StringComparison.Ordinal);
                Assert.DoesNotContain("11434", providerBodies[0], StringComparison.Ordinal);
                var rows = (await db.QueryAsync<(string Status, string Output, string ErrorCode)>("""
                    select status, coalesce(output_text, ''), coalesce(error_code, '')
                    from hic_personal_task_runs
                    order by created_at_utc, id;
                    """)).ToArray();
                Assert.Equal(3, rows.Length);
                Assert.Contains(("Completed", "user-key-result", ""), rows);
                Assert.Contains(("Completed", "hosted-result-ok", ""), rows);
                Assert.Contains(("Failed", "", "provider-key-rejected"), rows);
                Assert.Equal(2, await db.QuerySingleAsync<int>("""
                    select coalesce(sum(job_count), 0)::int
                    from hic_operator_key_daily_usage
                    where owner_user_id = @ownerId;
                    """, new { ownerId = owner.Id }));
                var stored = await db.QuerySingleAsync<string>("""
                    select coalesce(string_agg(coalesce(t.title, '') || coalesce(t.description, '') || coalesce(r.provider_id, '') || coalesce(r.status, '') || coalesce(r.output_text, '') || coalesce(r.error_code, ''), ''), '')
                    from hic_personal_task_runs r
                    join hic_personal_tasks t on t.id = r.task_id;
                    """);
                var listed = await ownerClient.GetStringAsync($"/personal/tasks/{taskId}/runs");
                foreach (var secret in new[] { userKey, operatorKey, modelKey })
                {
                    Assert.DoesNotContain(secret, stored, StringComparison.Ordinal);
                    Assert.DoesNotContain(secret, listed, StringComparison.Ordinal);
                    Assert.DoesNotContain(logs, line => line.Contains(secret, StringComparison.Ordinal));
                    Assert.DoesNotContain(workerLogs, line => line.Contains(secret, StringComparison.Ordinal));
                }
            }
            finally
            {
                await db.ExecuteAsync("drop table if exists hic_operator_key_daily_usage restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_task_runs restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_tasks restrict;");
                await db.ExecuteAsync("drop table if exists hic_user_sessions restrict;");
                await db.ExecuteAsync("drop table if exists user_identities restrict;");
            }
        });
    }

    [PostgresFact]
    public async Task OperatorKeyQuota_RejectsAtLimitAndIsolatesAccountsAndUtcDays()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, _) =>
        {
            try
            {
                await db.ExecuteAsync(UserIdentitySchema.MigrationSql);
                await db.ExecuteAsync(HicUserSessionSchema.MigrationSql);
                await db.ExecuteAsync(PersonalTaskSchema.MigrationSql);
                await db.ExecuteAsync(PersonalJobSchema.MigrationSql);
                await db.ExecuteAsync(OperatorKeyQuotaSchema.MigrationSql);
                var owner = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "alice@example.test", "alice")).Identity);
                var other = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "bob@example.test", "bob")).Identity);
                var ownerTaskId = Guid.NewGuid();
                var otherTaskId = Guid.NewGuid();
                await db.ExecuteAsync("""
                    insert into hic_personal_tasks (id, owner_user_id, title, description, created_at_utc)
                    values (@ownerTaskId, @ownerId, 'Owner task', '', now()),
                           (@otherTaskId, @otherId, 'Other task', '', now());
                    """, new { ownerTaskId, ownerId = owner.Id, otherTaskId, otherId = other.Id });
                var sessions = new HicUserSessionStore(cs);
                var ownerSession = Guid.NewGuid();
                var otherSession = Guid.NewGuid();
                await sessions.CreateAsync(ownerSession, owner.Id, DateTime.UtcNow.AddMinutes(10));
                await sessions.CreateAsync(otherSession, other.Id, DateTime.UtcNow.AddMinutes(10));
                var queue = new MemoryQueue();
                using var handler = new StubHandler((request, _) =>
                {
                    Assert.Equal("synthetic-user-key", request.Headers.Authorization?.Parameter);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"user-key-result\"}}]}", Encoding.UTF8, "application/json")
                    });
                });
                await using var app = await StartApp(cs, sessions, new JobProviderClient(handler), queue, dailyOperatorKeyJobLimit: 2);
                using var ownerClient = await SignIn(app, owner.Id, ownerSession);
                using var otherClient = await SignIn(app, other.Id, otherSession);

                var first = await ownerClient.PostAsJsonAsync($"/personal/tasks/{ownerTaskId}/runs", new { providerId = "groq" });
                Assert.Equal(HttpStatusCode.Created, first.StatusCode);
                Assert.False(queue.LastCancellationToken.CanBeCanceled);
                var second = await ownerClient.PostAsJsonAsync($"/personal/tasks/{ownerTaskId}/runs", new { providerId = "groq" });
                Assert.Equal(HttpStatusCode.Created, second.StatusCode);
                Assert.Equal(2, queue.Payloads.Count);
                Assert.Equal(2, await db.QuerySingleAsync<int>("""
                    select coalesce(sum(job_count), 0)::int
                    from hic_operator_key_daily_usage
                    where owner_user_id = @ownerId;
                    """, new { ownerId = owner.Id }));

                var atLimit = await ownerClient.PostAsJsonAsync($"/personal/tasks/{ownerTaskId}/runs", new { providerId = "groq" });
                Assert.Equal(HttpStatusCode.TooManyRequests, atLimit.StatusCode);
                Assert.Equal("provider-quota-exceeded", (await atLimit.Content.ReadFromJsonAsync<QuotaError>())!.Error);
                Assert.Equal(2, queue.Payloads.Count);

                var userKeyRun = await ownerClient.PostAsJsonAsync($"/personal/tasks/{ownerTaskId}/runs",
                    new { providerId = "groq", apiKey = "synthetic-user-key" });
                Assert.Equal(HttpStatusCode.Created, userKeyRun.StatusCode);
                Assert.Equal(2, queue.Payloads.Count);

                var otherAccount = await otherClient.PostAsJsonAsync($"/personal/tasks/{otherTaskId}/runs", new { providerId = "groq" });
                Assert.Equal(HttpStatusCode.Created, otherAccount.StatusCode);
                Assert.Equal(3, queue.Payloads.Count);

                var quota = new SqlOperatorKeyQuotaStore(cs);
                var testDate = new DateOnly(2020, 1, 1);
                Assert.True(await quota.TryConsumeAsync(owner.Id, testDate, 2, CancellationToken.None));
                Assert.True(await quota.TryConsumeAsync(owner.Id, testDate, 2, CancellationToken.None));
                Assert.False(await quota.TryConsumeAsync(owner.Id, testDate, 2, CancellationToken.None));
                Assert.True(await quota.TryConsumeAsync(other.Id, testDate, 2, CancellationToken.None));
                Assert.True(await quota.TryConsumeAsync(owner.Id, testDate.AddDays(1), 2, CancellationToken.None));
            }
            finally
            {
                await db.ExecuteAsync("drop table if exists hic_operator_key_daily_usage restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_task_runs restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_tasks restrict;");
                await db.ExecuteAsync("drop table if exists hic_user_sessions restrict;");
                await db.ExecuteAsync("drop table if exists user_identities restrict;");
            }
        });
    }

    [PostgresFact]
    public async Task OperatorKeyQuota_EnqueueFailureRefundsUsage()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, _) =>
        {
            try
            {
                await db.ExecuteAsync(UserIdentitySchema.MigrationSql);
                await db.ExecuteAsync(HicUserSessionSchema.MigrationSql);
                await db.ExecuteAsync(PersonalTaskSchema.MigrationSql);
                await db.ExecuteAsync(PersonalJobSchema.MigrationSql);
                await db.ExecuteAsync(OperatorKeyQuotaSchema.MigrationSql);
                var owner = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "alice@example.test", "alice")).Identity);
                var taskId = Guid.NewGuid();
                await db.ExecuteAsync("""
                    insert into hic_personal_tasks (id, owner_user_id, title, description, created_at_utc)
                    values (@taskId, @ownerId, 'Owner task', '', now());
                    """, new { taskId, ownerId = owner.Id });
                var sessions = new HicUserSessionStore(cs);
                var ownerSession = Guid.NewGuid();
                await sessions.CreateAsync(ownerSession, owner.Id, DateTime.UtcNow.AddMinutes(10));
                var queue = new MemoryQueue { FailOnEnqueue = true };
                await using var app = await StartApp(cs, sessions, new JobProviderClient(), queue, dailyOperatorKeyJobLimit: 1);
                using var ownerClient = await SignIn(app, owner.Id, ownerSession);

                var response = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "groq" });

                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.Empty(queue.Payloads);
                Assert.Equal("Failed", await db.QuerySingleAsync<string>("""
                    select status from hic_personal_task_runs where task_id = @taskId;
                    """, new { taskId }));
                Assert.Equal(0, await db.QuerySingleAsync<int>("""
                    select coalesce(sum(job_count), 0)::int
                    from hic_operator_key_daily_usage
                    where owner_user_id = @ownerId;
                    """, new { ownerId = owner.Id }));
            }
            finally
            {
                await db.ExecuteAsync("drop table if exists hic_operator_key_daily_usage restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_task_runs restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_tasks restrict;");
                await db.ExecuteAsync("drop table if exists hic_user_sessions restrict;");
                await db.ExecuteAsync("drop table if exists user_identities restrict;");
            }
        });
    }

    [PostgresFact]
    public async Task OperatorKeyQuota_StartFailureRefundsUsage()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, _) =>
        {
            try
            {
                await db.ExecuteAsync(UserIdentitySchema.MigrationSql);
                await db.ExecuteAsync(HicUserSessionSchema.MigrationSql);
                await db.ExecuteAsync(PersonalTaskSchema.MigrationSql);
                await db.ExecuteAsync(PersonalJobSchema.MigrationSql);
                await db.ExecuteAsync(OperatorKeyQuotaSchema.MigrationSql);
                await db.ExecuteAsync("""
                    create function reject_personal_job_run() returns trigger language plpgsql as $$
                    begin
                        return null;
                    end;
                    $$;
                    create trigger reject_personal_job_run
                    before insert on hic_personal_task_runs
                    for each row execute function reject_personal_job_run();
                    """);
                var owner = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "alice@example.test", "alice")).Identity);
                var taskId = Guid.NewGuid();
                await db.ExecuteAsync("""
                    insert into hic_personal_tasks (id, owner_user_id, title, description, created_at_utc)
                    values (@taskId, @ownerId, 'Owner task', '', now());
                    """, new { taskId, ownerId = owner.Id });
                var sessions = new HicUserSessionStore(cs);
                var ownerSession = Guid.NewGuid();
                await sessions.CreateAsync(ownerSession, owner.Id, DateTime.UtcNow.AddMinutes(10));
                var queue = new MemoryQueue();
                await using var app = await StartApp(cs, sessions, new JobProviderClient(), queue, dailyOperatorKeyJobLimit: 1);
                using var ownerClient = await SignIn(app, owner.Id, ownerSession);

                var response = await ownerClient.PostAsJsonAsync($"/personal/tasks/{taskId}/runs", new { providerId = "groq" });

                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.Empty(queue.Payloads);
                Assert.Equal(0, await db.QuerySingleAsync<int>("""
                    select count(*)::int from hic_personal_task_runs where task_id = @taskId;
                    """, new { taskId }));
                Assert.Equal(0, await db.QuerySingleAsync<int>("""
                    select coalesce(sum(job_count), 0)::int
                    from hic_operator_key_daily_usage
                    where owner_user_id = @ownerId;
                    """, new { ownerId = owner.Id }));
            }
            finally
            {
                await db.ExecuteAsync("drop table if exists hic_personal_task_runs restrict;");
                await db.ExecuteAsync("drop function if exists reject_personal_job_run() restrict;");
                await db.ExecuteAsync("drop table if exists hic_operator_key_daily_usage restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_tasks restrict;");
                await db.ExecuteAsync("drop table if exists hic_user_sessions restrict;");
                await db.ExecuteAsync("drop table if exists user_identities restrict;");
            }
        });
    }

    [PostgresFact]
    public async Task OperatorKeyQuota_RefundIsScopedToUtcDayAndNeverGoesBelowZero()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, _) =>
        {
            try
            {
                await db.ExecuteAsync(UserIdentitySchema.MigrationSql);
                await db.ExecuteAsync(OperatorKeyQuotaSchema.MigrationSql);
                var owner = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "alice@example.test", "alice")).Identity);
                var quota = new SqlOperatorKeyQuotaStore(cs);
                var consumedDay = new DateOnly(2026, 12, 1);
                var nextDay = consumedDay.AddDays(1);
                Assert.True(await quota.TryConsumeAsync(owner.Id, consumedDay, 1, CancellationToken.None));
                Assert.True(await quota.TryConsumeAsync(owner.Id, nextDay, 1, CancellationToken.None));

                await quota.RefundAsync(owner.Id, consumedDay, CancellationToken.None);
                await quota.RefundAsync(owner.Id, consumedDay, CancellationToken.None);

                Assert.Equal(0, await db.QuerySingleAsync<int>("""
                    select count(*)::int
                    from hic_operator_key_daily_usage
                    where owner_user_id = @ownerId and usage_date_utc = cast(@consumedDay as date);
                    """, new { ownerId = owner.Id, consumedDay = consumedDay.ToString("yyyy-MM-dd") }));
                Assert.Equal(1, await db.QuerySingleAsync<int>("""
                    select job_count
                    from hic_operator_key_daily_usage
                    where owner_user_id = @ownerId and usage_date_utc = cast(@nextDay as date);
                    """, new { ownerId = owner.Id, nextDay = nextDay.ToString("yyyy-MM-dd") }));

                var concurrentDay = nextDay.AddDays(1);
                Assert.True(await quota.TryConsumeAsync(owner.Id, concurrentDay, 2, CancellationToken.None));
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task Refund()
                {
                    await start.Task;
                    await quota.RefundAsync(owner.Id, concurrentDay, CancellationToken.None);
                }
                async Task Consume()
                {
                    await start.Task;
                    Assert.True(await quota.TryConsumeAsync(owner.Id, concurrentDay, 2, CancellationToken.None));
                }

                var refundTask = Refund();
                var consumeTask = Consume();
                start.SetResult();
                await Task.WhenAll(refundTask, consumeTask);

                Assert.Equal(1, await db.QuerySingleAsync<int>("""
                    select job_count
                    from hic_operator_key_daily_usage
                    where owner_user_id = @ownerId and usage_date_utc = cast(@concurrentDay as date);
                    """, new { ownerId = owner.Id, concurrentDay = concurrentDay.ToString("yyyy-MM-dd") }));
            }
            finally
            {
                await db.ExecuteAsync("drop table if exists hic_operator_key_daily_usage restrict;");
                await db.ExecuteAsync("drop table if exists user_identities restrict;");
            }
        });
    }

    private sealed record QuotaError(string Error);

    private static async Task<WebApplication> StartApp(string connectionString, HicUserSessionStore sessions, IJobProviderClient client,
        IPersonalJobQueue? queue = null, List<string>? logs = null, int dailyOperatorKeyJobLimit = 5)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        if (logs is not null)
        {
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.Logging.AddProvider(new CollectingLoggerProvider(logs));
        }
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
        PersonalJobEndpoints.Map(app, connectionString, "https://hic.example.test", client, queue, dailyOperatorKeyJobLimit);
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

    private sealed class MemoryQueue : IPersonalJobQueue
    {
        internal List<string> Payloads { get; } = [];
        internal bool FailOnEnqueue { get; init; }
        internal CancellationToken LastCancellationToken { get; private set; }

        public Task EnqueueAsync(string payload, CancellationToken cancellationToken)
        {
            LastCancellationToken = cancellationToken;
            if (FailOnEnqueue)
                throw new InvalidOperationException("Queue is unavailable.");
            Payloads.Add(payload);
            return Task.CompletedTask;
        }
    }

    private sealed class MutableKeys : IJobProviderKeySource
    {
        internal string? Value { get; set; }
        public string? Resolve(string providerId) => Value;
    }

    private sealed class ExplodingModel : IModelClient
    {
        public Task<ModelResult> GenerateAsync(string prompt, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("MODEL_PROVIDER must not execute a selected personal job.");
    }

    private sealed class CollectingLoggerProvider(List<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CollectingLogger<string>(lines);
        public void Dispose() { }
    }

    private sealed class CollectingLogger<T>(List<string> lines) : ILogger<T>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lines.Add(formatter(state, exception));
            if (exception is not null)
                lines.Add(exception.ToString());
        }

        private sealed class NullScope : IDisposable
        {
            internal static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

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
