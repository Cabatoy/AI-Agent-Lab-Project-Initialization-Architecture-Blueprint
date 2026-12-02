using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Hic.JobProviders;

public sealed record JobProviderCompletion(bool Succeeded, string? Output, string? ErrorCode)
{
    public static JobProviderCompletion Ok(string output) => new(true, output, null);
    public static JobProviderCompletion Fail(string errorCode) => new(false, null, errorCode);
}

public interface IJobProviderClient
{
    Task<JobProviderCompletion> CompleteAsync(
        JobProviderOption option, string prompt, string? apiKey, CancellationToken cancellationToken);
}

public sealed class JobProviderClient : IJobProviderClient
{
    private readonly HttpMessageHandler? _handler;

    public JobProviderClient(HttpMessageHandler? handler = null)
    {
        _handler = handler;
    }

    public async Task<JobProviderCompletion> CompleteAsync(
        JobProviderOption option, string prompt, string? apiKey, CancellationToken cancellationToken)
    {
        switch (option.Transport)
        {
            case JobProviderTransport.OfflineMock:
                return JobProviderCompletion.Ok(JobProviderCatalog.OfflineOutput(prompt));
            case JobProviderTransport.OpenAiChatCompletions:
                return await CompleteHostedAsync(option, prompt, apiKey, cancellationToken);
            case JobProviderTransport.Reserved:
                return JobProviderCompletion.Fail("provider-not-selectable");
            default:
                var unexpected = option.Transport;
                throw new InvalidOperationException($"Unsupported job provider transport: {unexpected}");
        }
    }

    private async Task<JobProviderCompletion> CompleteHostedAsync(
        JobProviderOption option, string prompt, string? apiKey, CancellationToken cancellationToken)
    {
        var endpoint = option.ChatCompletionsUri;
        if (endpoint is null || !JobProviderCatalog.IsAllowlistedEndpoint(endpoint) ||
            string.IsNullOrWhiteSpace(option.DefaultModel))
            return JobProviderCompletion.Fail("provider-not-selectable");
        if (!JobProviderCatalog.IsAcceptableHostedKey(apiKey))
            return JobProviderCompletion.Fail("provider-key-rejected");

        var payload = JsonSerializer.Serialize(new
        {
            model = option.DefaultModel,
            messages = new[] { new { role = "user", content = prompt } },
            temperature = 0,
            stream = false,
            max_tokens = 512
        });

        try
        {
            using var http = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return JobProviderCompletion.Fail("provider-key-rejected");
            if (response.StatusCode == (HttpStatusCode)429)
                return JobProviderCompletion.Fail("provider-rate-limited");
            if (!response.IsSuccessStatusCode)
                return JobProviderCompletion.Fail("provider-request-failed");

            var content = await ReadContentAsync(response, cancellationToken);
            return string.IsNullOrWhiteSpace(content)
                ? JobProviderCompletion.Fail("provider-empty-output")
                : JobProviderCompletion.Ok(content.Trim());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;
            return JobProviderCompletion.Fail("provider-request-failed");
        }
    }

    private static async Task<string?> ReadContentAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            return null;
        var first = choices[0];
        if (!first.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.String)
            return null;
        return content.GetString();
    }

    private HttpClient CreateClient()
    {
        var client = _handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            : new HttpClient(_handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(30);
        return client;
    }
}
