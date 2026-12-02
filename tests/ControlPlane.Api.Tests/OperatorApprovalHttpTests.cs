using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using StackExchange.Redis;

namespace ControlPlane.Api.Tests;

public sealed class OperatorApprovalHttpFactAttribute : FactAttribute
{
    public OperatorApprovalHttpFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HIC_R1_TEST_POSTGRES")) ||
            Environment.GetEnvironmentVariable("HIC_R1_TEST_REDIS") != "127.0.0.1:26379")
            Skip = "Requires dedicated PostgreSQL and disposable loopback Redis via HIC_R1_TEST_POSTGRES/HIC_R1_TEST_REDIS.";
    }
}

[Trait("Category", "PostgreSQLIntegration")]
public class OperatorApprovalHttpTests
{
    [OperatorApprovalHttpFact]
    public async Task LegacyEndpoints_RequireOperatorAndApprovalQueuesExactlyOnce()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, id) =>
        {
            await db.ExecuteAsync("""
                alter table tasks add column title text not null default 'Operator test',
                    add column description text not null default 'Synthetic fixture',
                    add column created_at_utc timestamptz not null default now();
                update tasks set status = 'Draft';
                """);
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HumanInControl.sln")))
                directory = directory.Parent;
            Assert.NotNull(directory);
            await db.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(directory.FullName,
                "src", "ControlPlane", "Migrations", "004-local-health-runner.sql")));
            using var redis = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:26379,defaultDatabase=15");
            var queue = redis.GetDatabase();
            const string key = "agentlab:task-queue";
            Assert.Equal(0, await queue.ListLengthAsync(key));
            try
            {
                await using (var unavailable = await ApiProcess.StartAsync(cs, null))
                    await AssertProtected(unavailable.Client, id, HttpStatusCode.ServiceUnavailable);

                var bootstrap = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                await using var api = await ApiProcess.StartAsync(cs, bootstrap);
                await AssertProtected(api.Client, id, HttpStatusCode.Unauthorized);
                api.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                    "Bearer", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
                await AssertProtected(api.Client, id, HttpStatusCode.Unauthorized);
                api.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bootstrap);
                await AssertProtected(api.Client, id, HttpStatusCode.Unauthorized);
                Assert.Equal("Draft", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
                Assert.Equal(0, await db.QuerySingleAsync<int>("select count(*)::int from task_status_transitions"));
                Assert.Equal(0, await db.QuerySingleAsync<int>("select count(*)::int from execution_plans"));
                Assert.Equal(0, await queue.ListLengthAsync(key));

                api.Client.DefaultRequestHeaders.Authorization = null;
                using var sessionBody = new StringContent(
                    JsonSerializer.Serialize(new { bootstrapToken = bootstrap }), Encoding.UTF8, "application/json");
                using var sessionResponse = await api.Client.PostAsync("/local-runner/session", sessionBody);
                Assert.Equal(HttpStatusCode.OK, sessionResponse.StatusCode);
                var session = await sessionResponse.Content.ReadFromJsonAsync<Session>();
                Assert.NotNull(session);
                api.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

                using var notFound = await api.Client.PostAsync($"/tasks/{Guid.NewGuid()}/approve", null);
                Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
                using var approved = await api.Client.PostAsync($"/tasks/{id}/approve", null);
                Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
                using var duplicate = await api.Client.PostAsync($"/tasks/{id}/approve", null);
                Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
                Assert.Equal("Approved", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
                Assert.Equal(id.ToString(), (await queue.ListGetByIndexAsync(key, 0)).ToString());
                Assert.Equal(1, await queue.ListLengthAsync(key));
                Assert.Equal(1, await db.QuerySingleAsync<int>(
                    "select count(*)::int from task_status_transitions where source='ApproveTask'"));
                await db.ExecuteAsync("update tasks set status='Completed' where id=@id", new { id });
                using var nonDraft = await api.Client.PostAsync($"/tasks/{id}/approve", null);
                Assert.Equal(HttpStatusCode.Conflict, nonDraft.StatusCode);
                await db.ExecuteAsync("update tasks set status='Approved' where id=@id", new { id });

                using var status = await api.Client.PostAsJsonAsync($"/tasks/{id}/status",
                    new { status = "Blocked", expectedStatus = "Approved" });
                Assert.Equal(HttpStatusCode.OK, status.StatusCode);
                await db.ExecuteAsync("update tasks set status='Failed' where id=@id", new { id });
                using var retry = await api.Client.PostAsync($"/tasks/{id}/retry", null);
                Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
                Assert.Equal("Retrying", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
                using var generated = await api.Client.PostAsJsonAsync("/plans/generate", new { requestTitle = "Synthetic plan" });
                Assert.Equal(HttpStatusCode.Created, generated.StatusCode);
                var plan = await generated.Content.ReadFromJsonAsync<Plan>();
                Assert.NotNull(plan);
                using var planApproved = await api.Client.PostAsync($"/plans/{plan.Id}/approve", null);
                Assert.Equal(HttpStatusCode.OK, planApproved.StatusCode);
                using var plans = await api.Client.GetAsync("/plans");
                Assert.Equal(HttpStatusCode.OK, plans.StatusCode);
                using var personal = await api.Client.GetAsync("/personal/tasks");
                Assert.Equal(HttpStatusCode.Unauthorized, personal.StatusCode);
            }
            finally
            {
                await queue.ListRemoveAsync(key, id.ToString());
                await db.ExecuteAsync("""
                    drop table if exists execution_plans restrict;
                    drop table native_health_run_audit restrict;
                    drop table native_health_runs restrict;
                    drop function hic_reject_native_health_audit_mutation() restrict;
                    """);
            }
        });
    }

    private static async Task AssertProtected(HttpClient client, Guid id, HttpStatusCode expected)
    {
        using var approve = await client.PostAsync($"/tasks/{id}/approve", null);
        Assert.Equal(expected, approve.StatusCode);
        using var retry = await client.PostAsync($"/tasks/{id}/retry", null);
        Assert.Equal(expected, retry.StatusCode);
        using var status = await client.PostAsJsonAsync($"/tasks/{id}/status", new { status = "Blocked" });
        Assert.Equal(expected, status.StatusCode);
        using var generate = await client.PostAsJsonAsync("/plans/generate", new { requestTitle = "Synthetic plan" });
        Assert.Equal(expected, generate.StatusCode);
        using var planApprove = await client.PostAsync($"/plans/{id}/approve", null);
        Assert.Equal(expected, planApprove.StatusCode);
        using var plans = await client.GetAsync("/plans");
        Assert.Equal(expected, plans.StatusCode);
    }

    private sealed record Session(string AccessToken);
    private sealed record Plan(Guid Id);

    private sealed class ApiProcess(Process process, HttpClient client) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        internal static async Task<ApiProcess> StartAsync(string cs, string? bootstrap)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            start.ArgumentList.Add(typeof(LocalOperatorSessions).Assembly.Location);
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
            start.Environment["ASPNETCORE_HOSTINGSTARTUPASSEMBLIES"] = "";
            start.Environment["ConnectionStrings__Postgres"] = cs;
            start.Environment["ConnectionStrings__Redis"] = "127.0.0.1:26379,defaultDatabase=15";
            start.Environment["DatabaseMigrations__Enabled"] = "false";
            start.Environment["HIC_LOCAL_OPERATOR_TOKEN"] = bootstrap ?? "";
            start.Environment["HIC_LOCAL_OPERATOR_ID"] = bootstrap is null ? "" : Guid.NewGuid().ToString();
            start.Environment["Logging__LogLevel__Default"] = "None";
            var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start isolated test API.");
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var api = new ApiProcess(process, new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") });
            try
            {
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    if (process.HasExited) break;
                    try
                    {
                        using var response = await api.Client.GetAsync("/health");
                        if (response.IsSuccessStatusCode) return api;
                    }
                    catch (HttpRequestException) { }
                    await Task.Delay(200);
                }
                throw new TimeoutException("Isolated test API did not become ready; output withheld.");
            }
            catch
            {
                await api.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            process.Dispose();
        }
    }
}
