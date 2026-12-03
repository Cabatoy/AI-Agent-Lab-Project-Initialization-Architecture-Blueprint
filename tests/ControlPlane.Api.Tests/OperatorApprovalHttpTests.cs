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
    public async Task ApprovalRequiresOperator_StatusAndClaimRequireOnlyWorkerServiceCredential()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, id) =>
        {
            await PrepareAsync(db);
            using var redis = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:26379,defaultDatabase=15");
            var queue = redis.GetDatabase();
            const string key = "agentlab:task-queue";
            Assert.Equal(0, await queue.ListLengthAsync(key));
            try
            {
                // Nothing configured: every protected endpoint is fail-closed (503), nothing is mutated.
                await using (var unavailable = await ApiProcess.StartAsync(cs, null, null))
                {
                    await AssertFailClosed(unavailable.Client, id, HttpStatusCode.ServiceUnavailable);
                    unavailable.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                        "Bearer", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
                    await AssertFailClosed(unavailable.Client, id, HttpStatusCode.ServiceUnavailable);
                }

                var bootstrap = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                var workerToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

                // Operator configured but the Worker service token is unset: status is 503, approval still works for operators.
                await using (var noWorker = await ApiProcess.StartAsync(cs, bootstrap, null))
                {
                    using var status503 = await noWorker.Client.PostAsJsonAsync($"/tasks/{id}/status", new { status = "Blocked" });
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, status503.StatusCode);
                    await AssertClaimStatus(noWorker.Client, id, HttpStatusCode.ServiceUnavailable);
                    noWorker.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", workerToken);
                    using var status503Auth = await noWorker.Client.PostAsJsonAsync($"/tasks/{id}/status", new { status = "Blocked" });
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, status503Auth.StatusCode);
                    await AssertClaimStatus(noWorker.Client, id, HttpStatusCode.ServiceUnavailable);
                    Assert.Equal("Draft", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
                }

                await using var api = await ApiProcess.StartAsync(cs, bootstrap, workerToken);

                // No credential at all: approve and status are 401; removed endpoints are 404 regardless.
                using var statusAnonymous = await api.Client.PostAsJsonAsync($"/tasks/{id}/status", new { status = "Blocked" });
                Assert.Equal(HttpStatusCode.Unauthorized, statusAnonymous.StatusCode);
                await AssertClaimStatus(api.Client, id, HttpStatusCode.Unauthorized);
                using var approveAnonymous = await api.Client.PostAsync($"/tasks/{id}/approve", null);
                Assert.Equal(HttpStatusCode.Unauthorized, approveAnonymous.StatusCode);
                await AssertRemovedEndpoints(api.Client, id);

                // Wrong random token and the operator bootstrap token are not the Worker credential.
                foreach (var wrong in new[] { Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), bootstrap })
                {
                    api.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wrong);
                    using var approveWrong = await api.Client.PostAsync($"/tasks/{id}/approve", null);
                    Assert.Equal(HttpStatusCode.Unauthorized, approveWrong.StatusCode);
                    using var statusWrong = await api.Client.PostAsJsonAsync($"/tasks/{id}/status", new { status = "Blocked" });
                    Assert.Equal(HttpStatusCode.Unauthorized, statusWrong.StatusCode);
                    await AssertClaimStatus(api.Client, id, HttpStatusCode.Unauthorized);
                }
                Assert.Equal("Draft", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
                Assert.Equal(0, await db.QuerySingleAsync<int>("select count(*)::int from task_status_transitions"));
                Assert.Equal(0, await queue.ListLengthAsync(key));

                // The Worker service credential must NOT authorize approval or any operator/personal endpoint.
                api.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", workerToken);
                using var approveWithService = await api.Client.PostAsync($"/tasks/{id}/approve", null);
                Assert.True(approveWithService.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                    $"Service token approve returned {(int)approveWithService.StatusCode}.");
                using var capabilities = await api.Client.GetAsync("/local-runner/capabilities");
                Assert.Equal(HttpStatusCode.Unauthorized, capabilities.StatusCode);
                using var intent = await api.Client.GetAsync($"/local-runner/tasks/{id}/intent");
                Assert.True(intent.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
                using var asBootstrap = new StringContent(
                    JsonSerializer.Serialize(new { bootstrapToken = workerToken }), Encoding.UTF8, "application/json");
                using var sessionFromService = await api.Client.PostAsync("/local-runner/session", asBootstrap);
                Assert.Equal(HttpStatusCode.Unauthorized, sessionFromService.StatusCode);
                using var personal = await api.Client.GetAsync("/personal/tasks");
                Assert.Equal(HttpStatusCode.Unauthorized, personal.StatusCode);
                await AssertRemovedEndpoints(api.Client, id);
                Assert.Equal("Draft", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
                Assert.Equal(0, await queue.ListLengthAsync(key));

                // An operator session approves exactly once, but cannot write status.
                api.Client.DefaultRequestHeaders.Authorization = null;
                using var sessionBody = new StringContent(
                    JsonSerializer.Serialize(new { bootstrapToken = bootstrap }), Encoding.UTF8, "application/json");
                using var sessionResponse = await api.Client.PostAsync("/local-runner/session", sessionBody);
                Assert.Equal(HttpStatusCode.OK, sessionResponse.StatusCode);
                var session = await sessionResponse.Content.ReadFromJsonAsync<Session>();
                Assert.NotNull(session);
                api.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
                using var statusWithSession = await api.Client.PostAsJsonAsync($"/tasks/{id}/status", new { status = "Blocked" });
                Assert.Equal(HttpStatusCode.Unauthorized, statusWithSession.StatusCode);
                await AssertClaimStatus(api.Client, id, HttpStatusCode.Unauthorized);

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
                await AssertRemovedEndpoints(api.Client, id);

                // The Worker service credential writes status successfully.
                api.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", workerToken);
                using var status = await api.Client.PostAsJsonAsync($"/tasks/{id}/status",
                    new { status = "Blocked", expectedStatus = "Approved" });
                Assert.Equal(HttpStatusCode.OK, status.StatusCode);
                Assert.Equal("Blocked", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
                // Removed endpoints stay removed for a Failed task as well (no retry transition).
                await db.ExecuteAsync("update tasks set status='Failed' where id=@id", new { id });
                using var retry = await api.Client.PostAsync($"/tasks/{id}/retry", null);
                Assert.Equal(HttpStatusCode.NotFound, retry.StatusCode);
                Assert.Equal("Failed", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));

                // Only the Worker credential can claim; replay does not grant fresh execution permission.
                await db.ExecuteAsync("update tasks set status='Approved' where id=@id", new { id });
                var claimRequest = new { executionId = Guid.NewGuid(), workerId = Guid.NewGuid() };
                using var claim = await api.Client.PostAsJsonAsync($"/tasks/{id}/executions/claim", claimRequest);
                Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
                var acknowledgement = await claim.Content.ReadFromJsonAsync<JsonElement>();
                Assert.True(acknowledgement.GetProperty("newlyClaimed").GetBoolean());
                Assert.Equal(claimRequest.executionId, acknowledgement.GetProperty("executionId").GetGuid());
                Assert.Equal("Executing", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
                using var replay = await api.Client.PostAsJsonAsync($"/tasks/{id}/executions/claim", claimRequest);
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.False((await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("newlyClaimed").GetBoolean());
            }
            finally
            {
                await queue.ListRemoveAsync(key, id.ToString());
                await DropFixtureAsync(db);
            }
        });
    }

    [OperatorApprovalHttpFact]
    public async Task WorkerServiceCredential_StillWritesStatusAfterControlPlaneRestart()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, id) =>
        {
            await PrepareAsync(db);
            try
            {
                var workerToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                var bootstrap = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                string? staleSession;

                await using (var first = await ApiProcess.StartAsync(cs, bootstrap, workerToken))
                {
                    await db.ExecuteAsync("update tasks set status='Approved' where id=@id", new { id });
                    first.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", workerToken);
                    using var before = await first.Client.PostAsJsonAsync($"/tasks/{id}/status",
                        new { status = "Blocked", expectedStatus = "Approved" });
                    Assert.Equal(HttpStatusCode.OK, before.StatusCode);

                    first.Client.DefaultRequestHeaders.Authorization = null;
                    using var body = new StringContent(
                        JsonSerializer.Serialize(new { bootstrapToken = bootstrap }), Encoding.UTF8, "application/json");
                    using var sessionResponse = await first.Client.PostAsync("/local-runner/session", body);
                    staleSession = (await sessionResponse.Content.ReadFromJsonAsync<Session>())?.AccessToken;
                    Assert.NotNull(staleSession);
                }

                await using var restarted = await ApiProcess.StartAsync(cs, bootstrap, workerToken);
                await db.ExecuteAsync("update tasks set status='Approved' where id=@id", new { id });
                // The 15-minute in-memory operator session did not survive the restart...
                restarted.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", staleSession);
                using var staleApprove = await restarted.Client.PostAsync($"/tasks/{id}/approve", null);
                Assert.Equal(HttpStatusCode.Unauthorized, staleApprove.StatusCode);
                // ...but the Worker's static service credential keeps working without any re-login.
                restarted.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", workerToken);
                using var after = await restarted.Client.PostAsJsonAsync($"/tasks/{id}/status",
                    new { status = "Blocked", expectedStatus = "Approved" });
                Assert.Equal(HttpStatusCode.OK, after.StatusCode);
                Assert.Equal("Blocked", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
            }
            finally
            {
                await DropFixtureAsync(db);
            }
        });
    }

    [OperatorApprovalHttpFact]
    public async Task WorkerServiceCredential_RotationAcceptsBothTokensUntilRetirement()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, id) =>
        {
            await PrepareAsync(db);
            try
            {
                var current = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                var previous = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                var claimRequest = new { executionId = Guid.NewGuid(), workerId = Guid.NewGuid() };

                await using (var rotating = await ApiProcess.StartAsync(cs, null, current, previous))
                {
                    foreach (var token in new[] { current, previous })
                    {
                        rotating.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        await db.ExecuteAsync("update tasks set status='Approved' where id=@id", new { id });
                        using var status = await rotating.Client.PostAsJsonAsync($"/tasks/{id}/status",
                            new { status = "Blocked", expectedStatus = "Approved" });
                        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
                        using var approval = await rotating.Client.PostAsync($"/tasks/{id}/approve", null);
                        Assert.Equal(HttpStatusCode.ServiceUnavailable, approval.StatusCode);
                    }

                    await db.ExecuteAsync("update tasks set status='Approved' where id=@id", new { id });
                    foreach (var token in new[] { current, previous })
                    {
                        rotating.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        using var claim = await rotating.Client.PostAsJsonAsync($"/tasks/{id}/executions/claim", claimRequest);
                        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
                        Assert.Equal(token == current,
                            (await claim.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("newlyClaimed").GetBoolean());
                    }
                }

                await using (var retired = await ApiProcess.StartAsync(cs, null, current))
                {
                    retired.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", previous);
                    using var status = await retired.Client.PostAsJsonAsync($"/tasks/{id}/status", new { status = "Blocked" });
                    Assert.Equal(HttpStatusCode.Unauthorized, status.StatusCode);
                    await AssertClaimStatus(retired.Client, id, HttpStatusCode.Unauthorized);

                    retired.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", current);
                    using var claim = await retired.Client.PostAsJsonAsync($"/tasks/{id}/executions/claim", claimRequest);
                    Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
                }

                await using var missing = await ApiProcess.StartAsync(cs, null, null, previous);
                missing.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", previous);
                await AssertFailClosed(missing.Client, id, HttpStatusCode.ServiceUnavailable);
                Assert.Equal("Executing", await db.QuerySingleAsync<string>("select status from tasks where id=@id", new { id }));
            }
            finally
            {
                await DropFixtureAsync(db);
            }
        });
    }

    private static async Task PrepareAsync(System.Data.IDbConnection db)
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
    }

    private static Task DropFixtureAsync(System.Data.IDbConnection db) => db.ExecuteAsync("""
        drop table if exists execution_plans restrict;
        drop table native_health_run_audit restrict;
        drop table native_health_runs restrict;
        drop function hic_reject_native_health_audit_mutation() restrict;
        """);

    private static async Task AssertFailClosed(HttpClient client, Guid id, HttpStatusCode expected)
    {
        using var approve = await client.PostAsync($"/tasks/{id}/approve", null);
        Assert.Equal(expected, approve.StatusCode);
        using var status = await client.PostAsJsonAsync($"/tasks/{id}/status", new { status = "Blocked" });
        Assert.Equal(expected, status.StatusCode);
        await AssertClaimStatus(client, id, expected);
    }

    private static async Task AssertClaimStatus(HttpClient client, Guid id, HttpStatusCode expected)
    {
        using var claim = await client.PostAsJsonAsync($"/tasks/{id}/executions/claim",
            new { executionId = Guid.NewGuid(), workerId = Guid.NewGuid() });
        Assert.Equal(expected, claim.StatusCode);
    }

    private static async Task AssertRemovedEndpoints(HttpClient client, Guid id)
    {
        using var retry = await client.PostAsync($"/tasks/{id}/retry", null);
        Assert.Equal(HttpStatusCode.NotFound, retry.StatusCode);
        using var generate = await client.PostAsJsonAsync("/plans/generate", new { requestTitle = "Synthetic plan" });
        Assert.Equal(HttpStatusCode.NotFound, generate.StatusCode);
        using var planApprove = await client.PostAsync($"/plans/{id}/approve", null);
        Assert.Equal(HttpStatusCode.NotFound, planApprove.StatusCode);
        using var plans = await client.GetAsync("/plans");
        Assert.Equal(HttpStatusCode.NotFound, plans.StatusCode);
    }

    private sealed record Session(string AccessToken);

    private sealed class ApiProcess(Process process, HttpClient client) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        internal static async Task<ApiProcess> StartAsync(
            string cs, string? bootstrap, string? workerToken, string? previousWorkerToken = null)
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
            start.Environment["HIC_WORKER_SERVICE_TOKEN"] = workerToken ?? "";
            start.Environment["HIC_WORKER_SERVICE_TOKEN_PREVIOUS"] = previousWorkerToken ?? "";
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
