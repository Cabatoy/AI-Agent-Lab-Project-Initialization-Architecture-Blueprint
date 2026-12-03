using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Restricted, non-expiring credential for the Agent Worker's status writes and execution claims.
/// Secrets come from HIC_WORKER_SERVICE_TOKEN and optional HIC_WORKER_SERVICE_TOKEN_PREVIOUS; only SHA-256 digests are
/// kept in memory. It is accepted by POST /tasks/{id}/status and POST /tasks/{id}/executions/claim:
/// operator approval, operator sessions and every other endpoint ignore it.
/// </summary>
internal sealed class WorkerServiceCredential
{
    internal const string EnvironmentVariable = "HIC_WORKER_SERVICE_TOKEN";
    internal const string PreviousEnvironmentVariable = "HIC_WORKER_SERVICE_TOKEN_PREVIOUS";
    private const string BearerPrefix = "Bearer ";
    private readonly byte[] tokenHash;
    private readonly byte[]? previousTokenHash;

    private WorkerServiceCredential(byte[] tokenHash, byte[]? previousTokenHash)
    {
        this.tokenHash = tokenHash;
        this.previousTokenHash = previousTokenHash;
    }

    /// <summary>Requires a valid current secret; an optional previous secret must also be 32-byte base64.</summary>
    internal static WorkerServiceCredential? Create(string? token, string? previousToken = null)
    {
        var currentHash = HashToken(token);
        var previousHash = string.IsNullOrEmpty(previousToken) ? null : HashToken(previousToken);
        if (currentHash is null || (!string.IsNullOrEmpty(previousToken) && previousHash is null))
            return null;
        return new WorkerServiceCredential(currentHash, previousHash);
    }

    private static byte[]? HashToken(string? token)
    {
        if (token is null || !Regex.IsMatch(token, "^[A-Za-z0-9+/]{43}=$", RegexOptions.CultureInvariant))
            return null;
        try
        {
            if (Convert.FromBase64String(token).Length < 32) return null;
        }
        catch (FormatException) { return null; }
        return SHA256.HashData(Encoding.UTF8.GetBytes(token));
    }

    internal bool Authenticate(string? authorizationHeader)
    {
        if (authorizationHeader is null || !authorizationHeader.StartsWith(BearerPrefix, StringComparison.Ordinal))
            return false;
        var supplied = authorizationHeader[BearerPrefix.Length..];
        if (supplied.Length is < 40 or > 64)
            return false;
        var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        var currentMatches = CryptographicOperations.FixedTimeEquals(tokenHash, suppliedHash);
        var previousMatches = previousTokenHash is not null &&
            CryptographicOperations.FixedTimeEquals(previousTokenHash, suppliedHash);
        return currentMatches | previousMatches;
    }
}
