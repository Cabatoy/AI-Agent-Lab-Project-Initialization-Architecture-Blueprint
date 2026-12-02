using System.Text.Json;

namespace Hic.JobProviders;

public sealed record PersonalJobQueueMessage(
    Guid RunId,
    Guid TaskId,
    Guid OwnerId,
    string ProviderId,
    string Title,
    string Description);

public interface IPersonalJobQueue
{
    Task EnqueueAsync(string payload, CancellationToken cancellationToken);
}

public static class PersonalJobQueue
{
    public const string Kind = "hic.personal-job";
    private const int MaxPayloadLength = 32768;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "kind", "runId", "taskId", "ownerId", "providerId", "title", "description"
    };
    private static readonly HashSet<string> Forbidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "apiKey", "api_key", "apikey", "authorization", "key", "token", "secret", "password",
        "modelApiKey", "model_api_key"
    };

    public static string Serialize(PersonalJobQueueMessage message) =>
        JsonSerializer.Serialize(new
        {
            kind = Kind,
            runId = message.RunId,
            taskId = message.TaskId,
            ownerId = message.OwnerId,
            providerId = message.ProviderId,
            title = message.Title,
            description = message.Description
        }, Json);

    public static bool TryParse(string? payload, out PersonalJobQueueMessage? message, out string? errorCode)
    {
        message = null;
        errorCode = "provider-request-failed";
        if (string.IsNullOrWhiteSpace(payload) || payload.Length > MaxPayloadLength)
            return false;

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var tainted = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    return false;
                if (Forbidden.Contains(property.Name))
                    tainted = true;
                else if (!Allowed.Contains(property.Name))
                    return false;
            }

            if (!TryGuid(document.RootElement, "runId", out var runId) ||
                !TryGuid(document.RootElement, "taskId", out var taskId) ||
                !TryGuid(document.RootElement, "ownerId", out var ownerId) ||
                !TryString(document.RootElement, "title", out var title) ||
                !TryString(document.RootElement, "description", out var description) ||
                !TryProviderId(document.RootElement, out var providerId))
                return false;

            if (tainted)
            {
                message = new PersonalJobQueueMessage(runId, taskId, ownerId, providerId, title, description);
                errorCode = "provider-key-rejected";
                return false;
            }

            if (!TryString(document.RootElement, "kind", out var kind) || !string.Equals(kind, Kind, StringComparison.Ordinal))
                return false;

            message = new PersonalJobQueueMessage(runId, taskId, ownerId, providerId, title, description);
            errorCode = null;
            return true;
        }
        catch (JsonException)
        {
            message = null;
            errorCode = "provider-request-failed";
            return false;
        }
    }

    private static bool TryProviderId(JsonElement root, out string providerId)
    {
        providerId = "";
        if (!root.TryGetProperty("providerId", out var property))
            return true;
        if (property.ValueKind != JsonValueKind.String)
            return false;
        providerId = property.GetString() ?? "";
        return true;
    }

    private static bool TryGuid(JsonElement root, string name, out Guid value)
    {
        value = Guid.Empty;
        return root.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            Guid.TryParse(property.GetString(), out value);
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = "";
        if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString() ?? "";
        return true;
    }
}
