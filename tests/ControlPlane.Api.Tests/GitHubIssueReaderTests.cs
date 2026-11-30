using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

public sealed class GitHubIssueReaderTests
{
    [Theory]
    [InlineData("none")]
    [InlineData("app")]
    [InlineData("installation")]
    [InlineData("inventory")]
    [InlineData("scoped")]
    [InlineData("duplicate-app")]
    public async Task ReaderUsesOnlyMinimalGrantsAndPinnedRepository(string expandedGrantAt)
    {
        await WithReader(expandedGrantAt, async (reader, requests) =>
        {
            if (expandedGrantAt == "none")
            {
                var source = await reader.ReadAsync("Example/Project/#42", default);
                Assert.Equal(123, source.RepositoryId);
                Assert.Equal(456, source.IssueId);
                Assert.Equal(42, source.Reference.Number);
                Assert.Equal("untrusted body", source.Body);
                Assert.Equal(2, requests.Count(p => p == "/app/installations/34/access_tokens"));
                Assert.Contains("/repos/Example/Project/issues/42", requests);
            }
            else
            {
                var exception = await Assert.ThrowsAsync<GitHubPublishException>(() =>
                    reader.ReadAsync("Example/Project/#42", default));
                Assert.Equal("issue-reader-permissions-not-minimal", exception.Code);
                Assert.DoesNotContain("/repos/Example/Project/issues/42", requests);
            }
        });
    }

    [Theory]
    [InlineData("wrong-repository")]
    [InlineData("pull-request")]
    [InlineData("private")]
    [InlineData("expired")]
    [InlineData("suspended")]
    [InlineData("provider-error")]
    [InlineData("redirect")]
    [InlineData("rate-limit")]
    [InlineData("malformed")]
    [InlineData("oversized")]
    public async Task ReaderRejectsInvalidSourceOrAuthorityWithoutLeakingProviderResponse(string failure)
    {
        await WithReader(failure, async (reader, requests) =>
        {
            var exception = await Assert.ThrowsAsync<GitHubPublishException>(() =>
                reader.ReadAsync("Example/Project/#42", default));
            Assert.DoesNotContain("sensitive-provider-response", exception.Message);
            if (failure != "pull-request")
                Assert.DoesNotContain("/repos/Example/Project/issues/42", requests);
        });
    }

    [Fact]
    public async Task ReaderRejectsOtherRepositoriesBeforeOpeningCredentialsOrNetwork()
    {
        await WithReader("none", async (reader, requests) =>
        {
            var exception = await Assert.ThrowsAsync<GitHubPublishException>(() =>
                reader.ReadAsync("Other/Project/#42", default));
            Assert.Equal("issue-repository-not-authorized", exception.Code);
            Assert.Empty(requests);
        });
    }

