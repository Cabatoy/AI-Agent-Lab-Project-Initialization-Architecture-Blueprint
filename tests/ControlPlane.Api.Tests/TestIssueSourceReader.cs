internal sealed class TestIssueSourceReader(GitHubDestination destination, Func<GitHubApi> open) : IIssueSourceReader
{
    public bool Configured => true;

    public async Task<GitHubIssueSource> ReadAsync(string? reference, CancellationToken cancellationToken)
    {
        var parsed = GitHubIssueIntake.ParseReference(reference, destination);
        using var api = open();
        return await GitHubIssueReader.ReadSourceAsync(destination, parsed, api, cancellationToken);
    }
}
