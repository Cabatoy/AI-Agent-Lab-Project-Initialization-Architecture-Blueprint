namespace Hic.JobProviders;

/// <summary>
/// Supplies the hosted provider key to the Worker.
/// <see cref="EnvironmentJobProviderKeySource"/> is the temporary seam:
/// one fixed environment variable per allowlisted provider, read only when
/// that provider runs. Issue 253 replaces this with a per-account secret
/// reference. Implementations must not write the key to Redis, PostgreSQL,
/// or logs.
/// </summary>
public interface IJobProviderKeySource
{
    string? Resolve(string providerId);
}

public sealed class EnvironmentJobProviderKeySource : IJobProviderKeySource
{
    private readonly Func<string, string?> _read;

    public EnvironmentJobProviderKeySource()
        : this(static name => Environment.GetEnvironmentVariable(name))
    {
    }

    public EnvironmentJobProviderKeySource(Func<string, string?> read)
    {
        _read = read;
    }

    public static string VariableName(string providerId) => providerId switch
    {
        JobProviderCatalog.GroqId => "HIC_PROVIDER_KEY_GROQ",
        JobProviderCatalog.GeminiId => "HIC_PROVIDER_KEY_GEMINI",
        JobProviderCatalog.OpenRouterId => "HIC_PROVIDER_KEY_OPENROUTER",
        _ => ""
    };

    public string? Resolve(string providerId)
    {
        var name = VariableName(providerId);
        if (name.Length == 0)
            return null;
        var value = _read(name);
        return JobProviderCatalog.IsAcceptableHostedKey(value) ? value : null;
    }
}
