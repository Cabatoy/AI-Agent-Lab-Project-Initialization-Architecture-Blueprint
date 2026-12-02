namespace Hic.JobProviders;

public sealed record PersonalJobWorkerResult(string Status, string? Output, string? ErrorCode)
{
    public static PersonalJobWorkerResult Fail(string? errorCode) =>
        new("Failed", null, JobProviderCatalog.NormalizeError(errorCode));

    public static PersonalJobWorkerResult Complete(string output) =>
        new("Completed", output, null);
}

public sealed class PersonalJobWorker
{
    private readonly IJobProviderClient _client;
    private readonly IJobProviderKeySource _keys;

    public PersonalJobWorker(IJobProviderClient client, IJobProviderKeySource keys)
    {
        _client = client;
        _keys = keys;
    }

    public async Task<PersonalJobWorkerResult> ExecuteAsync(PersonalJobQueueMessage message, CancellationToken cancellationToken)
    {
        if (JobProviderCatalog.IsMissingExplicitSelection(message.ProviderId))
            return PersonalJobWorkerResult.Fail("provider-required");
        if (!JobProviderCatalog.TryGetSelectable(message.ProviderId, out var option) ||
            option.Availability != JobProviderAvailability.HostedFree ||
            option.Transport != JobProviderTransport.OpenAiChatCompletions ||
            option.ChatCompletionsUri is null ||
            !JobProviderCatalog.IsAllowlistedEndpoint(option.ChatCompletionsUri))
            return PersonalJobWorkerResult.Fail("provider-not-selectable");

        var apiKey = _keys.Resolve(option.Id);
        if (!JobProviderCatalog.IsAcceptableHostedKey(apiKey))
            return PersonalJobWorkerResult.Fail("provider-key-rejected");

        var prompt = JobProviderCatalog.BuildPrompt(message.Title, message.Description);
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

        if (completion.Succeeded && !string.IsNullOrWhiteSpace(completion.Output))
        {
            var output = completion.Output!;
            return PersonalJobWorkerResult.Complete(output.Length <= 8000 ? output : output[..8000]);
        }

        return PersonalJobWorkerResult.Fail(completion.Succeeded ? "provider-empty-output" : completion.ErrorCode);
    }
}
