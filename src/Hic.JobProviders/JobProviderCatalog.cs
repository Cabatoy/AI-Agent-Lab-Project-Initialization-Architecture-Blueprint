using System.Security.Cryptography;
using System.Text;

namespace Hic.JobProviders;

public enum JobProviderAvailability
{
    HostedFree,
    OfflineVerification,
    ReservedLocal
}

public enum JobProviderTransport
{
    OfflineMock,
    OpenAiChatCompletions,
    Reserved
}

public sealed record JobProviderOption(
    string Id,
    string DisplayName,
    JobProviderAvailability Availability,
    bool Selectable,
    bool RequiresKey,
    JobProviderTransport Transport,
    string? DefaultModel,
    string? EndpointHost,
    Uri? ChatCompletionsUri,
    string LimitNote);

public static class JobProviderCatalog
{
    public const string OfflineMockId = "offline-mock";
    public const string GroqId = "groq";
    public const string GeminiId = "gemini";
    public const string OpenRouterId = "openrouter";

    private static readonly HashSet<string> AllowlistedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.groq.com",
        "generativelanguage.googleapis.com",
        "openrouter.ai"
    };

    public static IReadOnlyList<JobProviderOption> All { get; } =
    [
        Hosted(GroqId, "Groq", "openai/gpt-oss-20b", "https://api.groq.com/openai/v1/chat/completions",
            "OpenAI-compatible chat completions. Groq's rate-limits page labels its published model table as Developer-plan base limits (gpt-oss-20b: 30 RPM, 1,000 RPD, 8,000 TPM, 200,000 TPD) and says the exact quota is on the account Limits page. Confirm the Free plan there before a demo; this option does not upgrade the account."),
        Hosted(GeminiId, "Google Gemini API", "gemini-3.5-flash-lite", "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
            "OpenAI-compatible Gemini Developer API. The pricing page lists gemini-3.5-flash-lite input and output as free of charge on the Free tier. Per-model RPM, TPM and RPD are not one public number; the rate-limits page says to view the active project limits in AI Studio. Free-tier spend limit is N/A."),
        Hosted(OpenRouterId, "OpenRouter free router", "openrouter/free", "https://openrouter.ai/api/v1/chat/completions",
            "OpenAI-compatible free-model route. OpenRouter's limits page: :free variants are 20 requests per minute, 50 requests per day when fewer than 10 credits have been purchased, and 1,000 per day after at least 10 credits."),
        new(OfflineMockId, "Offline verification", JobProviderAvailability.OfflineVerification, true, false,
            JobProviderTransport.OfflineMock, null, null, null,
            "Deterministic local result for tests. It does not call a hosted API and is not the phase-1 demo provider."),
        Reserved("local-ollama", "Ollama (local)", "Phase 2. A local or self-hosted model is not selectable in this release."),
        Reserved("local-openai-compatible", "Self-hosted OpenAI-compatible endpoint", "Phase 2. A user-operated endpoint is not selectable in this release.")
    ];

    public static bool TryGet(string? id, out JobProviderOption option)
    {
        var match = All.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (match is null)
        {
            option = null!;
            return false;
        }

        option = match;
        return true;
    }

    public static bool TryGetSelectable(string? id, out JobProviderOption option) =>
        TryGet(id, out option) && option.Selectable;

    public static bool IsMissingExplicitSelection(string? providerId) =>
        string.IsNullOrWhiteSpace(providerId) ||
        string.Equals(providerId.Trim(), "disabled", StringComparison.OrdinalIgnoreCase);

    public static bool TryAdmit(string? providerId, out JobProviderOption option, out string errorCode)
    {
        option = null!;
        if (IsMissingExplicitSelection(providerId))
        {
            errorCode = "provider-required";
            return false;
        }

        if (!TryGetSelectable(providerId, out option))
        {
            errorCode = "provider-not-selectable";
            return false;
        }

        errorCode = "";
        return true;
    }

    public static bool IsAcceptableHostedKey(string? apiKey)
    {
        if (string.IsNullOrEmpty(apiKey) || apiKey.Length < 16 || apiKey.Length > 512)
            return false;
        foreach (var character in apiKey)
        {
            if (character is < (char)0x21 or > (char)0x7e)
                return false;
        }

        return true;
    }

    public static bool IsAllowlistedEndpoint(Uri endpoint) =>
        endpoint.IsAbsoluteUri &&
        endpoint.Scheme == "https" &&
        string.IsNullOrEmpty(endpoint.UserInfo) &&
        string.IsNullOrEmpty(endpoint.Query) &&
        string.IsNullOrEmpty(endpoint.Fragment) &&
        AllowlistedHosts.Contains(endpoint.Host) &&
        All.Any(option => option.ChatCompletionsUri == endpoint);

    public static string BuildPrompt(string title, string description)
    {
        var safeTitle = title.Trim();
        if (safeTitle.Length > 200)
            safeTitle = safeTitle[..200];
        var body = description.Trim();
        if (body.Length > 8000)
            body = body[..8000];
        return $"Task title: {safeTitle}\nTask description: {body}";
    }

    public static string OfflineOutput(string prompt)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt))).ToLowerInvariant();
        return $"HIC_OFFLINE_PROVIDER_OK\nsha256={hash}";
    }

    public static bool IsFixedError(string? errorCode) => errorCode is
        "provider-required" or "provider-not-selectable" or "provider-key-rejected" or "provider-rate-limited"
        or "provider-empty-output" or "provider-request-failed";

    public static string NormalizeError(string? errorCode) =>
        IsFixedError(errorCode) ? errorCode! : "provider-request-failed";

    private static JobProviderOption Hosted(string id, string displayName, string model, string url, string limitNote)
    {
        var endpoint = new Uri(url, UriKind.Absolute);
        return new(id, displayName, JobProviderAvailability.HostedFree, true, true,
            JobProviderTransport.OpenAiChatCompletions, model, endpoint.Host, endpoint, limitNote);
    }

    private static JobProviderOption Reserved(string id, string displayName, string limitNote) =>
        new(id, displayName, JobProviderAvailability.ReservedLocal, false, false,
            JobProviderTransport.Reserved, null, null, null, limitNote);
}
