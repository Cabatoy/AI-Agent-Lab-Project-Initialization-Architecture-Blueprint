using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Hic.JobProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();

internal sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly string _controlPlaneUrl;
    private readonly string? _workerServiceToken;
    private readonly string _redisConnectionString;
    private readonly string _queueKey;
    private readonly string _deadLetterQueueKey;
    private readonly ModelOptions _modelOptions;
    private readonly IModelClient _modelClient;
    private readonly PersonalJobWorker _personalJobs;
    private readonly Guid _workerId = Guid.NewGuid();
    private readonly ConcurrentDictionary<Guid, DateTime> _inFlightTasks = new();

    public Worker(ILogger<Worker> logger) : this(logger, null, null, null, null) { }

    internal Worker(ILogger<Worker> logger, IModelClient? modelClient)
        : this(logger, modelClient, null, null, null) { }

    internal Worker(
        ILogger<Worker> logger,
        IModelClient? modelClient,
        PersonalJobWorker? personalJobs,
        ModelOptions? modelOptions,
        string? controlPlaneUrl,
        string? workerServiceToken = null)
    {
        _logger = logger;
        _controlPlaneUrl = (controlPlaneUrl ?? Environment.GetEnvironmentVariable("CONTROL_PLANE_URL") ?? "http://localhost:8080").TrimEnd('/');
        _workerServiceToken = workerServiceToken ?? Environment.GetEnvironmentVariable("HIC_WORKER_SERVICE_TOKEN");
        _redisConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Redis") ?? "localhost:6379";
        _queueKey = Environment.GetEnvironmentVariable("TASK_QUEUE_KEY") ?? "agentlab:task-queue";
        _deadLetterQueueKey = Environment.GetEnvironmentVariable("TASK_DEAD_LETTER_QUEUE_KEY") ?? "agentlab:task-queue:dead-letter";

        _modelOptions = modelOptions ?? new ModelOptions(
            Provider: Environment.GetEnvironmentVariable("MODEL_PROVIDER") ?? "disabled",
            Endpoint: Environment.GetEnvironmentVariable("MODEL_ENDPOINT"),
            Model: Environment.GetEnvironmentVariable("MODEL_NAME") ?? "",
            ApiKey: Environment.GetEnvironmentVariable("MODEL_API_KEY"),
            TimeoutSeconds: ParseTimeout(Environment.GetEnvironmentVariable("MODEL_TIMEOUT_SECONDS")));

        _modelClient = modelClient ?? CreateModelClient(_modelOptions, _logger);
        _personalJobs = personalJobs ?? new PersonalJobWorker(new JobProviderClient(), new EnvironmentJobProviderKeySource());
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var http = new HttpClient();
        using var redis = await ConnectRedisWithRetryAsync(_redisConnectionString, stoppingToken);
        var redisDb = redis.GetDatabase();

        _logger.LogInformation("Worker started. Queue={QueueKey}, ModelProvider={ModelProvider}", _queueKey, _modelOptions.Provider);
        if (string.IsNullOrWhiteSpace(_workerServiceToken))
            _logger.LogError("CONFIGURATION ERROR: HIC_WORKER_SERVICE_TOKEN is not set. The Control Plane will refuse every execution claim and task status write (401/503); tasks will not be updated until it is configured and the Worker is restarted.");

        while (!stoppingToken.IsCancellationRequested)
        {
            Guid? currentTaskId = null;
            try
            {
                var taskIdValue = await redisDb.ListLeftPopAsync(_queueKey);
                if (taskIdValue.IsNullOrEmpty)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }

                var raw = taskIdValue.ToString();
                if (!Guid.TryParse(raw, out var taskId))
                {
                    await ProcessPersonalJobAsync(http, raw, stoppingToken);
                    continue;
                }

                if (!_inFlightTasks.TryAdd(taskId, DateTime.UtcNow))
                {
                    _logger.LogWarning("Task is already being processed. Skipping duplicate dequeue. TaskId={TaskId}", taskId);
                    continue;
                }

                currentTaskId = taskId;
                try
                {
                    _logger.LogInformation("Task dequeued: {TaskId}", taskId);

                    var deadLetter = await ProcessTaskAsync(http, taskId, stoppingToken);
                    if (deadLetter is not null)
                        await EnqueueDeadLetterAsync(redisDb, taskId, deadLetter.Reason,
                            deadLetter.ErrorMessage, deadLetter.AttemptCount, deadLetter.Source);
                }
                finally
                {
                    _inFlightTasks.TryRemove(taskId, out _);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Worker loop error. TaskId={TaskId}, ErrorType={ErrorType}. No unconfirmed state mutation attempted.",
                    currentTaskId, ex.GetType().Name);

                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    internal async Task<DeadLetterMessage?> ProcessTaskAsync(HttpClient http, Guid taskId, CancellationToken cancellationToken)
    {
        var task = await GetTaskAsync(http, taskId, cancellationToken);
        if (task is null || task.Id != taskId)
        {
            _logger.LogWarning("Task payload unavailable or mismatched. TaskId={TaskId}; execution skipped.", taskId);
            return null;
        }

        var claim = await ClaimExecutionAsync(http, taskId, Guid.NewGuid(), cancellationToken);
        if (claim.Outcome != StatusUpdateOutcome.Accepted || claim.Identity is null)
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        var execution = await GenerateWithRetryAsync(BuildPrompt(task.Title, task.Description), cancellationToken);
        var target = execution.Result.Success ? TaskStatuses.Completed : TaskStatuses.Failed;
        var final = await UpdateStatusAsync(http, taskId, target, execution.AttemptCount,
            execution.Result.Content, execution.Result.ErrorMessage, cancellationToken, TaskStatuses.Executing, claim.Identity);
        if (final != StatusUpdateOutcome.Accepted)
            return null;
        if (execution.Result.Success)
        {
            _logger.LogInformation("Task processed: {TaskId}", taskId);
            return null;
        }
        return new DeadLetterMessage(taskId,
            execution.Result.IsTransient ? "model-transient-failure-retry-exhausted" : "model-permanent-failure",
            execution.Result.ErrorMessage, execution.AttemptCount, DateTime.UtcNow, "Worker.GenerateWithRetryAsync");
    }

    internal async Task ProcessPersonalJobAsync(HttpClient http, string raw, CancellationToken cancellationToken)
    {
        if (!PersonalJobQueue.TryParse(raw, out var parsed, out var errorCode) || parsed is null)
        {
            if (parsed is null || errorCode is null)
            {
                _logger.LogWarning("Queue entry is not a personal job.");
                return;
            }

            _logger.LogWarning("Personal job queue entry was rejected. RunId={RunId}, Code={Code}", parsed.RunId, errorCode);
            await PostPersonalResultAsync(http, parsed, PersonalJobWorkerResult.Fail(errorCode), cancellationToken);
            return;
        }

        var message = parsed;

        PersonalJobWorkerResult result;
        try
        {
            result = await _personalJobs.ExecuteAsync(message, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Personal job execution failed. RunId={RunId}, ErrorType={ErrorType}", message.RunId, ex.GetType().Name);
            result = PersonalJobWorkerResult.Fail("provider-request-failed");
        }

        _logger.LogInformation(
            "Personal job finished. RunId={RunId}, ProviderId={ProviderId}, Status={Status}, ErrorCode={ErrorCode}",
            message.RunId, message.ProviderId, result.Status, result.ErrorCode);
        await PostPersonalResultAsync(http, message, result, cancellationToken);
    }

    private async Task PostPersonalResultAsync(HttpClient http, PersonalJobQueueMessage message, PersonalJobWorkerResult result, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new
        {
            ownerId = message.OwnerId,
            status = result.Status,
            output = result.Output,
            errorCode = result.ErrorCode
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        try
        {
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"{_controlPlaneUrl}/personal/runs/{message.RunId}/result", content, cancellationToken);
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("Personal job result was not accepted. RunId={RunId}, Code={Code}", message.RunId, (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Personal job result was not confirmed. RunId={RunId}, ErrorType={ErrorType}", message.RunId, ex.GetType().Name);
        }
    }

    internal async Task<ExecutionClaimResult> ClaimExecutionAsync(HttpClient http, Guid taskId,
        Guid executionId, CancellationToken cancellationToken)
    {
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(new { executionId, workerId = _workerId }),
                Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_controlPlaneUrl}/tasks/{taskId}/executions/claim")
            {
                Content = content
            };
            if (!string.IsNullOrWhiteSpace(_workerServiceToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _workerServiceToken);
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var outcome = response.StatusCode == HttpStatusCode.Conflict
                    ? StatusUpdateOutcome.StateConflict
                    : response.IsSuccessStatusCode || IsTransientStatusCode(response.StatusCode)
                        ? StatusUpdateOutcome.TransientOrUnknown : StatusUpdateOutcome.PermanentFailure;
                _logger.LogWarning("Execution claim not accepted. TaskId={TaskId}, Outcome={Outcome}, Code={Code}",
                    taskId, outcome, (int)response.StatusCode);
                return new(outcome);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var acknowledgement = await JsonSerializer.DeserializeAsync<ClaimAcknowledgement>(
                stream, new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken);
            if (acknowledgement is not null && acknowledgement.Id == taskId &&
                acknowledgement.ExecutionId == executionId && acknowledgement.WorkerId == _workerId &&
                acknowledgement.Generation > 0 && acknowledgement.NewlyClaimed &&
                acknowledgement.Status == TaskStatuses.Executing)
                return new(StatusUpdateOutcome.Accepted,
                    new(executionId, _workerId, acknowledgement.Generation));
            _logger.LogWarning("Execution claim unconfirmed or replayed. TaskId={TaskId}; model execution denied.", taskId);
            return new(StatusUpdateOutcome.TransientOrUnknown);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException or IOException)
        {
            _logger.LogWarning("Execution claim outcome unknown. TaskId={TaskId}, ErrorType={ErrorType}; no automatic retry.",
                taskId, ex.GetType().Name);
            return new(StatusUpdateOutcome.TransientOrUnknown);
        }
    }

    private async Task<ConnectionMultiplexer> ConnectRedisWithRetryAsync(string connectionString, CancellationToken cancellationToken)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = false;
        options.ConnectRetry = 5;
        options.ConnectTimeout = 5000;

        const int maxAttempts = 10;
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await ConnectionMultiplexer.ConnectAsync(options);
            }
            catch (Exception ex)
            {
                lastError = ex;
                _logger.LogWarning(ex, "Worker Redis connection attempt {Attempt}/{MaxAttempts} failed.", attempt, maxAttempts);
                if (attempt < maxAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(5, attempt)), cancellationToken);
                }
            }
        }

        throw new InvalidOperationException("Worker could not connect to Redis after retries.", lastError);
    }

    internal async Task<ModelExecutionResult> GenerateWithRetryAsync(string prompt, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        ModelResult? lastFailure = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ModelResult result;
            try
            {
                result = await _modelClient.GenerateAsync(prompt, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var transient = IsTransientException(ex);
                result = ModelResult.Fail("Provider request failed.", transient);
            }

            if (result.Success)
            {
                return new ModelExecutionResult(result, attempt);
            }

            if (_modelClient is not DisabledModelClient)
                result = ModelResult.Fail("Provider request failed.", result.IsTransient);

            lastFailure = result;
            _logger.LogWarning("Model attempt {Attempt}/{MaxAttempts} failed. Transient={Transient}.", attempt, maxAttempts, result.IsTransient);

            if (!result.IsTransient)
            {
                break;
            }

            if (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), cancellationToken);
            }
        }

        return new ModelExecutionResult(lastFailure ?? ModelResult.Fail("Model call failed."), maxAttempts);
    }

    internal async Task<StatusUpdateOutcome> UpdateStatusAsync(HttpClient http, Guid taskId, string status, int attemptCount, string? result, string? errorMessage, CancellationToken cancellationToken, string? expectedStatus = null, WorkerExecutionIdentity? execution = null)
    {
        const int maxAttempts = 3;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    status,
                    attemptCount,
                    result,
                    errorMessage,
                    expectedStatus,
                    execution
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{_controlPlaneUrl}/tasks/{taskId}/status")
                {
                    Content = content
                };
                if (!string.IsNullOrWhiteSpace(_workerServiceToken))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _workerServiceToken);
                using var response = await http.SendAsync(request, cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        _logger.LogWarning("Unexpected status acknowledgement code. TaskId={TaskId}, Status={Status}, Code={Code}",
                            taskId, status, (int)response.StatusCode);
                        return StatusUpdateOutcome.TransientOrUnknown;
                    }
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    var acknowledgement = await JsonSerializer.DeserializeAsync<StatusAcknowledgement>(
                        stream, new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken);
                    if (acknowledgement?.Id == taskId && acknowledgement.Status == status &&
                        acknowledgement.Execution == execution)
                        return StatusUpdateOutcome.Accepted;
                    _logger.LogWarning("Status acknowledgement missing or mismatched. TaskId={TaskId}, Status={Status}", taskId, status);
                    return StatusUpdateOutcome.TransientOrUnknown;
                }

                LogStatusCredentialProblem(response.StatusCode, taskId);
                var transient = IsTransientStatusCode(response.StatusCode);
                _logger.LogWarning("Status update failed. Attempt={Attempt}/{MaxAttempts}, Task={TaskId}, Status={Status}, Code={Code}, Transient={Transient}",
                    attempt, maxAttempts, taskId, status, (int)response.StatusCode, transient);

                if (!transient || attempt == maxAttempts)
                {
                    return response.StatusCode == HttpStatusCode.Conflict
                        ? StatusUpdateOutcome.StateConflict
                        : transient ? StatusUpdateOutcome.TransientOrUnknown : StatusUpdateOutcome.PermanentFailure;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException or IOException)
            {
                // A missing acknowledgement may follow a committed transaction; do not retry it as a new transition.
                _logger.LogWarning("Status update unconfirmed. TaskId={TaskId}, Status={Status}, ErrorType={ErrorType}",
                    taskId, status, ex.GetType().Name);
                return StatusUpdateOutcome.TransientOrUnknown;
            }
            await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
        }
        throw new InvalidOperationException("Status retry loop completed without an outcome.");
    }

    private void LogStatusCredentialProblem(HttpStatusCode statusCode, Guid taskId)
    {
        if (statusCode == HttpStatusCode.ServiceUnavailable)
            _logger.LogError("CONFIGURATION ERROR: Control Plane refused the status write with 503 because HIC_WORKER_SERVICE_TOKEN is not configured on the Control Plane (fail-closed). Task state was NOT updated. TaskId={TaskId}", taskId);
        else if (statusCode == HttpStatusCode.Unauthorized && string.IsNullOrWhiteSpace(_workerServiceToken))
            _logger.LogError("CONFIGURATION ERROR: Status write refused (401) because HIC_WORKER_SERVICE_TOKEN is not set on the Worker. Task state was NOT updated. TaskId={TaskId}", taskId);
        else if (statusCode == HttpStatusCode.Unauthorized)
            _logger.LogError("CONFIGURATION ERROR: Status write refused (401): the Control Plane rejected the Worker service credential (HIC_WORKER_SERVICE_TOKEN mismatch). Task state was NOT updated. TaskId={TaskId}", taskId);
    }

    private async Task<TaskPayload?> GetTaskAsync(HttpClient http, Guid taskId, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"{_controlPlaneUrl}/tasks/{taskId}", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<TaskPayload>(
            stream,
            new JsonSerializerOptions(JsonSerializerDefaults.Web),
            cancellationToken);
    }

    private async Task EnqueueDeadLetterAsync(
        IDatabase redisDb,
        Guid taskId,
        string reason,
        string? errorMessage,
        int attemptCount,
        string source)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new DeadLetterMessage(
                TaskId: taskId,
                Reason: reason,
                ErrorMessage: errorMessage,
                AttemptCount: attemptCount,
                CreatedAtUtc: DateTime.UtcNow,
                Source: source));

            await redisDb.ListRightPushAsync(_deadLetterQueueKey, payload);
            _logger.LogWarning("Task moved to dead-letter queue. TaskId={TaskId}, Queue={Queue}, Reason={Reason}", taskId, _deadLetterQueueKey, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enqueue dead-letter message. TaskId={TaskId}, Queue={Queue}", taskId, _deadLetterQueueKey);
        }
    }

    private static string BuildPrompt(string title, string description)
    {
        return $"""
You are an execution assistant.
Use the task title and description as the source of truth.
Return only the requested final deliverable. Do not include analysis, internal reasoning, or a restatement of the request.
Keep the answer concise but complete, using bullet points unless the task requests another format.
Task title: {title}
Task description: {description}
""";
    }

    internal static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        var numeric = (int)statusCode;
        return statusCode == HttpStatusCode.RequestTimeout
               || statusCode == (HttpStatusCode)429
               || numeric >= 500;
    }

    internal static bool IsTransientException(Exception exception)
    {
        return exception is HttpRequestException
            or TaskCanceledException
            or TimeoutException;
    }

    private static int ParseTimeout(string? raw)
    {
        return int.TryParse(raw, out var parsed) && parsed > 0 ? parsed : 30;
    }

    internal static IModelClient CreateModelClient(ModelOptions options, ILogger logger)
    {
        if (string.Equals(options.Provider, "disabled", StringComparison.OrdinalIgnoreCase))
            return new DisabledModelClient();

        if (string.Equals(options.Provider, "podman-ai-lab", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(options.Provider, "ollama", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(options.Provider, "openai-compatible", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(options.Endpoint) || string.IsNullOrWhiteSpace(options.Model))
            {
                logger.LogWarning("A supported model provider is missing MODEL_ENDPOINT or MODEL_NAME. Model calls are disabled.");
                return new DisabledModelClient("Model provider configuration is incomplete. Set MODEL_ENDPOINT and MODEL_NAME.");
            }

            if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("http" or "https") ||
                !string.IsNullOrEmpty(endpoint.UserInfo) ||
                !string.IsNullOrEmpty(endpoint.Query) ||
                !string.IsNullOrEmpty(endpoint.Fragment))
            {
                logger.LogWarning("MODEL_ENDPOINT must be an absolute HTTP(S) URL without embedded credentials, query, or fragment. Model calls are disabled.");
                return new DisabledModelClient("MODEL_ENDPOINT must be an absolute HTTP(S) URL without embedded credentials, query, or fragment.");
            }

            if (endpoint.Scheme == "http" && !IsTrustedLocalEndpoint(endpoint))
            {
                logger.LogWarning("Remote model providers must use HTTPS. Model calls are disabled.");
                return new DisabledModelClient("Remote model providers must use HTTPS.");
            }

            return new PodmanAiLabModelClient(options);
        }

        logger.LogWarning("Unsupported MODEL_PROVIDER. Model calls are disabled.");
        return new DisabledModelClient("Unsupported MODEL_PROVIDER. Supported values are disabled, podman-ai-lab, ollama, and openai-compatible.");
    }

    private static bool IsTrustedLocalEndpoint(Uri endpoint) =>
        endpoint.IsLoopback ||
        string.Equals(endpoint.Host, "ai-lab", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(endpoint.Host, "host.containers.internal", StringComparison.OrdinalIgnoreCase);
}

internal interface IModelClient
{
    Task<ModelResult> GenerateAsync(string prompt, CancellationToken cancellationToken);
}

internal sealed class DisabledModelClient : IModelClient
{
    private readonly string _reason;

    public DisabledModelClient(string reason = "Model provider is disabled.")
    {
        _reason = reason;
    }

    public Task<ModelResult> GenerateAsync(string prompt, CancellationToken cancellationToken)
    {
        return Task.FromResult(ModelResult.Fail(_reason));
    }
}

internal sealed class PodmanAiLabModelClient : IModelClient
{
    private readonly HttpClient _httpClient;
    private readonly string _model;

    public PodmanAiLabModelClient(ModelOptions options)
        : this(options, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(options.Endpoint!, UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds)
        })
    {
    }

    internal PodmanAiLabModelClient(ModelOptions options, HttpClient httpClient)
    {
        _model = options.Model;
        _httpClient = httpClient;
        _httpClient.BaseAddress ??= new Uri(options.Endpoint!, UriKind.Absolute);
        _httpClient.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);

        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
    }

    public async Task<ModelResult> GenerateAsync(string prompt, CancellationToken cancellationToken)
    {
        var chatPayload = JsonSerializer.Serialize(new
        {
            model = _model,
            messages = new[]
            {
                new { role = "user", content = prompt }
            },
            temperature = 0.2,
            stream = false,
            max_tokens = 1024
        });

        var (chatResult, routeUnsupported) = await SendAndParseAsync("/v1/chat/completions", chatPayload, cancellationToken);
        if (chatResult.Success)
        {
            return chatResult;
        }

        if (!routeUnsupported)
        {
            return ModelResult.Fail("Provider request failed.", chatResult.IsTransient);
        }

        var completionPayload = JsonSerializer.Serialize(new
        {
            model = _model,
            prompt,
            temperature = 0.2,
            stream = false,
            max_tokens = 1024
        });

        var (completionResult, _) = await SendAndParseAsync("/v1/completions", completionPayload, cancellationToken);
        if (completionResult.Success)
        {
            return completionResult;
        }

        return ModelResult.Fail("Provider request failed.", chatResult.IsTransient || completionResult.IsTransient);
    }

    private async Task<(ModelResult Result, bool RouteUnsupported)> SendAndParseAsync(string route, string jsonPayload, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync(route, request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var transient = IsTransientStatusCodeLocal(response.StatusCode);
                var routeUnsupported = response.StatusCode is HttpStatusCode.NotFound
                    or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented;
                return (ModelResult.Fail($"Provider returned HTTP {(int)response.StatusCode}.", transient), routeUnsupported);
            }

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                return (ModelResult.Fail($"{route} returned no choices."), false);
            }

            var content = ExtractContent(choices[0]);
            return (string.IsNullOrWhiteSpace(content)
                ? ModelResult.Fail($"{route} returned empty content.")
                : ModelResult.Ok(content.Trim()), false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException)
        {
            return (ModelResult.Fail("Provider request failed.", true), false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (ModelResult.Fail("Provider returned an invalid response."), false);
        }
    }

    private static bool IsTransientStatusCodeLocal(HttpStatusCode statusCode)
    {
        var numeric = (int)statusCode;
        return statusCode == HttpStatusCode.RequestTimeout
               || statusCode == (HttpStatusCode)429
               || numeric >= 500;
    }

    private static string? ExtractContent(JsonElement firstChoice)
    {
        if (firstChoice.TryGetProperty("text", out var textElement))
        {
            var text = textElement.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return ExtractFinalChannel(text) ?? text;
            }
        }

        if (firstChoice.TryGetProperty("message", out var messageElement)
            && messageElement.TryGetProperty("content", out var messageContentElement))
        {
            var messageContent = messageContentElement.GetString();
            if (!string.IsNullOrWhiteSpace(messageContent))
            {
                return ExtractFinalChannel(messageContent) ?? messageContent;
            }
        }

        return null;
    }

    private static string? ExtractFinalChannel(string content)
    {
        const string finalMarker = "<|channel|>final<|message|>";
        var finalMarkerIndex = content.LastIndexOf(finalMarker, StringComparison.Ordinal);
        if (finalMarkerIndex < 0)
        {
            return null;
        }

        var finalStart = finalMarkerIndex + finalMarker.Length;
        var endMarkerIndex = content.IndexOf("<|end|>", finalStart, StringComparison.Ordinal);
        var finalContent = endMarkerIndex < 0
            ? content[finalStart..]
            : content[finalStart..endMarkerIndex];

        return finalContent.Trim();
    }
}