    [Fact]
    public async Task CancelledReadDoesNotContactProvider()
    {
        await WithReader("none", async (reader, requests) =>
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var exception = await Assert.ThrowsAsync<GitHubPublishException>(() =>
                reader.ReadAsync("Example/Project/#42", cancellation.Token));
            Assert.Equal("github-response-unavailable", exception.Code);
            Assert.Empty(requests);
        });
    }

    private static async Task WithReader(string variant,
        Func<GitHubIssueReader, List<string>, Task> test)
    {
        var key = Path.Combine(Path.GetTempPath(), "hic-issue-reader-test-" + Guid.NewGuid().ToString("N") + ".pem");
        using var rsa = RSA.Create(2048);
        await File.WriteAllTextAsync(key, rsa.ExportRSAPrivateKeyPem());
        try
        {
            var settings = new Dictionary<string, string?>
            {
                ["HIC_GITHUB_ISSUE_APP_ID"] = "12", ["HIC_GITHUB_ISSUE_INSTALLATION_ID"] = "34",
                ["HIC_GITHUB_ISSUE_PRIVATE_KEY_PATH"] = key, ["HIC_GITHUB_ISSUE_REPOSITORY_ID"] = "123",
                ["HIC_GITHUB_ISSUE_REPOSITORY"] = "Example/Project"
            };
            var requests = new List<string>();
            var tokenRequests = 0;
            object Permissions(string stage) => variant == stage
                ? new { issues = "read", metadata = "read", contents = "write", pull_requests = "write" }
                : new { issues = "read", metadata = "read" };
            object Repository() => new
            {
                id = variant == "wrong-repository" ? 999 : 123,
                full_name = "Example/Project", html_url = "https://github.com/Example/Project",
                archived = false, disabled = false, @private = variant == "private"
            };
            var reader = new GitHubIssueReader(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                (token, destination) => new GitHubApi(token, destination, new Handler(async request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    requests.Add(path);
                    Assert.Equal("api.github.com", request.RequestUri.Host);
                    Assert.Equal(path == "/app/installations/34/access_tokens" ? HttpMethod.Post : HttpMethod.Get,
                        request.Method);
                    if (path.StartsWith("/app", StringComparison.Ordinal))
                    {
                        var jwt = request.Headers.Authorization!.Parameter!.Split('.');
                        Assert.Equal(3, jwt.Length);
                        var signature = Convert.FromBase64String(jwt[2].Replace('-', '+').Replace('_', '/')
                            .PadRight((jwt[2].Length + 3) / 4 * 4, '='));
                        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]),
                            signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                    }
                    else Assert.Equal("synthetic-reader-token", request.Headers.Authorization!.Parameter);
                    if (variant == "duplicate-app" && path == "/app")
                        return new HttpResponseMessage(HttpStatusCode.OK)
                            { Content = new StringContent("""{"id":12,"permissions":{"issues":"read","issues":"read"}}""") };
                    if (variant == "provider-error")
                        return new HttpResponseMessage(HttpStatusCode.Forbidden)
                            { Content = new StringContent("""{"message":"sensitive-provider-response"}""") };
                    if (variant == "redirect")
                        return new HttpResponseMessage(HttpStatusCode.Redirect)
                            { Headers = { Location = new Uri("https://untrusted.invalid/") }, Content = new StringContent("{}") };
                    if (variant == "rate-limit")
                        return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                            { Content = new StringContent("""{"message":"sensitive-provider-response"}""") };
                    if (variant == "malformed")
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") };
                    if (variant == "oversized")
                        return new HttpResponseMessage(HttpStatusCode.OK)
                            { Content = new StringContent(new string('x', 1024 * 1024 + 1)) };
                    object response;
                    if (path == "/app") response = new { id = 12, permissions = Permissions("app") };
                    else if (path == "/app/installations/34")
                        response = new { app_id = 12, repository_selection = "selected",
                            suspended_at = variant == "suspended" ? "2026-01-01T00:00:00Z" : null,
                            permissions = Permissions("installation") };
                    else if (path == "/app/installations/34/access_tokens")
                    {
                        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                        var grants = body.RootElement.GetProperty("permissions");
                        Assert.Equal("read", grants.GetProperty("issues").GetString());
                        Assert.Equal("read", grants.GetProperty("metadata").GetString());
                        Assert.Equal(2, grants.EnumerateObject().Count());
                        tokenRequests++;
                        if (tokenRequests == 2)
                            Assert.Equal(123, body.RootElement.GetProperty("repository_ids")[0].GetInt32());
                        response = new { token = "synthetic-reader-token",
                            permissions = Permissions(tokenRequests == 1 ? "inventory" : "scoped"),
                            expires_at = DateTimeOffset.UtcNow.AddMinutes(variant == "expired" ? -1 : 60).ToString("O") };
                    }
                    else if (path == "/installation/repositories")
                        response = new { total_count = 1, repositories = new[] { Repository() } };
                    else if (path == "/repos/Example/Project") response = Repository();
                    else if (path == "/repos/Example/Project/issues/42")
                        response = variant == "pull-request"
                            ? new { id = 456, number = 42, pull_request = new { } }
                            : new { id = 456, number = 42, html_url = "https://github.com/Example/Project/issues/42",
                                title = "Issue", body = "untrusted body", updated_at = "2026-01-02T00:00:00Z" };
                    else throw new InvalidOperationException("Unexpected request");
                    return new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json") };
                })));
            await test(reader, requests);
        }
        finally { File.Delete(key); }
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }
}
