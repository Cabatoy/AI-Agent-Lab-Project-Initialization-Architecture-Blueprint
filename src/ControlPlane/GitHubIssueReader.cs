using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal interface IIssueSourceReader
{
    bool Configured { get; }
    Task<GitHubIssueSource> ReadAsync(string? reference, CancellationToken cancellationToken);
}

internal sealed class GitHubIssueReader(IConfiguration configuration,
    Func<string, GitHubDestination, GitHubApi>? testApiFactory = null) : IIssueSourceReader
{
    private static readonly string[] RequiredSettings =
    [
        "HIC_GITHUB_ISSUE_APP_ID", "HIC_GITHUB_ISSUE_INSTALLATION_ID",
        "HIC_GITHUB_ISSUE_PRIVATE_KEY_PATH", "HIC_GITHUB_ISSUE_REPOSITORY_ID",
        "HIC_GITHUB_ISSUE_REPOSITORY"
    ];

    public bool Configured => RequiredSettings.All(name => !string.IsNullOrWhiteSpace(configuration[name]));

    public async Task<GitHubIssueSource> ReadAsync(string? reference, CancellationToken cancellationToken)
    {
        GitHubAppBroker.Check(Configured, "issue-reader-unavailable");
        var fullName = configuration["HIC_GITHUB_ISSUE_REPOSITORY"]!;
        GitHubAppBroker.Check(Regex.IsMatch(fullName, @"^[A-Za-z0-9-]{1,39}/[A-Za-z0-9_.-]{1,100}$") &&
            !fullName.EndsWith(".git", StringComparison.OrdinalIgnoreCase), "issue-repository-invalid");
        GitHubAppBroker.Check(long.TryParse(configuration["HIC_GITHUB_ISSUE_REPOSITORY_ID"], out var repositoryId) &&
            repositoryId > 0, "issue-repository-invalid");
        var parts = fullName.Split('/');
        var destination = new GitHubDestination(repositoryId, parts[0], parts[1], "");
        var parsed = GitHubIssueIntake.ParseReference(reference, destination);
        GitHubAppBroker.Check(long.TryParse(configuration["HIC_GITHUB_ISSUE_APP_ID"], out var appId) && appId > 0,
            "issue-reader-identity-invalid");
        GitHubAppBroker.Check(long.TryParse(configuration["HIC_GITHUB_ISSUE_INSTALLATION_ID"], out var installationId) &&
            installationId > 0, "issue-reader-identity-invalid");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        cancellationToken = timeout.Token;
        try
        {
            var keyPath = configuration["HIC_GITHUB_ISSUE_PRIVATE_KEY_PATH"]!;
            GitEditExecutor.CheckPath(keyPath);
            GitHubAppBroker.Check(new FileInfo(keyPath).Length is > 0 and <= 16384, "issue-reader-key-invalid");
            using var rsa = RSA.Create();
            rsa.ImportFromPem(await File.ReadAllTextAsync(keyPath, cancellationToken));
            GitHubAppBroker.Check(rsa.KeySize >= 2048, "issue-reader-key-invalid");
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var input = Base64Url(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}""")) + "." +
                Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iat = now - 60, exp = now + 540, iss = appId.ToString() }));
            var jwt = input + "." + Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(input),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            using var appApi = CreateApi(jwt, destination);
            var app = await appApi.GetAsync("/app", cancellationToken);
            GitHubAppBroker.Check(app.GetProperty("id").GetInt64() == appId, "issue-reader-app-mismatch");
            CheckPermissions(app.GetProperty("permissions"));
            var installation = await appApi.GetAsync("/app/installations/" + installationId, cancellationToken);
            GitHubAppBroker.Check(installation.GetProperty("app_id").GetInt64() == appId &&
                installation.GetProperty("repository_selection").GetString() == "selected" &&
                installation.GetProperty("suspended_at").ValueKind == JsonValueKind.Null,
                "issue-reader-installation-not-authorized");
            CheckPermissions(installation.GetProperty("permissions"));

            var permissions = new { issues = "read", metadata = "read" };
            var inventory = await appApi.PostAsync("/app/installations/" + installationId + "/access_tokens",
                new { permissions }, cancellationToken);
            var inventoryToken = Token(inventory);
            using (var inventoryApi = CreateApi(inventoryToken, destination))
            {
                var repositories = await inventoryApi.GetAsync("/installation/repositories?per_page=100", cancellationToken);
                VerifyInventory(repositories, destination);
            }
            var scoped = await appApi.PostAsync("/app/installations/" + installationId + "/access_tokens",
                new { repository_ids = new[] { destination.Id }, permissions }, cancellationToken);
            using var api = CreateApi(Token(scoped), destination);
            VerifyInventory(await api.GetAsync("/installation/repositories?per_page=100", cancellationToken), destination);
            return await ReadSourceAsync(destination, parsed, api, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            CryptographicException or ArgumentException or JsonException or KeyNotFoundException or
            InvalidOperationException or GitEditDeniedException or FormatException or OverflowException)
        {
            throw new GitHubPublishException("issue-reader-key-or-response-invalid");
        }
        catch (OperationCanceledException)
        {
            throw new GitHubPublishException("github-response-unavailable");
        }
    }

    internal static async Task<GitHubIssueSource> ReadSourceAsync(GitHubDestination destination,
        GitHubIssueReference reference, GitHubApi api, CancellationToken ct)
    {
        GitHubAppBroker.Check(api.Destination == destination, "issue-repository-not-authorized");
        var repository = await api.GetAsync(api.RepoPath, ct);
        GitHubAppBroker.VerifyRepository(repository, destination);
        GitHubAppBroker.Check(repository.GetProperty("private").ValueKind == JsonValueKind.False,
            "issue-private-read-not-configured");
        var issue = await api.GetAsync(api.RepoPath + "/issues/" + reference.Number, ct);
        return GitHubIssueIntake.CaptureResponse(destination, reference, repository, issue);
    }

    private GitHubApi CreateApi(string token, GitHubDestination destination) =>
        testApiFactory?.Invoke(token, destination) ?? new GitHubApi(token, destination);

    private static void VerifyInventory(JsonElement repositories, GitHubDestination destination)
    {
        GitHubAppBroker.Check(repositories.GetProperty("total_count").GetInt32() == 1 &&
            repositories.GetProperty("repositories").GetArrayLength() == 1, "issue-reader-repository-scope-mismatch");
        GitHubAppBroker.VerifyRepository(repositories.GetProperty("repositories")[0], destination);
    }

    private static string Token(JsonElement response)
    {
        CheckPermissions(response.GetProperty("permissions"));
        GitHubAppBroker.Check(DateTimeOffset.TryParse(response.GetProperty("expires_at").GetString(), out var expiry) &&
            expiry > DateTimeOffset.UtcNow.AddMinutes(1) && expiry <= DateTimeOffset.UtcNow.AddMinutes(65),
            "issue-reader-token-expiry-invalid");
        var token = response.GetProperty("token").GetString();
        GitHubAppBroker.Check(!string.IsNullOrWhiteSpace(token), "issue-reader-token-invalid");
        return token!;
    }

    private static void CheckPermissions(JsonElement permissions)
    {
        var expected = new Dictionary<string, string> { ["issues"] = "read", ["metadata"] = "read" };
        GitHubAppBroker.Check(permissions.ValueKind == JsonValueKind.Object &&
            permissions.EnumerateObject().Count() == expected.Count &&
            permissions.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == expected.Count &&
            permissions.EnumerateObject().All(p => expected.TryGetValue(p.Name, out var value) &&
                p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == value),
            "issue-reader-permissions-not-minimal");
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
