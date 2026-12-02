namespace Hic.JobProviders;

public sealed record PersonalJobRun(
    Guid Id,
    Guid TaskId,
    string ProviderId,
    string Status,
    string? Output,
    string? ErrorCode,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc);

public sealed record OwnedPersonalTask(Guid Id, string Title, string Description);

public interface IPersonalJobStore
{
    Task<bool> IsReadyAsync(CancellationToken cancellationToken);
    Task<OwnedPersonalTask?> FindOwnedTaskAsync(Guid ownerId, Guid taskId, CancellationToken cancellationToken);
    Task<PersonalJobRun?> StartAsync(Guid ownerId, Guid taskId, string providerId, DateTime createdAtUtc, CancellationToken cancellationToken);
    Task<PersonalJobRun?> FinishAsync(Guid ownerId, Guid runId, string status, string? output, string? errorCode, DateTime completedAtUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<PersonalJobRun>> ListAsync(Guid ownerId, Guid taskId, CancellationToken cancellationToken);
}

public sealed class JobRequestRejectedException : Exception
{
    public JobRequestRejectedException(string errorCode) : base(errorCode)
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}

public sealed class PersonalJobRunner
{
    private readonly IJobProviderClient _client;

    public PersonalJobRunner(IJobProviderClient client)
    {
        _client = client;
    }

    public async Task<PersonalJobRun> ExecuteAsync(
        IPersonalJobStore store,
        Guid ownerId,
        OwnedPersonalTask task,
        string? providerId,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(providerId) ||
            string.Equals(providerId.Trim(), "disabled", StringComparison.OrdinalIgnoreCase))
            throw new JobRequestRejectedException("provider-required");
        if (!JobProviderCatalog.TryGetSelectable(providerId, out var option))
            throw new JobRequestRejectedException("provider-not-selectable");
        if (option.RequiresKey)
        {
            if (!JobProviderCatalog.IsAcceptableHostedKey(apiKey))
                throw new JobRequestRejectedException("provider-key-rejected");
        }
        else if (apiKey is not null)
        {
            throw new JobRequestRejectedException("provider-key-rejected");
        }

        var run = await store.StartAsync(ownerId, task.Id, option.Id, DateTime.UtcNow, cancellationToken)
            ?? throw new InvalidOperationException("The owned personal task could not be started.");
        var prompt = JobProviderCatalog.BuildPrompt(task.Title, task.Description);
        JobProviderCompletion completion;
        try
        {
            completion = await _client.CompleteAsync(option, prompt, apiKey, cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            completion = JobProviderCompletion.Fail("provider-request-failed");
        }

        var succeeded = completion.Succeeded && !string.IsNullOrWhiteSpace(completion.Output);
        var status = succeeded ? "Completed" : "Failed";
        var output = succeeded ? Limit(completion.Output!) : null;
        var errorCode = succeeded ? null : JobProviderCatalog.NormalizeError(
            completion.Succeeded ? "provider-empty-output" : completion.ErrorCode);
        return await store.FinishAsync(ownerId, run.Id, status, output, errorCode, DateTime.UtcNow, cancellationToken)
            ?? throw new InvalidOperationException("The personal job run could not be finished.");
    }

    private static string Limit(string output) => output.Length <= 8000 ? output : output[..8000];
}
