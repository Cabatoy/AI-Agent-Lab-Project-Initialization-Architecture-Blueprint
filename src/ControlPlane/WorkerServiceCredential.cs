using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Restricted, non-expiring credential for the Agent Worker's status writes and execution claims.
/// The secret comes only from the environment (HIC_WORKER_SERVICE_TOKEN); only its SHA-256 digest is
/// kept in memory. It is accepted by POST /tasks/{id}/status and POST /tasks/{id}/executions/claim:
/// operator approval, operator sessions and every other endpoint ignore it.
/// </summary>
internal sealed class WorkerServiceCredential
{
    internal const string EnvironmentVariable = "HIC_WORKER_SERVICE_TOKEN";
    private const string BearerPrefix = "Bearer ";
    private readonly byte[] tokenHash;

    private WorkerServiceCredential(byte[] tokenHash) => this.tokenHash = tokenHash;

    /// <summary>Returns null (fail-closed) when the value is unset or not a 32-byte base64 secret.</summary>
    internal static WorkerServiceCredential? Create(string? token)
    {
        if (token is null || !Regex.IsMatch(token, "^[A-Za-z0-9+/]{43}=$", RegexOptions.CultureInvariant))
            return null;
        try
        {
            if (Convert.FromBase64String(token).Length < 32) return null;
        }
        catch (FormatException) { return null; }
        return new WorkerServiceCredential(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    internal bool Authenticate(string? authorizationHeader)
    {
        if (authorizationHeader is null || !authorizationHeader.StartsWith(BearerPrefix, StringComparison.Ordinal))
            return false;
        var supplied = authorizationHeader[BearerPrefix.Length..];
        if (supplied.Length is < 40 or > 64)
            return false;
        var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        return CryptographicOperations.FixedTimeEquals(tokenHash, suppliedHash);
    }
}
