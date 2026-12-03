using Microsoft.AspNetCore.DataProtection;

internal static class HicAuthDataProtection
{
    internal const string DirectorySetting = "HIC_AUTH_KEYRING_DIRECTORY";
    internal const string ApplicationName = "HIC.ControlPlane.Authentication.v1";

    internal static void Configure(WebApplicationBuilder builder)
    {
        var path = ResolveDirectory(builder.Configuration[DirectorySetting]);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(path))
            .SetApplicationName(ApplicationName);

        // XmlKeyManager can log plaintext key XML at Debug. Configuration must not re-enable it.
        builder.Services.PostConfigure<LoggerFilterOptions>(options =>
        {
            for (var i = 0; i < options.Rules.Count; i++)
            {
                var rule = options.Rules[i];
                options.Rules[i] = new LoggerFilterRule(rule.ProviderName, rule.CategoryName, rule.LogLevel,
                    (provider, category, level) =>
                        category?.StartsWith("Microsoft.AspNetCore.DataProtection", StringComparison.OrdinalIgnoreCase) != true &&
                        (rule.Filter?.Invoke(provider, category, level) ?? true));
            }
            options.Rules.Add(new LoggerFilterRule(null, "Microsoft.AspNetCore.DataProtection", LogLevel.None, null));
        });
    }

    internal static string ResolveDirectory(string? configured)
    {
        if (configured is not null)
        {
            if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured))
                throw new InvalidOperationException("The authentication keyring directory must be an absolute path.");
            return Path.GetFullPath(configured);
        }

        var userData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(userData) || !Path.IsPathFullyQualified(userData))
            throw new InvalidOperationException("A persistent per-user authentication keyring directory is required.");
        return Path.Combine(userData, "HIC", "ControlPlane", "DataProtection-Keys");
    }
}
