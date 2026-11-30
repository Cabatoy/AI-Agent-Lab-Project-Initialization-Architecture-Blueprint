using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace ControlPlane.Api.Tests;

public class TaskStatusEndpointTests
{
    [Fact]
    public async Task GenericApprovalIsRejectedWithoutStateAuditOrOutboxChanges()
    {
        var state = new FakeTransitions();
        await using var app = await StartAsync(state);
        using var client = app.GetTestClient();

        var response = await client.PostAsJsonAsync($"/tasks/{state.Id}/status",
            new UpdateTaskStatusRequest("Approved", 0, null, null, "Draft"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Draft", state.Status);
        Assert.Empty(state.Audit);
        Assert.Empty(state.Outbox);
    }

    [Fact]
    public async Task WorkerStatusStillReachesTransitionStore()
    {
        var state = new FakeTransitions { Status = "Executing" };
        await using var app = await StartAsync(state);
        using var client = app.GetTestClient();
        var execution = new ExecutionIdentity(Guid.NewGuid(), Guid.NewGuid(), 2);
        state.ExpectedExecution = execution;

        var response = await client.PostAsJsonAsync($"/tasks/{state.Id}/status",
            new UpdateTaskStatusRequest("Completed", 1, "done", null, "Executing", execution));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Completed", state.Status);
        Assert.Equal(new[] { "Executing>Completed" }, state.Audit);
        Assert.Empty(state.Outbox);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQLIntegration")]
    public async Task GenericApprovalDoesNotChangeDatabaseStateAuditOrOutbox()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, id) =>
        {
            await db.ExecuteAsync("update tasks set status = 'Draft' where id = @id", new { id });
            await using var app = await StartAsync((taskId, request, ct) =>
                TaskTransitionStore.ApplyAsync(cs, taskId, request.Status, "UpdateTaskStatus", request, ct));
            using var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync($"/tasks/{id}/status",
                new UpdateTaskStatusRequest("Approved", 0, null, null, "Draft"));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("Draft", await db.QuerySingleAsync<string>("select status from tasks where id = @id", new { id }));
            Assert.Equal(0, await db.QuerySingleAsync<int>("select count(*)::int from task_status_transitions"));
            Assert.Equal(0, await db.QuerySingleAsync<int>("select count(*)::int from task_enqueue_outbox"));
        });
    }

    private static Task<WebApplication> StartAsync(FakeTransitions state) => StartAsync(state.ApplyAsync);

    private static async Task<WebApplication> StartAsync(
        Func<Guid, UpdateTaskStatusRequest, CancellationToken, Task<TransitionResult>> apply)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        TaskStatusEndpoint.Map(app, apply);
        await app.StartAsync();
        return app;
    }

    private sealed class FakeTransitions
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Status { get; set; } = "Draft";
        public ExecutionIdentity? ExpectedExecution { get; set; }
        public List<string> Audit { get; } = [];
        public List<Guid> Outbox { get; } = [];

        public Task<TransitionResult> ApplyAsync(Guid id, UpdateTaskStatusRequest request, CancellationToken cancellationToken)
        {
            Assert.Equal(Id, id);
            Assert.Equal(Status, request.ExpectedStatus);
            Assert.Equal(ExpectedExecution, request.Execution);
            Audit.Add($"{Status}>{request.Status}");
            Status = request.Status;
            if (Status == "Approved")
                Outbox.Add(id);
            return Task.FromResult(new TransitionResult(TransitionOutcome.Accepted));
        }
    }
}
