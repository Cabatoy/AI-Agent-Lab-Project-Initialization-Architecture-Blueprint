using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace AgentWorker.Tests;

public class WorkerServiceCredentialTests
{
    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task StatusAndClaimUseWorkerServiceToken_WithoutLeakingItToOtherRequests()
    {
        var id = Guid.NewGuid();
        var token = NewToken();
        using var http = Client((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/status") ||
                request.RequestUri.AbsolutePath.EndsWith("/executions/claim"))
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal(token, request.Headers.Authorization?.Parameter);
                return Task.FromResult(Ok(id, "Blocked"));
            }
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var logger = new CapturingLogger();
        var worker = new Worker(logger, null, null, null, "http://control-plane.test", token);
        Assert.Equal(StatusUpdateOutcome.Accepted,
            await worker.UpdateStatusAsync(http, id, "Blocked", 1, null, null, CancellationToken.None));
        await worker.ClaimExecutionAsync(http, id, Guid.NewGuid(), CancellationToken.None);
        Assert.Null(http.DefaultRequestHeaders.Authorization);
        await http.GetAsync("http://control-plane.test/personal/jobs");
        Assert.DoesNotContain(logger.Messages, m => m.Contains(token, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("CONFIGURATION ERROR", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task ClaimCredentialFailure_DeniesExecutionWithoutRetry(
        HttpStatusCode status, bool transient)
    {
        var calls = 0;
        using var http = Client((request, _) =>
        {
            calls++;
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(status));
        });
        var worker = new Worker(new CapturingLogger(), null, null, null, "http://control-plane.test", "");
        var claim = await worker.ClaimExecutionAsync(http, Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(transient ? StatusUpdateOutcome.TransientOrUnknown : StatusUpdateOutcome.PermanentFailure, claim.Outcome);
        Assert.Null(claim.Identity);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task StatusWithoutConfiguredToken_ReportsExplicitConfigurationErrorOn503()
    {
        var id = Guid.NewGuid();
        var calls = 0;
        using var http = Client((request, _) =>
        {
            calls++;
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        var logger = new CapturingLogger();
        var worker = new Worker(logger, null, null, null, "http://control-plane.test", "");
        Assert.Equal(StatusUpdateOutcome.TransientOrUnknown,
            await worker.UpdateStatusAsync(http, id, "Blocked", 1, null, null, CancellationToken.None));
        Assert.Equal(3, calls);
        Assert.Contains(logger.Errors, m => m.Contains("CONFIGURATION ERROR", StringComparison.Ordinal) &&
            m.Contains("HIC_WORKER_SERVICE_TOKEN", StringComparison.Ordinal) && m.Contains("503", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StatusWithoutConfiguredToken_ReportsMissingWorkerTokenOn401()
    {
        var id = Guid.NewGuid();
        using var http = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var logger = new CapturingLogger();
        var worker = new Worker(logger, null, null, null, "http://control-plane.test", "");
        Assert.Equal(StatusUpdateOutcome.PermanentFailure,
            await worker.UpdateStatusAsync(http, id, "Blocked", 1, null, null, CancellationToken.None));
        Assert.Contains(logger.Errors, m => m.Contains("CONFIGURATION ERROR", StringComparison.Ordinal) &&
            m.Contains("not set on the Worker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StatusRejectedWithConfiguredToken_ReportsMismatchWithoutLoggingToken()
    {
        var id = Guid.NewGuid();
        var token = NewToken();
        using var http = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var logger = new CapturingLogger();
        var worker = new Worker(logger, null, null, null, "http://control-plane.test", token);
        Assert.Equal(StatusUpdateOutcome.PermanentFailure,
            await worker.UpdateStatusAsync(http, id, "Blocked", 1, null, null, CancellationToken.None));
        Assert.Contains(logger.Errors, m => m.Contains("rejected the Worker service credential", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, m => m.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task StatusWriteSucceedsAfterControlPlaneRestart_WithSameStaticToken()
    {
        var id = Guid.NewGuid();
        var token = NewToken();
        var controlPlaneUp = true;
        var seen = new List<string?>();
        using var http = Client((request, _) =>
        {
            if (!controlPlaneUp) throw new HttpRequestException("synthetic restart: connection refused");
            seen.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(Ok(id, "Completed"));
        });
        var worker = new Worker(new CapturingLogger(), null, null, null, "http://control-plane.test", token);
        Assert.Equal(StatusUpdateOutcome.Accepted,
            await worker.UpdateStatusAsync(http, id, "Completed", 1, "ok", null, CancellationToken.None));
        controlPlaneUp = false;
        Assert.Equal(StatusUpdateOutcome.TransientOrUnknown,
            await worker.UpdateStatusAsync(http, id, "Completed", 1, "ok", null, CancellationToken.None));
        controlPlaneUp = true; // restarted Control Plane: in-memory operator sessions are gone, the static credential is not
        Assert.Equal(StatusUpdateOutcome.Accepted,
            await worker.UpdateStatusAsync(http, id, "Completed", 1, "ok", null, CancellationToken.None));
        Assert.Equal(new string?[] { token, token }, seen);
    }

    private static HttpResponseMessage Ok(Guid id, string status) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id, status }) };

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new Handler(send));

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    private sealed class CapturingLogger : ILogger<Worker>
    {
        internal List<string> Messages { get; } = [];
        internal List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            Messages.Add(message);
            if (logLevel >= LogLevel.Error) Errors.Add(message);
        }
    }
}