internal sealed record ModelOptions(
    string Provider,
    string? Endpoint,
    string Model,
    string? ApiKey,
    int TimeoutSeconds);

internal sealed record ModelResult(bool Success, string? Content, string? ErrorMessage, bool IsTransient)
{
    public static ModelResult Ok(string content) => new(true, content, null, false);
    public static ModelResult Fail(string error, bool isTransient = false) => new(false, null, error, isTransient);
}

internal sealed record TaskPayload(Guid Id, string Title, string Description, string Status);

internal sealed record DeadLetterMessage(
    Guid TaskId,
    string Reason,
    string? ErrorMessage,
    int AttemptCount,
    DateTime CreatedAtUtc,
    string Source);

internal static class TaskStatuses
{
    public const string Executing = "Executing";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
}

internal sealed record ModelExecutionResult(ModelResult Result, int AttemptCount);

internal enum StatusUpdateOutcome { Accepted, StateConflict, PermanentFailure, TransientOrUnknown }

internal sealed record WorkerExecutionIdentity(Guid ExecutionId, Guid WorkerId, long Generation);
internal sealed record ExecutionClaimResult(StatusUpdateOutcome Outcome, WorkerExecutionIdentity? Identity = null);
internal sealed record ClaimAcknowledgement(Guid Id, string Status, Guid ExecutionId, Guid WorkerId,
    long Generation, bool NewlyClaimed);
internal sealed record StatusAcknowledgement(Guid Id, string Status, WorkerExecutionIdentity? Execution = null);
